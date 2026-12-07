using MacroDeck.Ui.Runtime;
using Serilog;

namespace MIDIRouter.Deck;

internal sealed class ViewPacer(ILogger logger) : IDisposable
{
	public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(50);

	private readonly ILogger _logger = logger.ForContext<ViewPacer>();

	private readonly Lock _lock = new();

	private readonly Lock _drawLock = new();

	private Dictionary<object, Action> _pending = new(ReferenceEqualityComparer.Instance);
	private Dictionary<object, Action> _drawing = new(ReferenceEqualityComparer.Instance);
	private UiView? _view;
	private Timer? _timer;
	private bool _armed;
	private bool _disposed;

	public void Attach(UiView view)
	{
		lock (_lock)
		{
			if (_disposed || _view is not null)
			{
				return;
			}

			_view = view;
			_timer = new Timer(_ => Tick());
			Arm();
		}
	}

	public void Set<T>(UiState<T> state, T value) => Post(state, () => state.Set(value));

	public void Post(object key, Action draw)
	{
		lock (_lock)
		{
			if (_disposed)
			{
				return;
			}

			_pending[key] = draw;
			Arm();
		}
	}

	public void Dispose()
	{
		lock (_drawLock)
		{
			lock (_lock)
			{
				_disposed = true;
				_pending.Clear();
				_timer?.Dispose();
			}
		}
	}

	// Under _lock. Not while a tick is under way: it arms again when it ends.
	private void Arm()
	{
		if (_armed || _timer is null || _pending.Count == 0)
		{
			return;
		}

		_armed = true;
		_timer.Change(Interval, Timeout.InfiniteTimeSpan);
	}

	private void Tick()
	{
		lock (_drawLock)
		{
			lock (_lock)
			{
				if (_disposed)
				{
					return;
				}

				(_pending, _drawing) = (_drawing, _pending);
			}

			try
			{
				using (_view!.Batch())
				{
					foreach (var draw in _drawing.Values)
					{
						draw();
					}
				}
			}
			catch (Exception ex)
			{
				_logger.Warning(ex, "The mixer failed to update.");
			}
			finally
			{
				_drawing.Clear();
			}
		}

		lock (_lock)
		{
			_armed = false;
			if (!_disposed)
			{
				Arm();
			}
		}
	}
}
