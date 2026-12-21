using System.Runtime.Versioning;
using Melanchall.DryWetMidi.Core;

namespace MIDIRouter.Routing;

[SupportedOSPlatform("linux")]
internal sealed class AlsaPorts : IRawPorts
{
	private readonly AlsaSeq _client;
	private readonly int _port;

	private AlsaPorts(AlsaSeq client, int port)
	{
		_client = client;
		_port = port;
	}

	/// <exception cref="InvalidOperationException">The sequencer refused the client or the port.</exception>
	public static AlsaPorts Create(string name, Action<ShortMessage>? received, Action<byte[]>? sysExReceived = null)
	{
		var client = AlsaSeq.Open(name);
		try
		{
			var caps = AlsaSeq.CapRead | AlsaSeq.CapSubsRead;
			Action<ReadOnlySpan<byte>>? reader = null;
			if (received is not null)
			{
				caps |= AlsaSeq.CapWrite | AlsaSeq.CapSubsWrite | AlsaSeq.CapDuplex;
				reader = new MidiStreamParser(received, sysExReceived).Take;
			}

			return new AlsaPorts(client, client.CreatePort(name, caps, AlsaSeq.TypeMidiGeneric | AlsaSeq.TypeApplication, reader));
		}
		catch
		{
			client.Dispose();
			throw;
		}
	}

	public void Send(ReadOnlySpan<byte> message)
	{
		if (message.Length <= MidiStreamParser.SysExMaxLength + 2)
		{
			_client.Send(_port, message);
		}
	}

	public void Dispose() => _client.Dispose();
}

[SupportedOSPlatform("linux")]
internal sealed class AlsaInput : IDisposable
{
	// Drop long SYsex
	private const int SysExLimit = 64 * 1024;

	private readonly AlsaSeq _seq;
	private readonly AlsaPort _source;
	private readonly Action<MidiEvent> _received;
	private readonly Action _gone;
	private readonly List<byte> _sysEx = [];
	private readonly BytesToMidiEventConverter _converter = new()
	{
		BytesFormat = BytesFormat.Device,
		SilentNoteOnPolicy = SilentNoteOnPolicy.NoteOn,
	};

	private int _port = -1;
	private bool _inSysEx;

	private AlsaInput(AlsaSeq seq, AlsaPort source, Action<MidiEvent> received, Action gone)
	{
		_seq = seq;
		_source = source;
		_received = received;
		_gone = gone;
	}

	public static AlsaInput Open(string name, Action<MidiEvent> received, Action gone)
	{
		var seq = AlsaSeq.Shared ?? throw new InvalidOperationException("The ALSA sequencer is not available.");
		var source = seq.Find(name, readable: true) ?? throw new ArgumentException($"There is no MIDI port \"{name}\".", nameof(name));
		var input = new AlsaInput(seq, source, received, gone);
		input._port = seq.CreatePort("Input " + source.Client + ":" + source.Port, AlsaSeq.CapWrite, AlsaSeq.TypeMidiGeneric | AlsaSeq.TypeApplication, input.Read);
		try
		{
			seq.ConnectFrom(input._port, source);
		}
		catch
		{
			input.Dispose();
			throw;
		}

		AlsaSeq.PortExited += input.OnPortExited;
		return input;
	}

	public void Dispose()
	{
		AlsaSeq.PortExited -= OnPortExited;
		if (_port >= 0)
		{
			_seq.DeletePort(_port);
		}

		_converter.Dispose();
	}

	private void OnPortExited(int client, int port)
	{
		if (client == _source.Client && (port < 0 || port == _source.Port))
		{
			_gone();
		}
	}

	private void Read(ReadOnlySpan<byte> bytes)
	{
		if (bytes[0] == 0xF0 || (_inSysEx && bytes[0] < 0x80))
		{
			ReadSysEx(bytes);
			return;
		}

		if (bytes[0] < 0xF8)
		{
			_inSysEx = false;
		}

		ICollection<MidiEvent> events;
		try
		{
			events = _converter.ConvertMultiple(bytes.ToArray());
		}
		catch (Exception)
		{
			// Not a message DryWetMidi knows; a driver would drop it too.
			return;
		}

		foreach (var midiEvent in events)
		{
			_received(midiEvent);
		}
	}

	private void ReadSysEx(ReadOnlySpan<byte> bytes)
	{
		if (bytes[0] == 0xF0)
		{
			_sysEx.Clear();
			bytes = bytes[1..];
		}

		_inSysEx = true;
		if (_sysEx.Count + bytes.Length <= SysExLimit)
		{
			_sysEx.AddRange(bytes);
		}

		if (bytes.IsEmpty || bytes[^1] != 0xF7)
		{
			return;
		}

		_inSysEx = false;
		if (_sysEx.Count <= SysExLimit && _sysEx[^1] == 0xF7)
		{
			// DryWetMidi's SysEx data leaves out F0 and ends with F7.
			_received(new NormalSysExEvent([.. _sysEx]));
		}

		_sysEx.Clear();
	}
}

[SupportedOSPlatform("linux")]
internal sealed class AlsaOutput : IDisposable
{
	private readonly Lock _lock = new();
	private readonly MidiEventToBytesConverter _converter = new() { BytesFormat = BytesFormat.Device };
	private readonly AlsaPorts? _virtual;
	private readonly AlsaSeq? _seq;
	private readonly AlsaPort _destination;
	private readonly int _port = -1;
	private volatile bool _gone;

	private AlsaOutput(AlsaPorts ports) => _virtual = ports;

	private AlsaOutput(AlsaSeq seq, AlsaPort destination, int port)
	{
		_seq = seq;
		_destination = destination;
		_port = port;
		AlsaSeq.PortExited += OnPortExited;
	}

	public bool Gone => _gone;

	/// <exception cref="InvalidOperationException">The sequencer refused the client or the port.</exception>
	public static AlsaOutput Virtual(string name) => new(AlsaPorts.Create(name, null));

	/// <exception cref="ArgumentException">No such port.</exception>
	/// <exception cref="InvalidOperationException">No sequencer, or it refused the connection.</exception>
	public static AlsaOutput Connect(string name)
	{
		var seq = AlsaSeq.Shared ?? throw new InvalidOperationException("The ALSA sequencer is not available.");
		var destination = seq.Find(name, readable: false) ?? throw new ArgumentException($"There is no MIDI port \"{name}\".", nameof(name));
		var port = seq.CreatePort("Output " + destination.Client + ":" + destination.Port, AlsaSeq.CapRead, AlsaSeq.TypeMidiGeneric | AlsaSeq.TypeApplication, null);
		try
		{
			seq.ConnectTo(port, destination);
		}
		catch
		{
			seq.DeletePort(port);
			throw;
		}

		return new AlsaOutput(seq, destination, port);
	}

	public void Send(MidiEvent midiEvent)
	{
		lock (_lock)
		{
			var bytes = _converter.Convert(midiEvent);
			if (_virtual is not null)
			{
				_virtual.Send(bytes);
			}
			else
			{
				_seq?.Send(_port, bytes);
			}
		}
	}

	public void Dispose()
	{
		lock (_lock)
		{
			AlsaSeq.PortExited -= OnPortExited;
			_virtual?.Dispose();
			if (_port >= 0)
			{
				_seq?.DeletePort(_port);
			}

			_converter.Dispose();
		}
	}

	private void OnPortExited(int client, int port)
	{
		if (client == _destination.Client && (port < 0 || port == _destination.Port))
		{
			_gone = true;
		}
	}
}
