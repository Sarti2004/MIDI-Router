using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Multimedia;
using MIDIRouter.Routing;
using Serilog;

namespace MIDIRouter.Deck;

internal enum DevicePortState
{
	Off,

	Starting,
	On,
}

internal enum DevicePowerFailure
{
	None,

	Unsupported,

	NameTaken,
	Failed,
}

internal readonly record struct DevicePowerResult(DevicePowerFailure Failure, string? Error = null)
{
	public static DevicePowerResult Ok { get; } = new(DevicePowerFailure.None);
}

internal readonly record struct DeviceMessage(MidiMessageKind Kind, int Channel, int Number, int Value);

// drop: .
internal sealed class DevicePort(ILogger logger, Func<ShortMessage, bool>? drop = null, string label = "Virtual device") : IMidiOut, IDisposable
{
	private static readonly TimeSpan PortWait = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan PortPoll = TimeSpan.FromMilliseconds(250);

	private static readonly Lazy<bool> CanOpenLazy = new(() =>
		OperatingSystem.IsMacOS()
		|| (OperatingSystem.IsWindows() && WindowsLoopback.IsAvailable())
		|| (OperatingSystem.IsLinux() && AlsaSeq.IsAvailable));

	private readonly ILogger _logger = logger.ForContext<DevicePort>();
	private readonly SemaphoreSlim _switching = new(1, 1);
	private readonly Lock _sync = new();
	private IPortPair? _ports;
	private CancellationTokenSource? _starting;
	private readonly ConcurrentDictionary<(MidiMessageKind, int, int), bool> _heard = new();
	private volatile DevicePortState _state;
	private bool _disposed;

	public event Action? StateChanged;

	public event Action<DeviceMessage>? Received;

	public event Action<ShortMessage>? ShortReceived;

	public event Action<byte[]>? SysExReceived;

	public event Action<bool>? Activity;

	public event Action<DeviceMessage>? Sent;

	public static bool CanOpen => CanOpenLazy.Value;

	public DevicePortState State => _state;

	public string? Name { get; private set; }

	public async Task<DevicePowerResult> SwitchOnAsync(string name, IReadOnlyCollection<string> reserved)
	{
		var starting = new CancellationTokenSource();
		await _switching.WaitAsync().ConfigureAwait(false);
		try
		{
			if (_disposed || (_state == DevicePortState.On && Name == name))
			{
				return DevicePowerResult.Ok;
			}

			if (reserved.Contains(name, StringComparer.OrdinalIgnoreCase))
			{
				return new DevicePowerResult(DevicePowerFailure.NameTaken);
			}

			CloseLocked();
			_starting = starting;
			Name = name;
			SetState(DevicePortState.Starting);

			IPortPair? ports = null;
			var result = DevicePowerResult.Ok;
			try
			{
				if (OperatingSystem.IsMacOS())
				{
					ports = new RawPorts(CoreMidiPorts.Create(name, OnShortReceived, OnSysExReceived));
				}
				else if (OperatingSystem.IsLinux())
				{
					ports = new RawPorts(AlsaPorts.Create(name, OnShortReceived, OnSysExReceived));
				}
				else if (OperatingSystem.IsWindows())
				{
					ports = await WindowsPorts.OpenAsync(name, OnShortReceived, OnSysExReceived, starting.Token).ConfigureAwait(false);
				}

				if (ports is null)
				{
					result = new DevicePowerResult(DevicePowerFailure.Unsupported);
				}
			}
			catch (OperationCanceledException) when (starting.IsCancellationRequested)
			{
			}
			catch (Exception ex) when (ex is InvalidOperationException or MidiDeviceException or ArgumentException
				or DllNotFoundException or EntryPointNotFoundException)
			{
				_logger.Warning("{Label}: the ports could not be created: {Error}", label, ex.Message);
				result = new DevicePowerResult(DevicePowerFailure.Failed, ex.Message);
			}

			_starting = null;
			if (ports is null)
			{
				Name = null;
				SetState(DevicePortState.Off);
				return result;
			}

			lock (_sync)
			{
				_ports = ports;
			}

			_heard.Clear();

			_logger.Information("{Label} on: MIDI ports \"{Name}\".", label, name);
			SetState(DevicePortState.On);
			return result;
		}
		finally
		{
			_switching.Release();
		}
	}

