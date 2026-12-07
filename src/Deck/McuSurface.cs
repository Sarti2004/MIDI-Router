using System.Collections.Concurrent;
using MIDIRouter.Routing;

namespace MIDIRouter.Deck;

internal enum McuLight : byte
{
	Off,

	On,

	Blink,
}

internal sealed class McuSurface : IDisposable
{
	public const string PortName = "MIDI Router MCU";

	public const int Strips = 8;
	public const int CellLength = 7;
	public const int LineLength = Strips * CellLength;
	public const int FaderMax = 0x3FFF;

	public const int RecArm = 0x00;
	public const int Solo = 0x08;
	public const int Mute = 0x10;
	public const int Select = 0x18;
	public const int BankLeft = 0x2E;
	public const int BankRight = 0x2F;
	public const int ChannelLeft = 0x30;
	public const int ChannelRight = 0x31;
	public const int Stop = 0x5D;
	public const int Play = 0x5E;
	public const int Record = 0x5F;
	public const int FaderTouch = 0x68;

	// The master fader is the ninth
	private const int Faders = Strips + 1;

	private const byte DeviceQuery = 0x00;
	private const byte HostQuery = 0x01;
	private const byte HostReply = 0x02;
	private const byte ConnectionConfirmed = 0x03;
	private const byte Display = 0x12;
	private const byte VersionRequest = 0x13;
	private const byte VersionReply = 0x14;
	private const byte FadersToMinimum = 0x61;
	private const byte AllLedsOff = 0x62;
	private const byte Reset = 0x63;

	// DAW echoes of a fader the user moves are ignored while it is touched and this long after.
	private const long TouchHoldMs = 400;

	// A touch the client never ended is let go this long after the fader last moved, unless pinned by a finger's drag.
	private static readonly TimeSpan TouchIdle = TimeSpan.FromSeconds(1);

	private static readonly byte[] Header = [0x00, 0x00, 0x66, 0x14];
	private static readonly byte[] Serial = "MRMCU01"u8.ToArray();
	private static readonly byte[] Version = "V1.02"u8.ToArray();

	private readonly DevicePort? _port;
	private readonly Action<ShortMessage> _sendShort;
	private readonly Action<byte[]> _sendSysEx;
	private readonly Func<bool> _isOn;
	private readonly Lock _lock = new();
	private readonly char[] _display = new char[2 * LineLength];
	private readonly McuLight[] _lights = new McuLight[128];
	private readonly int[] _faders = new int[Faders];
	private readonly bool[] _touched = new bool[Faders];

	// Touched by a finger whose pointer events drive the fader: held until its drag ends, past the idle backstop.
	private readonly bool[] _pinned = new bool[Faders];
	private readonly long[] _movedAt = new long[Faders];
	private readonly ConcurrentDictionary<int, bool> _held = new();
	private readonly Timer _touchTimer;

	public McuSurface(DevicePort port)
		: this(port.SendShort, body => port.SendSysEx(body), () => port.State == DevicePortState.On)
	{
		_port = port;
		port.ShortReceived += Receive;
		port.SysExReceived += ReceiveSysEx;
		port.StateChanged += OnPowerChanged;
	}

	// For tests: what goes out, and whether the port is on.
	internal McuSurface(Action<ShortMessage> sendShort, Action<byte[]> sendSysEx, Func<bool> isOn)
	{
		_sendShort = sendShort;
		_sendSysEx = sendSysEx;
		_isOn = isOn;
		Array.Fill(_display, ' ');
		_touchTimer = new Timer(_ => ReleaseIdleTouches());
	}

	// The strip whose name or value changed.
	public event Action<int>? DisplayChanged;

	// The note whose LED changed.
	public event Action<int>? LightChanged;

	// The fader the DAW moved, 0-8.
	public event Action<int>? FaderMoved;

	public bool IsOn => _isOn();

	public static bool Drops(ShortMessage message) =>
		(message.Status & 0xF0) == 0xD0 || (message.Status == 0xB0 && message.Data1 is >= 64 and <= 75);

