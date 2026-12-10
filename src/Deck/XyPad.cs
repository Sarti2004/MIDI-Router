using System.Globalization;
using MacroDeck.Ui.Dsl;
using MIDIRouter.Routing;

namespace MIDIRouter.Deck;

internal enum XyPadPart
{
	X,
	Y,
	Touch,
}

internal sealed record XyPadSettings(int Channel, int X, int Y, int? Touch, bool Fine, bool Return)
{
	public const string ActionId = "xy-pad";
	public const string XParameter = "x";
	public const string YParameter = "y";
	public const string TouchParameter = "touch";
	public const string FineParameter = "14-bit";
	public const string ReturnParameter = "return";

	// A 14-bit CC sends its fine value on the CC 32 above.
	public const int FineOffset = 32;

	public int Max => Fine ? 16383 : 127;

	public int Center => Fine ? 8192 : DeviceActions.Center;

	// Not CC 0, whose fine CC is bank select's, nor 6, data entry.
	public static bool FitsFine(int controller) => controller is >= 1 and < FineOffset and not 6;

	public bool FineFits => !Fine || (FitsFine(X) && FitsFine(Y));

	public bool Distinct => Bindings().Distinct().Count() == Bindings().Count();

	public static XyPadSettings Of(DeviceElement pad)
	{
		var parameters = pad.Parameters;
		var settings = new XyPadSettings(
			DeviceActions.Number(parameters, DeviceActions.ChannelParameter, 1, 16, 1),
			DeviceActions.Number(parameters, XParameter, 0, 127, 20),
			DeviceActions.Number(parameters, YParameter, 0, 127, 21),
			parameters.GetValueOrDefault(TouchParameter) is not null ? DeviceActions.Number(parameters, TouchParameter, 0, 127, 22) : null,
			Flag(parameters, FineParameter),
			Flag(parameters, ReturnParameter));
		return settings.FineFits ? settings : settings with { Fine = false };
	}

	public Dictionary<string, object?> ToParameters()
	{
		var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
		{
			[DeviceActions.ChannelParameter] = (double)Channel,
			[XParameter] = (double)X,
			[YParameter] = (double)Y,
			[FineParameter] = Fine,
			[ReturnParameter] = Return,
		};
		if (Touch is { } touch)
		{
			parameters[TouchParameter] = (double)touch;
		}

		return parameters;
	}

	public IEnumerable<MidiBinding> Bindings()
	{
		yield return Cc(X);
		yield return Cc(Y);
		if (Fine)
		{
			yield return Cc(X + FineOffset);
			yield return Cc(Y + FineOffset);
		}

		if (Touch is { } touch)
		{
			yield return Cc(touch);
		}
	}

	public int Value(double fraction) => (int)Math.Round(Math.Clamp(fraction, 0, 1) * Max);

	// MSB then LSB in 14-bit.
	public void Send(IMidiOut output, int controller, int value)
	{
		if (Fine)
		{
			output.SendControlChange(Channel, controller, value >> 7);
			output.SendControlChange(Channel, controller + FineOffset, value & 0x7F);
		}
		else
		{
			output.SendControlChange(Channel, controller, value);
		}
	}

	public double? Follow(int controller, DeviceMessage message, double current)
	{
		if (message.Kind != MidiMessageKind.ControlChange || message.Channel != Channel)
		{
			return null;
		}

		if (message.Number == controller)
		{
			return (Fine ? message.Value << 7 : message.Value) / (double)Max;
		}

		return Fine && message.Number == controller + FineOffset
			? ((Value(current) & ~0x7F) | message.Value) / (double)Max
			: null;
	}

	public override string ToString() => Touch is { } touch
		? string.Create(CultureInfo.InvariantCulture, $"X CC {X}, Y CC {Y}, touch CC {touch}, channel {Channel}{(Fine ? ", 14-bit" : "")}")
		: string.Create(CultureInfo.InvariantCulture, $"X CC {X}, Y CC {Y}, channel {Channel}{(Fine ? ", 14-bit" : "")}");

	private MidiBinding Cc(int number) => new(MidiMessageKind.ControlChange, Channel, number);

	private static bool Flag(IReadOnlyDictionary<string, object?> parameters, string name) =>
		parameters.GetValueOrDefault(name) is true or "true" or "True";
}

internal sealed class XyPads(IMidiOut output, Func<bool> isOn)
{
	private const long EchoMs = 400;

	private readonly Lock _lock = new();
	private readonly Dictionary<string, PadState> _pads = new(StringComparer.Ordinal);

	public event Action<string>? Changed;