	public async Task SwitchOffAsync()
	{
		_starting?.Cancel();
		await _switching.WaitAsync().ConfigureAwait(false);
		try
		{
			if (_state == DevicePortState.Off)
			{
				return;
			}

			CloseLocked();
			_logger.Information("{Label} off: MIDI ports \"{Name}\" removed.", label, Name);
			Name = null;
			SetState(DevicePortState.Off);
		}
		finally
		{
			_switching.Release();
		}
	}

	public void SendNoteOn(int channel, int note, int velocity) => Send(new DeviceMessage(MidiMessageKind.Note, channel, note, Math.Max(1, velocity)));

	public void SendNoteOff(int channel, int note) => Send(new DeviceMessage(MidiMessageKind.Note, channel, note, 0));

	public void SendControlChange(int channel, int controller, int value) => Send(new DeviceMessage(MidiMessageKind.ControlChange, channel, controller, value));

	public void SendProgramChange(int channel, int program) => Send(new DeviceMessage(MidiMessageKind.ProgramChange, channel, program, 0));

	// Any channel message as is: a note on with velocity 0 stays one, as a control surface sends its releases.
	public void SendShort(ShortMessage message)
	{
		if (message.Status is < 0x80 or >= 0xF0)
		{
			return;
		}

		Write(ports => ports.SendShort(message with { Data1 = (byte)(message.Data1 & 0x7F), Data2 = (byte)(message.Data2 & 0x7F) }));
	}

	// body: what goes between F0 and F7.
	public void SendSysEx(ReadOnlySpan<byte> body)
	{
		var data = body.ToArray();
		Write(ports => ports.SendSysEx(data));
	}

	public void Dispose()
	{
		_starting?.Cancel();
		_switching.Wait();
		try
		{
			_disposed = true;
			CloseLocked();
			_state = DevicePortState.Off;
		}
		finally
		{
			_switching.Release();
		}
	}

	private void Send(DeviceMessage message)
	{
		var sent = message with
		{
			Channel = Math.Clamp(message.Channel, 1, 16),
			Number = Math.Clamp(message.Number, 0, 127),
			Value = Math.Clamp(message.Value, 0, 127),
		};

		if (Write(ports => ports.Send(sent)))
		{
			Sent?.Invoke(sent);
		}
	}

	private bool Write(Action<IPortPair> write)
	{
		lock (_sync)
		{
			if (_ports is not { } ports)
			{
				return false;
			}

			try
			{
				write(ports);
			}
			catch (Exception ex) when (ex is MidiDeviceException or ObjectDisposedException or InvalidOperationException)
			{
				_logger.Debug(ex, "{Label} could not send.", label);
				return false;
			}
		}

		Activity?.Invoke(false);
		return true;
	}

	// The first point a message is read: what the port drops goes no further, not even as activity.
	private void OnShortReceived(ShortMessage message)
	{
		if (drop?.Invoke(message) == true)
		{
			return;
		}

		var device = FromShort(message);
		var raw = ShortReceived;
		if (device is null && raw is null)
		{
			return;
		}

		Activity?.Invoke(true);
		raw?.Invoke(message);
		if (device is { } received)
		{
			Received?.Invoke(received);
		}
	}

	private void OnSysExReceived(byte[] body)
	{
		Activity?.Invoke(true);
		SysExReceived?.Invoke(body);
	}

	private void CloseLocked()
	{
		IPortPair? ports;
		lock (_sync)
		{
			ports = _ports;
			_ports = null;
		}

		ports?.Dispose();
	}