	public string Text(int line, int strip)
	{
		lock (_lock)
		{
			return new string(_display, (line * LineLength) + (strip * CellLength), CellLength).TrimEnd();
		}
	}

	public McuLight Light(int note)
	{
		lock (_lock)
		{
			return _lights[note & 0x7F];
		}
	}

	public double Fader(int fader)
	{
		lock (_lock)
		{
			return _faders[fader] / (double)FaderMax;
		}
	}

	public void Press(int note)
	{
		if (!IsOn)
		{
			return;
		}

		_held[note] = true;
		_sendShort(Note(note, 127));
	}

	public void Release(int note)
	{
		if (_held.TryRemove(note, out _) && IsOn)
		{
			_sendShort(Note(note, 0));
		}
	}

	public void Touch(int fader, bool touched, bool pinned = false)
	{
		lock (_lock)
		{
			if (!touched)
			{
				_pinned[fader] = false;
			}
			else if (pinned)
			{
				_pinned[fader] = true;
			}

			if (_touched[fader] == touched)
			{
				return;
			}

			_touched[fader] = touched;
			_movedAt[fader] = Environment.TickCount64;
		}

		if (touched)
		{
			_touchTimer.Change(TouchIdle, Timeout.InfiniteTimeSpan);
		}

		if (IsOn)
		{
			_sendShort(Note(FaderTouch + fader, touched ? 127 : 0));
		}
	}

	public void Move(int fader, double level)
	{
		if (!IsOn)
		{
			return;
		}

		Touch(fader, true);
		var value = (int)Math.Round(Math.Clamp(level, 0, 1) * FaderMax);
		lock (_lock)
		{
			_movedAt[fader] = Environment.TickCount64;
			if (_faders[fader] == value)
			{
				return;
			}

			_faders[fader] = value;
		}

		_touchTimer.Change(TouchIdle, Timeout.InfiniteTimeSpan);
		_sendShort(new ShortMessage((byte)(0xE0 | fader), (byte)(value & 0x7F), (byte)(value >> 7)));
	}

	public void ReleaseAll()
	{
		foreach (var note in _held.Keys)
		{
			Release(note);
		}

		for (var fader = 0; fader < Faders; fader++)
		{
			Touch(fader, false);
		}
	}

	public void Dispose()
	{
		if (_port is { } port)
		{
			port.ShortReceived -= Receive;
			port.SysExReceived -= ReceiveSysEx;
			port.StateChanged -= OnPowerChanged;
		}

		_touchTimer.Dispose();
	}

	internal void Receive(ShortMessage message)
	{
		var channel = message.Status & 0x0F;
		switch (message.Status & 0xF0)
		{
			case 0x80:
				SetLight(message.Data1, 0);
				break;
			case 0x90:
				SetLight(message.Data1, message.Data2);
				break;
			case 0xE0 when channel < Faders:
				Follow(channel, message.Data1 | (message.Data2 << 7));
				break;
		}
	}

	// body: what came between F0 and F7.
	internal void ReceiveSysEx(byte[] body)
	{
		if (body.Length <= Header.Length || !body.AsSpan().StartsWith(Header))
		{
			return;
		}

		var data = body.AsSpan(Header.Length + 1);
		switch (body[Header.Length])
		{
			// The handshake
			case DeviceQuery:
				Reply([HostQuery, .. Serial, 0x00, 0x00, 0x00, 0x00]);
				break;
			case HostReply:
				Reply([ConnectionConfirmed, .. Serial]);
				break;
			case VersionRequest:
				Reply([VersionReply, .. Version]);
				break;
			case Display when data.Length > 0:
				WriteDisplay(data[0], data[1..]);
				break;
			case FadersToMinimum:
				Clear(display: false, lights: false, faders: true);
				break;
			case AllLedsOff:
				Clear(display: false, lights: true, faders: false);
				break;
			case Reset:
				Clear(display: true, lights: true, faders: true);
				break;
		}
	}

	private void Reply(byte[] message)
	{
		if (IsOn)
		{
			_sendSysEx([.. Header, .. message]);
		}
	}

