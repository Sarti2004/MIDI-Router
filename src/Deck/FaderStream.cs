using System.Diagnostics;
using MacroDeck.Ui.Dsl;
using Serilog;

namespace MIDIRouter.Deck;

internal sealed class FaderStream : IDisposable
{
	public const double DefaultDelayMs = 0;

	// A batch is late past this.
	private const double LateMs = 1;

	// The client's clock against ours: the least lag in bucket and the last, so a slower network shows within a second.
	private const double OffsetBucketMs = 500;

	// An adjust is the client's level about when it arrived
	private const double CheckBeforeMs = 150;
	private const double CheckAfterMs = 40;
	private const double CheckTolerance = 0.02;

	// ~600 ms of samples: far more than the delay ever holds back.
	private const int Capacity = 128;

	private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(5);

	private readonly ILogger _logger;
	private readonly Func<double> _clock;
	private readonly double _delay;

	// Every channel's state. Never held while sending.
	private readonly Lock _lock = new();

	// One tick at a time, so what a fader sends goes out in order.
	private readonly Lock _tickLock = new();
	private readonly List<Channel> _active = [];
	private readonly List<(Channel Channel, int Value)> _sends = [];
	private readonly List<(Action<double> Done, double Level)> _finished = [];
	private readonly Timer? _timer;
	private bool _running;
	private bool _disposed;

