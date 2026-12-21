namespace MIDIRouter.Routing;

internal sealed class MidiStreamParser(Action<ShortMessage> received, Action<byte[]>? sysExReceived)
{
	// The SysEx being read, between F0 and F7; one too long to be the device's is dropped.
	public const int SysExMaxLength = 1024;

	private readonly Lock _lock = new();
	private readonly List<byte> _sysEx = [];

	private byte _status;
	private byte _first;
	private bool _hasFirst;
	private bool _inSysEx;

	public void Take(ReadOnlySpan<byte> data)
	{
		lock (_lock)
		{
			foreach (var value in data)
			{
				Take(value);
			}
		}
	}

	private void Take(byte value)
	{
		switch (value)
		{
			// Real-time bytes may come between any two others.
			case >= 0xF8:
				return;

			// F7 ends a SysEx; system common messages are not for the device.
			case >= 0xF0:
				if (value == 0xF7 && _inSysEx && _sysEx.Count <= SysExMaxLength)
				{
					sysExReceived?.Invoke([.. _sysEx]);
				}

				_inSysEx = value == 0xF0;
				_sysEx.Clear();
				_status = 0;
				_hasFirst = false;
				return;

			case >= 0x80:
				_inSysEx = false;
				_sysEx.Clear();
				_status = value;
				_hasFirst = false;
				return;
		}

		if (_inSysEx)
		{
			if (_sysEx.Count <= SysExMaxLength)
			{
				_sysEx.Add(value);
			}

			return;
		}

		if (_status == 0)
		{
			return;
		}

		// Program change and channel pressure have one data byte.
		if ((_status & 0xF0) is 0xC0 or 0xD0)
		{
			received(new ShortMessage(_status, value, 0));
		}
		else if (!_hasFirst)
		{
			_first = value;
			_hasFirst = true;
		}
		else
		{
			_hasFirst = false;
			received(new ShortMessage(_status, _first, value));
		}
	}
}