	public bool Touch(DeviceElement element, object owner, double x, double y)
	{
		lock (_lock)
		{
			var pad = Pad(element);
			if (!isOn() || (pad.Owner is not null && pad.Owner != owner))
			{
				return false;
			}

			var settings = XyPadSettings.Of(element);
			pad.Owner = owner;
			pad.Held = settings;
			pad.X = x;
			pad.Y = y;
			if (settings.Touch is { } touch)
			{
				output.SendControlChange(settings.Channel, touch, 127);
			}

			pad.SentX = settings.Value(x);
			pad.SentY = settings.Value(y);
			settings.Send(output, settings.X, pad.SentX);
			settings.Send(output, settings.Y, pad.SentY);
		}

		Changed?.Invoke(element.Id);
		return true;
	}

	public void Move(DeviceElement element, object owner, double x, double y)
	{
		lock (_lock)
		{
			if (!_pads.TryGetValue(element.Id, out var pad) || pad.Owner != owner || pad.Held is not { } settings
				|| (pad.X == x && pad.Y == y))
			{
				return;
			}

			pad.X = x;
			pad.Y = y;
			if (settings.Value(x) != pad.SentX)
			{
				pad.SentX = settings.Value(x);
				settings.Send(output, settings.X, pad.SentX);
			}

			if (settings.Value(y) != pad.SentY)
			{
				pad.SentY = settings.Value(y);
				settings.Send(output, settings.Y, pad.SentY);
			}
		}

		Changed?.Invoke(element.Id);
	}

	public void Release(string elementId, object owner)
	{
		lock (_lock)
		{
			if (!_pads.TryGetValue(elementId, out var pad) || pad.Owner != owner)
			{
				return;
			}

			Release(pad);
		}

		Changed?.Invoke(elementId);
	}

	public void ReleaseAll()
	{
		List<string> released = [];
		lock (_lock)
		{
			foreach (var (elementId, pad) in _pads)
			{
				if (pad.Owner is not null)
				{
					Release(pad);
					released.Add(elementId);
				}
			}
		}

		released.ForEach(elementId => Changed?.Invoke(elementId));
	}

	public (double X, double Y, bool Touched) Position(DeviceElement element)
	{
		lock (_lock)
		{
			var pad = Pad(element);
			return (pad.X, pad.Y, pad.Owner is not null);
		}
	}

	public MidiBinding? Send(DeviceElement element, XyPadPart part)
	{
		lock (_lock)
		{
			var pad = Pad(element);
			var settings = pad.Held ?? XyPadSettings.Of(element);
			if (!isOn() || (part == XyPadPart.Touch && settings.Touch is null))
			{
				return null;
			}

			switch (part)
			{
				case XyPadPart.X:
					settings.Send(output, settings.X, settings.Value(pad.X));
					return new MidiBinding(MidiMessageKind.ControlChange, settings.Channel, settings.X);
				case XyPadPart.Y:
					settings.Send(output, settings.Y, settings.Value(pad.Y));
					return new MidiBinding(MidiMessageKind.ControlChange, settings.Channel, settings.Y);
				default:
					output.SendControlChange(settings.Channel, settings.Touch!.Value, pad.Owner is null ? 0 : 127);
					return new MidiBinding(MidiMessageKind.ControlChange, settings.Channel, settings.Touch.Value);
			}
		}
	}

	public void Follow(DeviceElement element, DeviceMessage message)
	{
		var settings = XyPadSettings.Of(element);
		lock (_lock)
		{
			var pad = Pad(element);
			if (pad.Owner is not null || Environment.TickCount64 - pad.ReleasedAt < EchoMs)
			{
				return;
			}

			var x = settings.Follow(settings.X, message, pad.X) ?? pad.X;
			var y = settings.Follow(settings.Y, message, pad.Y) ?? pad.Y;
			if (x == pad.X && y == pad.Y)
			{
				return;
			}

			pad.X = x;
			pad.Y = y;
		}

		Changed?.Invoke(element.Id);
	}

	private void Release(PadState pad)
	{
		var settings = pad.Held!;
		pad.Owner = null;
		pad.Held = null;
		pad.ReleasedAt = Environment.TickCount64;
		if (settings.Touch is { } touch)
		{
			output.SendControlChange(settings.Channel, touch, 0);
		}

		if (settings.Return)
		{
			pad.X = pad.Y = settings.Center / (double)settings.Max;
			settings.Send(output, settings.X, settings.Center);
			settings.Send(output, settings.Y, settings.Center);
		}
	}

	private PadState Pad(DeviceElement element)
	{
		if (!_pads.TryGetValue(element.Id, out var pad))
		{
			var settings = XyPadSettings.Of(element);
			pad = new PadState { X = settings.Center / (double)settings.Max, Y = settings.Center / (double)settings.Max };
			_pads[element.Id] = pad;
		}

		return pad;
	}

	private sealed class PadState
	{
		public object? Owner { get; set; }

		public XyPadSettings? Held { get; set; }

		// 0 to 1, Y from the bottom.
		public double X { get; set; }

		public double Y { get; set; }

		public int SentX { get; set; }

		public int SentY { get; set; }

		public long ReleasedAt { get; set; }
	}
}