	private void SetState(DevicePortState state)
	{
		if (_state == state)
		{
			return;
		}

		_state = state;
		StateChanged?.Invoke();
	}

	private static DeviceMessage? FromShort(ShortMessage message)
	{
		var channel = (message.Status & 0x0F) + 1;
		return (message.Status & 0xF0) switch
		{
			0x80 => new DeviceMessage(MidiMessageKind.Note, channel, message.Data1, 0),
			0x90 => new DeviceMessage(MidiMessageKind.Note, channel, message.Data1, message.Data2),
			0xB0 => new DeviceMessage(MidiMessageKind.ControlChange, channel, message.Data1, message.Data2),
			0xC0 => new DeviceMessage(MidiMessageKind.ProgramChange, channel, message.Data1, 0),
			_ => null,
		};
	}

	private interface IPortPair : IDisposable
	{
		void Send(DeviceMessage message);

		void SendShort(ShortMessage message);

		void SendSysEx(byte[] body);
	}

	private sealed class RawPorts(IRawPorts ports) : IPortPair
	{
		public void SendShort(ShortMessage message)
		{
			// Program change and channel pressure have one data byte.
			if ((message.Status & 0xF0) is 0xC0 or 0xD0)
			{
				ports.Send([message.Status, message.Data1]);
			}
			else
			{
				ports.Send([message.Status, message.Data1, message.Data2]);
			}
		}

		public void SendSysEx(byte[] body) => ports.Send([0xF0, .. body, 0xF7]);

		public void Send(DeviceMessage message)
		{
			var channel = (byte)(message.Channel - 1);
			var number = (byte)message.Number;
			var value = (byte)message.Value;
			switch (message.Kind)
			{
				case MidiMessageKind.Note when value == 0:
					ports.Send([(byte)(0x80 | channel), number, 0]);
					break;
				case MidiMessageKind.Note:
					ports.Send([(byte)(0x90 | channel), number, value]);
					break;
				case MidiMessageKind.ControlChange:
					ports.Send([(byte)(0xB0 | channel), number, value]);
					break;
				default:
					ports.Send([(byte)(0xC0 | channel), number]);
					break;
			}
		}

		public void Dispose() => ports.Dispose();
	}

	[SupportedOSPlatform("windows")]
	private sealed class WindowsPorts : IPortPair
	{
		private readonly WindowsLoopback _loopback;
		private readonly OutputDevice _output;
		private readonly InputDevice _input;
		private readonly Action<ShortMessage> _received;
		private readonly Action<byte[]> _sysExReceived;

		private WindowsPorts(WindowsLoopback loopback, OutputDevice output, InputDevice input, Action<ShortMessage> received, Action<byte[]> sysExReceived)
		{
			_loopback = loopback;
			_output = output;
			_input = input;
			_received = received;
			_sysExReceived = sysExReceived;
		}

		// Null without Windows MIDI Services.
		public static async Task<WindowsPorts?> OpenAsync(
			string name, Action<ShortMessage> received, Action<byte[]> sysExReceived, CancellationToken cancellationToken)
		{
			if (WindowsLoopback.TryCreate(name, MidiRouter.GetOutputNames(), pairOnly: true) is not { } loopback)
			{
				return null;
			}

			OutputDevice? output = null;
			InputDevice? input = null;
			try
			{
				var waited = Stopwatch.StartNew();
				string? outputName, inputName;
				while ((outputName = loopback.FindPort(MidiRouter.GetOutputNames())) is null
					|| (inputName = WindowsLoopback.FindPort(loopback.PortName, InputDevices.GetPresentNames())) is null)
				{
					if (waited.Elapsed > PortWait)
					{
						throw new InvalidOperationException($"WMS cant create port \"{name}\".");
					}

					await Task.Delay(PortPoll, cancellationToken).ConfigureAwait(false);
				}

				output = OutputDevice.GetByName(outputName);
				output.PrepareForEventsSending();
				input = InputDevice.GetByName(inputName);
				var ports = new WindowsPorts(loopback, output, input, received, sysExReceived);
				input.EventReceived += ports.OnEventReceived;
				input.StartEventsListening();
				return ports;
			}
			catch
			{
				DeviceCloser.Dispose(input);
				DeviceCloser.Dispose(output);
				loopback.Dispose();
				throw;
			}
		}