	private void WriteDisplay(int offset, ReadOnlySpan<byte> text)
	{
		var changed = new bool[Strips];
		lock (_lock)
		{
			for (var i = 0; i < text.Length && offset + i < _display.Length; i++)
			{
				var position = offset + i;
				var character = text[i] is >= 0x20 and < 0x7F ? (char)text[i] : ' ';
				if (_display[position] != character)
				{
					_display[position] = character;
					changed[position % LineLength / CellLength] = true;
				}
			}
		}

		for (var strip = 0; strip < Strips; strip++)
		{
			if (changed[strip])
			{
				DisplayChanged?.Invoke(strip);
			}
		}
	}

	private void SetLight(int note, int velocity)
	{
		var light = velocity switch
		{
			0 => McuLight.Off,
			1 => McuLight.Blink,
			_ => McuLight.On,
		};

		lock (_lock)
		{
			if (_lights[note] == light)
			{
				return;
			}

			_lights[note] = light;
		}

		LightChanged?.Invoke(note);
	}

	private void Follow(int fader, int value)
	{
		lock (_lock)
		{
			if (_touched[fader] || Environment.TickCount64 - _movedAt[fader] < TouchHoldMs || _faders[fader] == value)
			{
				return;
			}

			_faders[fader] = value;
		}

		FaderMoved?.Invoke(fader);
	}

	private void ReleaseIdleTouches()
	{
		var waiting = false;
		for (var fader = 0; fader < Faders; fader++)
		{
			bool idle;
			lock (_lock)
			{
				if (!_touched[fader] || _pinned[fader])
				{
					continue;
				}

				idle = Environment.TickCount64 - _movedAt[fader] >= (long)TouchIdle.TotalMilliseconds;
			}

			if (idle)
			{
				Touch(fader, false);
			}
			else
			{
				waiting = true;
			}
		}

		if (waiting)
		{
			try
			{
				_touchTimer.Change(TouchIdle, Timeout.InfiniteTimeSpan);
			}
			catch (ObjectDisposedException)
			{
			}
		}
	}

	// What the DAW said means nothing once the port is gone.
	private void OnPowerChanged()
	{
		if (IsOn)
		{
			return;
		}

		_held.Clear();
		lock (_lock)
		{
			Array.Clear(_touched);
			Array.Clear(_pinned);
		}

		Clear(display: true, lights: true, faders: true);
	}

	private void Clear(bool display, bool lights, bool faders)
	{
		var strips = new List<int>();
		var notes = new List<int>();
		var moved = new List<int>();
		lock (_lock)
		{
			if (display)
			{
				for (var strip = 0; strip < Strips; strip++)
				{
					if (IsBlank(strip))
					{
						continue;
					}

					strips.Add(strip);
					for (var line = 0; line < 2; line++)
					{
						Array.Fill(_display, ' ', (line * LineLength) + (strip * CellLength), CellLength);
					}
				}
			}

			if (lights)
			{
				for (var note = 0; note < _lights.Length; note++)
				{
					if (_lights[note] != McuLight.Off)
					{
						_lights[note] = McuLight.Off;
						notes.Add(note);
					}
				}
			}

			if (faders)
			{
				for (var fader = 0; fader < Faders; fader++)
				{
					if (_faders[fader] != 0)
					{
						_faders[fader] = 0;
						moved.Add(fader);
					}
				}
			}
		}

		strips.ForEach(strip => DisplayChanged?.Invoke(strip));
		notes.ForEach(note => LightChanged?.Invoke(note));
		moved.ForEach(fader => FaderMoved?.Invoke(fader));
	}

	// Under _lock.
	private bool IsBlank(int strip)
	{
		for (var line = 0; line < 2; line++)
		{
			for (var i = 0; i < CellLength; i++)
			{
				if (_display[(line * LineLength) + (strip * CellLength) + i] != ' ')
				{
					return false;
				}
			}
		}

		return true;
	}

	private static ShortMessage Note(int note, int velocity) => new(0x90, (byte)note, (byte)velocity);
}