internal sealed class XyTouches : IDisposable
{
	private const long IdleMs = 10000;

	private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(1);

	private readonly XyPads _pads;
	private readonly Func<long> _clock;
	private readonly bool _timed;
	private readonly Lock _lock = new();
	private readonly Dictionary<string, Touch> _touches = new(StringComparer.Ordinal);
	private Timer? _timer;
	private bool _armed;
	private bool _disposed;

	public XyTouches(XyPads pads)
		: this(pads, () => Environment.TickCount64, timed: true)
	{
	}

	// for tests
	internal XyTouches(XyPads pads, Func<long> clock, bool timed)
	{
		_pads = pads;
		_clock = clock;
		_timed = timed;
	}

	public void PointerDown(DeviceElement pad, UiEventData data)
	{
		if (data.TryGetPointerDown(out var down))
		{
			Down(pad, down);
		}
	}

	public void PointerMove(DeviceElement pad, UiEventData data)
	{
		if (data.TryGetPointerSamples(out var samples))
		{
			Move(pad, samples);
		}
	}

	public void PointerUp(DeviceElement pad, UiEventData data)
	{
		if (data.TryGetPointerUp(out var up))
		{
			Up(pad, up);
		}
	}

	internal void Down(DeviceElement pad, UiPointerDown down)
	{
		if (down.Width <= 0 || down.Height <= 0)
		{
			return;
		}

		lock (_lock)
		{
			if (_disposed || (_touches.TryGetValue(pad.Id, out var held) && !held.Idle && held.Finger != down.Sample.Id))
			{
				return;
			}

			var touch = new Touch(pad.Id, down.Sample.Id, down.Width, down.Height) { At = _clock() };
			if (!_pads.Touch(pad, this, touch.X(down.Sample), touch.Y(down.Sample)))
			{
				return;
			}

			_touches[pad.Id] = touch;
			Arm();
		}
	}

	internal void Move(DeviceElement pad, IReadOnlyList<UiPointerSample> samples)
	{
		lock (_lock)
		{
			if (_disposed || !_touches.TryGetValue(pad.Id, out var touch) || Latest(samples, touch.Finger) is not { } sample)
			{
				return;
			}

			if (!touch.Idle)
			{
				_pads.Move(pad, this, touch.X(sample), touch.Y(sample));
			}
			else if (_pads.Touch(pad, this, touch.X(sample), touch.Y(sample)))
			{
				touch.Idle = false;
			}
			else
			{
				return;
			}

			touch.At = _clock();
			Arm();
		}
	}

	internal void Up(DeviceElement pad, UiPointerUp up)
	{
		lock (_lock)
		{
			if (!_touches.TryGetValue(pad.Id, out var touch) || touch.Finger != up.Sample.Id)
			{
				return;
			}

			_touches.Remove(pad.Id);
			if (touch.Idle)
			{
				return;
			}

			if (!up.Cancelled)
			{
				_pads.Move(pad, this, touch.X(up.Sample), touch.Y(up.Sample));
			}

			_pads.Release(pad.Id, this);
		}
	}

	internal void Sweep()
	{
		lock (_lock)
		{
			if (_disposed)
			{
				return;
			}

			var now = _clock();
			var waiting = false;
			foreach (var touch in _touches.Values.Where(touch => !touch.Idle))
			{
				if (now - touch.At >= IdleMs)
				{
					touch.Idle = true;
					_pads.Release(touch.PadId, this);
				}
				else
				{
					waiting = true;
				}
			}

			if (!waiting && _armed)
			{
				_armed = false;
				_timer?.Change(Timeout.Infinite, Timeout.Infinite);
			}
		}
	}

	public void Dispose()
	{
		lock (_lock)
		{
			if (_disposed)
			{
				return;
			}

			_disposed = true;
			foreach (var touch in _touches.Values.Where(touch => !touch.Idle))
			{
				_pads.Release(touch.PadId, this);
			}

			_touches.Clear();
			_timer?.Dispose();
		}
	}

	private static UiPointerSample? Latest(IReadOnlyList<UiPointerSample> samples, int finger)
	{
		UiPointerSample? latest = null;
		foreach (var sample in samples)
		{
			if (sample.Id == finger && (latest is not { } known || sample.TimeMs >= known.TimeMs))
			{
				latest = sample;
			}
		}

		return latest;
	}

	// Under _lock. Runs only while a pad is held.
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

	private sealed class Touch(string padId, int finger, double width, double height)
	{
		public string PadId { get; } = padId;

		public int Finger { get; } = finger;

		public long At { get; set; }

		public bool Idle { get; set; }

		// Y is 0 at the bottom.
		public double X(UiPointerSample sample) => Math.Clamp(sample.X / width, 0, 1);

		public double Y(UiPointerSample sample) => Math.Clamp(1 - (sample.Y / height), 0, 1);
	}
}