		public void Send(DeviceMessage message)
		{
			var channel = (FourBitNumber)(message.Channel - 1);
			var number = (SevenBitNumber)message.Number;
			var value = (SevenBitNumber)message.Value;
			_output.SendEvent(message.Kind switch
			{
				MidiMessageKind.Note when message.Value == 0 => new NoteOffEvent(number, SevenBitNumber.MinValue) { Channel = channel },
				MidiMessageKind.Note => new NoteOnEvent(number, value) { Channel = channel },
				MidiMessageKind.ControlChange => new ControlChangeEvent(number, value) { Channel = channel },
				_ => new ProgramChangeEvent(number) { Channel = channel },
			});
		}

		public void SendShort(ShortMessage message)
		{
			var data1 = (SevenBitNumber)message.Data1;
			var data2 = (SevenBitNumber)message.Data2;
			ChannelEvent channelEvent = (message.Status & 0xF0) switch
			{
				0x80 => new NoteOffEvent(data1, data2),
				0x90 => new NoteOnEvent(data1, data2),
				0xA0 => new NoteAftertouchEvent(data1, data2),
				0xB0 => new ControlChangeEvent(data1, data2),
				0xC0 => new ProgramChangeEvent(data1),
				0xD0 => new ChannelAftertouchEvent(data1),
				_ => new PitchBendEvent((ushort)(message.Data1 | (message.Data2 << 7))),
			};
			channelEvent.Channel = (FourBitNumber)(byte)(message.Status & 0x0F);
			_output.SendEvent(channelEvent);
		}

		// DryWetMidi's SysEx data leaves out F0 and ends with F7.
		public void SendSysEx(byte[] body) => _output.SendEvent(new NormalSysExEvent([.. body, 0xF7]));

		public void Dispose()
		{
			_input.EventReceived -= OnEventReceived;
			DeviceCloser.Dispose(_input, _input.StopEventsListening);
			DeviceCloser.Dispose(_output);
			_loopback.Dispose();
		}

		private void OnEventReceived(object? sender, MidiEventReceivedEventArgs e)
		{
			// DryWetMidi leaves out F0 and keeps F7.
			if (e.Event is NormalSysExEvent { Data: { Length: > 0 } data })
			{
				try
				{
					_sysExReceived(data[^1] == 0xF7 ? data[..^1] : data);
				}
				catch (Exception)
				{
					// The driver's thread must not see failures
				}

				return;
			}

			ShortMessage? message = e.Event switch
			{
				NoteOnEvent on => Short(0x90, on.Channel, on.NoteNumber, on.Velocity),
				NoteOffEvent off => Short(0x80, off.Channel, off.NoteNumber, off.Velocity),
				NoteAftertouchEvent touch => Short(0xA0, touch.Channel, touch.NoteNumber, touch.AftertouchValue),
				ControlChangeEvent cc => Short(0xB0, cc.Channel, cc.ControlNumber, cc.ControlValue),
				ProgramChangeEvent pc => Short(0xC0, pc.Channel, pc.ProgramNumber, 0),
				ChannelAftertouchEvent pressure => Short(0xD0, pressure.Channel, pressure.AftertouchValue, 0),
				PitchBendEvent bend => Short(0xE0, bend.Channel, bend.PitchValue & 0x7F, bend.PitchValue >> 7),
				_ => null,
			};

			if (message is { } received)
			{
				try
				{
					_received(received);
				}
				catch (Exception)
				{
					// The driver's thread must not see failures
				}
			}
		}

		private static ShortMessage Short(int status, byte channel, int data1, int data2) =>
			new((byte)(status | channel), (byte)data1, (byte)data2);
	}
}
