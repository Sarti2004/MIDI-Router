using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Multimedia;

namespace MIDIRouter.Routing;

internal readonly record struct PoolOpenResult(OutputPool.Lease? Lease, OutputState State, string? Error);

internal sealed class OutputPool : IDisposable
{
	private static readonly TimeSpan IdleClose = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(2);

	private readonly Lock _lock = new();
	private readonly Dictionary<string, PooledOutput> _outputs = new(StringComparer.Ordinal);
	private readonly Timer _sweep;
	private bool _disposed;

	public OutputPool() => _sweep = new Timer(_ => Sweep(), null, SweepInterval, SweepInterval);

	public PoolOpenResult Acquire(string name)
	{
		lock (_lock)
		{
			if (_disposed)
			{
				return new(null, OutputState.Failed, null);
			}

			if (_outputs.TryGetValue(name, out var output))
			{
				if (output.Usable)
				{
					return new(output.Use(this), OutputState.Open, null);
				}

				// Closed before reopening: on WinMM the stale handle would keep the port busy.
				_outputs.Remove(name);
				output.Dispose();
			}

			try
			{
				output = PooledOutput.Open(name);
			}
			catch (ArgumentException)
			{
				return new(null, OutputState.Missing, null);
			}
			catch (Exception ex) when (ex is MidiDeviceException or InvalidOperationException or ObjectDisposedException)
			{
				return new(null, OutputState.Failed, ex.Message);
			}

			_outputs[name] = output;
			return new(output.Use(this), OutputState.Open, null);
		}
	}

	public void Dispose()
	{
		List<PooledOutput> outputs;
		lock (_lock)
		{
			if (_disposed)
			{
				return;
			}

			_disposed = true;
			_sweep.Dispose();
			outputs = [.. _outputs.Values];
			_outputs.Clear();
		}

		foreach (var output in outputs)
		{
			output.Dispose();
		}
	}

	private void Release(PooledOutput output)
	{
		lock (_lock)
		{
			output.Release();
		}
	}

	private void Sweep()
	{
		var now = Environment.TickCount64;
		List<PooledOutput> closing;
		lock (_lock)
		{
			closing = [.. _outputs.Values.Where(output => output.Users == 0 && (!output.Usable || (OperatingSystem.IsWindows() && output.IdleSince(now) >= IdleClose)))];
			foreach (var output in closing)
			{
				_outputs.Remove(output.Name);
			}
		}

		foreach (var output in closing)
		{
			output.Dispose();
		}
	}

	// One send's hold on a port: the pool does not close it before the lease is disposed (a tap note's release).
	internal sealed class Lease : IMidiOut, IDisposable
	{
		private readonly OutputPool _pool;
		private readonly PooledOutput _output;
		private int _released;

		internal Lease(OutputPool pool, PooledOutput output)
		{
			_pool = pool;
			_output = output;
		}

		public void SendNoteOn(int channel, int note, int velocity) =>
			_output.Send(new NoteOnEvent((SevenBitNumber)note, (SevenBitNumber)velocity) { Channel = (FourBitNumber)(channel - 1) });

		public void SendNoteOff(int channel, int note) =>
			_output.Send(new NoteOffEvent((SevenBitNumber)note, SevenBitNumber.MinValue) { Channel = (FourBitNumber)(channel - 1) });

		public void SendControlChange(int channel, int controller, int value) =>
			_output.Send(new ControlChangeEvent((SevenBitNumber)controller, (SevenBitNumber)value) { Channel = (FourBitNumber)(channel - 1) });

		public void SendProgramChange(int channel, int program) =>
			_output.Send(new ProgramChangeEvent((SevenBitNumber)program) { Channel = (FourBitNumber)(channel - 1) });

		public void SendSysEx(ReadOnlySpan<byte> body) =>
			_output.Send(new NormalSysExEvent([.. body, 0xF7]));

		public void Dispose()
		{
			if (Interlocked.Exchange(ref _released, 1) == 0)
			{
				_pool.Release(_output);
			}
		}
	}

	internal sealed class PooledOutput : IDisposable
	{
		private readonly Lock _sendLock = new();
		private OutputDevice? _device;
		private AlsaOutput? _alsa;
		private long _lastUse = Environment.TickCount64;
		private volatile bool _faulted;

		private PooledOutput(string name) => Name = name;

		public string Name { get; }

		public int Users { get; private set; }

		public bool Usable => !_faulted && !(OperatingSystem.IsLinux() && _alsa is { Gone: true });

		/// <exception cref="ArgumentException">No such port.</exception>
		public static PooledOutput Open(string name)
		{
			var output = new PooledOutput(name);
			if (OperatingSystem.IsLinux())
			{
				output._alsa = AlsaOutput.Connect(name);
			}
			else
			{
				var device = OutputDevice.GetByName(name);
				try
				{
					device.PrepareForEventsSending();
				}
				catch
				{
					device.Dispose();
					throw;
				}

				output._device = device;
			}

			return output;
		}

		public Lease Use(OutputPool pool)
		{
			Users++;
			_lastUse = Environment.TickCount64;
			return new Lease(pool, this);
		}

		public void Release()
		{
			Users--;
			_lastUse = Environment.TickCount64;
		}

		public TimeSpan IdleSince(long now) => TimeSpan.FromMilliseconds(now - _lastUse);

		public void Send(MidiEvent midiEvent)
		{
			lock (_sendLock)
			{
				if (_faulted)
				{
					return;
				}

				if (OperatingSystem.IsLinux())
				{
					_alsa?.Send(midiEvent);
					return;
				}

				try
				{
					_device?.SendEvent(midiEvent);
				}
				catch (Exception ex) when (ex is MidiDeviceException or ObjectDisposedException or InvalidOperationException)
				{
					// Unplugged: the next send opens it again, or reports it missing.
					_faulted = true;
				}
			}
		}

		public void Dispose()
		{
			OutputDevice? device;
			AlsaOutput? alsa;
			lock (_sendLock)
			{
				_faulted = true;
				device = _device;
				alsa = _alsa;
				_device = null;
				_alsa = null;
			}

			DeviceCloser.Dispose(device);
			if (OperatingSystem.IsLinux())
			{
				DeviceCloser.Dispose(alsa);
			}
		}
	}
}