	public FaderStream(ILogger logger, double delayMs = DefaultDelayMs)
		: this(logger, delayMs, () => Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency), timer: true)
	{
	}

	// For tests
	internal FaderStream(ILogger logger, double delayMs, Func<double> clock, bool timer)
	{
		_logger = logger.ForContext<FaderStream>();
		_delay = Math.Max(0, delayMs);
		_clock = clock;
		_timer = timer ? new Timer(_ => Tick()) : null;
	}

	// A fader's channel
	public Channel Open(bool vertical, int steps, Func<int, int>? snap, Action<int> send) => new(this, vertical, steps, snap, send);

	public void Dispose()
	{
		lock (_tickLock)
		{
			lock (_lock)
			{
				_disposed = true;
				_active.Clear();
				_timer?.Dispose();
			}
		}
	}

	internal void Tick()
	{
		lock (_tickLock)
		{
			lock (_lock)
			{
				if (_disposed)
				{
					return;
				}

				var now = _clock();
				for (var i = _active.Count - 1; i >= 0; i--)
				{
					if (_active[i].Play(now))
					{
						_active.RemoveAt(i);
					}
				}

				if (_active.Count == 0 && _running)
				{
					_running = false;
					_timer?.Change(Timeout.Infinite, Timeout.Infinite);
				}
			}

			try
			{
				foreach (var (channel, value) in _sends)
				{
					channel.Output(value);
				}

				foreach (var (done, level) in _finished)
				{
					done(level);
				}
			}
			catch (Exception ex)
			{
				_logger.Warning(ex, "A fader failed to send.");
			}
			finally
			{
				_sends.Clear();
				_finished.Clear();
			}
		}
	}

	// Under _lock.
	private void Activate(Channel channel, bool now)
	{
		if (!channel.Listed)
		{
			channel.Listed = true;
			_active.Add(channel);
		}

		if (_disposed || _timer is null)
		{
			return;
		}

		if (!_running || now)
		{
			_running = true;
			_timer.Change(now ? TimeSpan.Zero : TickInterval, TickInterval);
		}
	}

	
	internal sealed class Channel
	{
		private readonly FaderStream _stream;
		private readonly bool _vertical;
		private readonly int _steps;
		private readonly Func<int, int>? _snap;
		private readonly Action<int> _send;

		private readonly double[] _times = new double[Capacity];
		private readonly double[] _moves = new double[Capacity];
		private readonly double[] _arrivals = new double[Capacity];
		private int _count;
		private int _cursor;
		private double _lastMove;

		// A batch's samples in time order, reused.
		private UiPointerSample[] _batch = new UiPointerSample[16];

		private int _id;
		private double _startX;
		private double _startY;
		private double _width;
		private double _height;
		private double _start;

		private double _offset;
		private double _bucketMin;
		private double _previousMin;
		private double _bucketStart;
		private double _target;
		private int _sent;

		private bool _finishing;
		private double? _final;
		private Action<double>? _done;

		private bool _checking;
		private double _checkLevel;
		private double _checkAt;

		internal Channel(FaderStream stream, bool vertical, int steps, Func<int, int>? snap, Action<int> send)
		{
			_stream = stream;
			_vertical = vertical;
			_steps = steps;
			_snap = snap;
			_send = send;
		}

		// In the stream's list. Under the stream's lock.
		internal bool Listed { get; set; }

		// Whether a down's box has a length to scale the moves by. Without one, adjust drives the fader.
		public static bool Measures(UiPointerDown down, bool vertical) => (vertical ? down.Height : down.Width) > 0;

		// The finger came down at the level the client shows. Positions and the box's size are in the same units.
		public void Down(UiPointerDown down, double level)
		{
			lock (_stream._lock)
			{
				var sample = down.Sample;
				_id = sample.Id;
				_startX = sample.X;
				_startY = sample.Y;
				_width = down.Width;
				_height = down.Height;
				_start = Math.Clamp(level, 0, 1);
				_sent = Quantize(_start);
				_lastMove = 0;
				Reset();
			}
		}

		// The same finger moves again after its drag went quiet: from the same anchor.
		public void Resume()
		{
			lock (_stream._lock)
			{
				Reset();
			}
		}

		public bool Ingest(IReadOnlyList<UiPointerSample> samples)
		{
			lock (_stream._lock)
			{
				var now = _stream._clock();
				var known = _count > 0;
				var count = Sort(samples);
				var oldest = double.NaN;
				for (var i = 0; i < count; i++)
				{
					if (Add(_batch[i], now) && double.IsNaN(oldest))
					{
						oldest = _batch[i].TimeMs;
					}
				}

				return !double.IsNaN(oldest) && Pace(oldest, now, known);
			}
		}

		// The lift's position, the drag's last sample.
		public bool Ingest(UiPointerSample sample)
		{
			lock (_stream._lock)
			{
				var now = _stream._clock();
				var known = _count > 0;
				return Add(sample, now) && Pace(sample.TimeMs, now, known);
			}
		}

		// The client's own level, from adjust: checked once the samples around it are in.
		public void Check(double level)
		{
			lock (_stream._lock)
			{
				_checking = true;
				_checkLevel = Math.Clamp(level, 0, 1);
				_checkAt = _stream._clock();
				_stream.Activate(this, now: false);
			}
		}

		// Plays out what is left, sends final if given, and calls done with the level the fader ended at.
		public void Finish(double? final, Action<double> done)
		{
			lock (_stream._lock)
			{
				_finishing = true;
				_final = final;
				_done = done;
				_checking = false;
				_stream.Activate(this, now: false);
			}
		}

		public void Cancel()
		{
			lock (_stream._lock)
			{
				_finishing = false;
				_done = null;
				if (Listed)
				{
					Listed = false;
					_stream._active.Remove(this);
				}
			}
		}

		internal void Output(int value) => _send(value);

		// A tick. Returns whether the channel is done for now: caught up, or finished. Under the stream's lock.
		internal bool Play(double now)
		{
			if (_checking && now - _checkAt >= CheckAfterMs)
			{
				Reanchor();
			}

			if (_count == 0)
			{
				return _finishing ? Complete(_sent) : Rest();
			}

			var newest = _times[(_count - 1) % Capacity];
			var target = _stream._delay <= 0 ? newest : Math.Max(_target, now - _offset - _stream._delay);
			_target = target;
			var value = Quantize(_start + MoveAt(target));
			if (value != _sent)
			{
				_sent = value;
				_stream._sends.Add((this, value));
			}

			if (target < newest)
			{
				return false;
			}

			return _finishing ? Complete(value) : Rest();
		}

		private bool Rest()
		{
			if (_checking)
			{
				return false;
			}

			Listed = false;
			return true;
		}

		private bool Complete(int value)
		{
			var last = _final is { } final ? Quantize(final) : value;
			if (last != _sent)
			{
				_sent = last;
				_stream._sends.Add((this, last));
			}

			if (_done is { } done)
			{
				_stream._finished.Add((done, last / (double)_steps));
			}

			_finishing = false;
			_done = null;
			Listed = false;
			return true;
		}

		private void Reset()
		{
			_count = 0;
			_cursor = 0;
			_target = double.MinValue;
			_offset = _bucketMin = _previousMin = double.MaxValue;
			_bucketStart = double.MinValue;
			_checking = false;
			_finishing = false;
			_final = null;
			_done = null;
		}

		private int Sort(IReadOnlyList<UiPointerSample> samples)
		{
			if (_batch.Length < samples.Count)
			{
				Array.Resize(ref _batch, Math.Max(samples.Count, _batch.Length * 2));
			}

			var count = 0;
			for (var i = 0; i < samples.Count; i++)
			{
				var sample = samples[i];
				if (sample.Id != _id)
				{
					continue;
				}

				var at = count++;
				while (at > 0 && _batch[at - 1].TimeMs > sample.TimeMs)
				{
					_batch[at] = _batch[at - 1];
					at--;
				}

				_batch[at] = sample;
			}

			return count;
		}

		private bool Add(in UiPointerSample sample, double now)
		{
			if (sample.Id != _id)
			{
				return false;
			}

			var move = _vertical ? (_startY - sample.Y) / _height : (sample.X - _startX) / _width;
			if (_count > 0)
			{
				var last = (_count - 1) % Capacity;
				if (sample.TimeMs < _times[last])
				{
					return false;
				}

				if (sample.TimeMs == _times[last])
				{
					_moves[last] = _lastMove = move;
					_arrivals[last] = now;
					return true;
				}
			}

			var slot = _count % Capacity;
			_times[slot] = sample.TimeMs;
			_moves[slot] = _lastMove = move;
			_arrivals[slot] = now;
			_count++;
			_cursor = Math.Max(_cursor, _count - Capacity);

			if (now - _bucketStart >= OffsetBucketMs)
			{
				_previousMin = _bucketMin;
				_bucketMin = double.MaxValue;
				_bucketStart = now;
			}

			_bucketMin = Math.Min(_bucketMin, now - sample.TimeMs);
			_offset = Math.Min(_bucketMin, _previousMin);
			return true;
		}

		private bool Pace(double oldest, double now, bool known)
		{
			var late = _stream._delay <= 0 || (known && now - (oldest + _offset + _stream._delay) > LateMs);
			_stream.Activate(this, now: late);
			return true;
		}

		private double MoveAt(double time)
		{
			while (_cursor + 1 < _count && _times[(_cursor + 1) % Capacity] <= time)
			{
				_cursor++;
			}

			var at = _cursor % Capacity;
			if (time <= _times[at] || _cursor + 1 >= _count)
			{
				return _moves[at];
			}

			var next = (_cursor + 1) % Capacity;
			var share = (time - _times[at]) / (_times[next] - _times[at]);
			return _moves[at] + (share * (_moves[next] - _moves[at]));
		}

		private void Reanchor()
		{
			_checking = false;
			double low = double.MaxValue, high = double.MinValue;
			for (var i = Math.Max(0, _count - Capacity); i < _count; i++)
			{
				var slot = i % Capacity;
				if (_arrivals[slot] >= _checkAt - CheckBeforeMs && _arrivals[slot] <= _checkAt + CheckAfterMs)
				{
					low = Math.Min(low, _moves[slot]);
					high = Math.Max(high, _moves[slot]);
				}
			}

			if (low > high)
			{
				low = high = _lastMove;
			}

			var shift = _checkLevel < Math.Clamp(_start + low, 0, 1) - CheckTolerance ? _checkLevel - (_start + low)
				: _checkLevel > Math.Clamp(_start + high, 0, 1) + CheckTolerance ? _checkLevel - (_start + high)
				: 0;
			_start += shift;
		}

		private int Quantize(double level)
		{
			var value = (int)Math.Round(Math.Clamp(level, 0, 1) * _steps);
			return _snap?.Invoke(value) ?? value;
		}
	}
}
