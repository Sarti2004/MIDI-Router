using System.Text.Json;
using MacroDeck.Ui.Dsl;

namespace MIDIRouter.Deck;


internal sealed record FaderHooks<TKey>(
	TKey Key,
	bool Vertical,
	int Steps,
	Func<int, int>? Snap,
	Func<double> Level,
	Action<int> Send,
	Action<double> Fallback,
	Action<bool> Held,
	Action<double> Ended);


internal sealed class FaderDrags<TKey> : IDisposable
	where TKey : notnull
{
	private const long IdleMs = 10000;

	// After the lift or drag-end, the slider's change is waited for this long: its value is the exact final one.
	private const long ReleaseMs = 120;

	private static readonly TimeSpan SweepInterval = TimeSpan.FromMilliseconds(50);

	private readonly FaderStream? _stream;
	private readonly Func<long> _clock;
	private readonly bool _timed;

	private readonly Lock _lock = new();
	private readonly Dictionary<TKey, Drag> _drags = [];
	private Timer? _timer;
	private bool _armed;
	private bool _disposed;

	public FaderDrags(FaderStream? stream)
		: this(stream, () => Environment.TickCount64, timed: true)
	{
	}

	// for tests
	internal FaderDrags(FaderStream? stream, Func<long> clock, bool timed)
	{
		_stream = stream;
		_clock = clock;
		_timed = timed;
	}

	private enum DragState
	{
		Active,

		Released,

		Finishing,

		Dormant,
	}

	public bool IsDragging(TKey key)
	{
		lock (_lock)
		{
			return _drags.TryGetValue(key, out var drag) && drag.State != DragState.Dormant;
		}
	}

	public void PointerDown(FaderHooks<TKey> hooks, UiEventData data)
	{
		if (data.TryGetPointerDown(out var down))
		{
			PointerDown(hooks, down);
		}
	}

	public void PointerMove(FaderHooks<TKey> hooks, UiEventData data)
	{
		if (data.TryGetPointerSamples(out var samples))
		{
			PointerMove(hooks, samples);
		}
	}

	public void PointerUp(FaderHooks<TKey> hooks, UiEventData data)
	{
		if (data.TryGetPointerUp(out var up))
		{
			PointerUp(hooks, up);
		}
	}

	public void Adjust(FaderHooks<TKey> hooks, UiEventData data)
	{
		if (Level(data) is { } level)
		{
			Adjust(hooks, level);
		}
	}

	public void Change(FaderHooks<TKey> hooks, UiEventData data)
	{
		if (Level(data) is { } level)
		{
			Change(hooks, level);
		}
	}

	internal void PointerDown(FaderHooks<TKey> hooks, UiPointerDown down)
	{
		if (_stream is null)
		{
			return;
		}

		lock (_lock)
		{
			if (_disposed)
			{
				return;
			}

			var drag = Find(hooks);
			if (!FaderStream.Channel.Measures(down, hooks.Vertical))
			{
				if (drag is { State: DragState.Dormant })
				{
					_drags.Remove(hooks.Key);
				}

				return;
			}

			// A second finger on a control.
			if (drag is { State: DragState.Active or DragState.Released, PointerId: { } finger } && finger != down.Sample.Id)
			{
				return;
			}

			var level = drag is { State: not DragState.Dormant } ? drag.Value : hooks.Level();
			drag ??= Add(hooks);
			drag.Channel ??= _stream.Open(hooks.Vertical, hooks.Steps, hooks.Snap, hooks.Send);
			drag.State = DragState.Active;
			drag.PointerId = down.Sample.Id;
			drag.Lifted = false;
			drag.Final = null;
			drag.Value = level;
			drag.At = _clock();
			drag.Channel.Down(down, level);
			Arm();
		}

		hooks.Held(true);
	}

	internal void PointerMove(FaderHooks<TKey> hooks, IReadOnlyList<UiPointerSample> samples)
	{
		lock (_lock)
		{
			if (_disposed || Find(hooks) is not { Channel: { } channel, PointerId: { } finger } drag)
			{
				return;
			}

			if (drag.State == DragState.Dormant && Contains(samples, finger))
			{
				drag.State = DragState.Active;
				drag.Final = null;
				channel.Resume();
			}

			if (drag.State != DragState.Active || !channel.Ingest(samples))
			{
				return;
			}

			drag.At = _clock();
			Arm();
		}

		hooks.Held(true);
	}

	internal void PointerUp(FaderHooks<TKey> hooks, UiPointerUp up)
	{
		lock (_lock)
		{
			if (Find(hooks) is not { Channel: { } channel } drag || drag.PointerId != up.Sample.Id)
			{
				return;
			}

			if (drag.State == DragState.Dormant)
			{
				_drags.Remove(hooks.Key);
				return;
			}

			drag.Lifted = true;
			if (drag.State != DragState.Active)
			{
				return;
			}

			if (!up.Cancelled)
			{
				channel.Ingest(up.Sample);
			}

			Release(drag);
		}
	}

	public void DragEnd(FaderHooks<TKey> hooks)
	{
		lock (_lock)
		{
			if (Find(hooks) is { State: DragState.Active } drag)
			{
				Release(drag);
			}
		}
	}

	internal void Adjust(FaderHooks<TKey> hooks, double level)
	{
		var fallback = false;
		lock (_lock)
		{
			if (_disposed)
			{
				return;
			}

			var drag = Find(hooks);
			if (drag is { Channel: { } channel, PointerId: not null })
			{
				if (drag.State == DragState.Dormant)
				{
					drag.State = DragState.Active;
					drag.Final = null;
					channel.Resume();
				}

				if (drag.State != DragState.Active)
				{
					return;
				}

				channel.Check(level);
			}
			else
			{
				drag ??= Add(hooks);
				fallback = true;
				Arm();
			}

			drag.Value = level;
			drag.At = _clock();
		}

		hooks.Held(!fallback);
		if (fallback)
		{
			hooks.Fallback(level);
		}
	}

	internal void Change(FaderHooks<TKey> hooks, double level)
	{
		lock (_lock)
		{
			if (_disposed)
			{
				return;
			}

			var drag = Find(hooks);
			if (drag is { State: not DragState.Dormant, Channel: not null, PointerId: not null })
			{
				drag.Final = level;
				drag.Value = level;
				Finish(drag);
				return;
			}

			if (drag is not null)
			{
				_drags.Remove(hooks.Key);
			}
		}

		hooks.Fallback(level);
		hooks.Ended(level);
	}

	public void Dispose()
	{
		lock (_lock)
		{
			_disposed = true;
			foreach (var drag in _drags.Values)
			{
				drag.Channel?.Cancel();
			}

			_drags.Clear();
			_timer?.Dispose();
		}
	}

	internal void Sweep()
	{
		List<Drag>? ended = null;
		lock (_lock)
		{
			if (_disposed)
			{
				return;
			}

			var now = _clock();
			var waiting = false;
			foreach (var drag in _drags.Values)
			{
				var over = drag.State switch
				{
					DragState.Active => now - drag.At >= IdleMs,
					DragState.Released => now - drag.At >= ReleaseMs,
					_ => false,
				};

				if (!over)
				{
					waiting |= drag.State is DragState.Active or DragState.Released;
				}
				else if (drag is { Channel: not null, PointerId: not null })
				{
					Finish(drag);
				}
				else
				{
					(ended ??= []).Add(drag);
				}
			}

			ended?.ForEach(drag => _drags.Remove(drag.Hooks.Key));
			if (!waiting && _armed)
			{
				_armed = false;
				_timer?.Change(Timeout.Infinite, Timeout.Infinite);
			}
		}

		ended?.ForEach(drag => drag.Hooks.Ended(drag.Value));
	}

	private static double? Level(UiEventData data) =>
		data.Raw is { ValueKind: JsonValueKind.Number } raw ? Math.Clamp(raw.GetDouble(), 0, 1) : null;

	private static bool Contains(IReadOnlyList<UiPointerSample> samples, int finger)
	{
		for (var i = 0; i < samples.Count; i++)
		{
			if (samples[i].Id == finger)
			{
				return true;
			}
		}

		return false;
	}

	private Drag? Find(FaderHooks<TKey> hooks)
	{
		if (!_drags.TryGetValue(hooks.Key, out var drag))
		{
			return null;
		}

		drag.Hooks = hooks;
		return drag;
	}

	// Under _lock.
	private Drag Add(FaderHooks<TKey> hooks)
	{
		var drag = new Drag(hooks) { Value = hooks.Level() };
		_drags[hooks.Key] = drag;
		return drag;
	}

	// Under _lock.
	private void Release(Drag drag)
	{
		drag.State = DragState.Released;
		drag.At = _clock();
		Arm();
	}

	// Under _lock.
	private void Finish(Drag drag)
	{
		drag.State = DragState.Finishing;
		drag.Channel!.Finish(drag.Final, level => Complete(drag, level));
	}

	// From the stream's tick.
	private void Complete(Drag drag, double level)
	{
		FaderHooks<TKey> hooks;
		lock (_lock)
		{
			if (_disposed || drag.State != DragState.Finishing || !_drags.TryGetValue(drag.Hooks.Key, out var current) || current != drag)
			{
				return;
			}

			drag.Value = level;
			if (drag.Lifted)
			{
				_drags.Remove(drag.Hooks.Key);
			}
			else
			{
				drag.State = DragState.Dormant;
			}

			hooks = drag.Hooks;
		}

		hooks.Ended(level);
	}

	// Under _lock. Runs only while something is dragged.
	private void Arm()
	{
		if (_armed || !_timed)
		{
			return;
		}

		_armed = true;
		_timer ??= new Timer(_ => Sweep());
		_timer.Change(SweepInterval, SweepInterval);
	}

	private sealed class Drag(FaderHooks<TKey> hooks)
	{
		public FaderHooks<TKey> Hooks { get; set; } = hooks;

		public DragState State { get; set; }

		public FaderStream.Channel? Channel { get; set; }

		public int? PointerId { get; set; }

		public bool Lifted { get; set; }

		// The last level knowns
		public double Value { get; set; }

		// change's.
		public double? Final { get; set; }

		public long At { get; set; }
	}
}
