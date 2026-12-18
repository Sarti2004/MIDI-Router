using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MIDIRouter.Routing;

internal readonly record struct AlsaPort(int Client, int Port, string Name);

[SupportedOSPlatform("linux")]
internal sealed unsafe partial class AlsaSeq : IDisposable
{
	private const string Asound = "libasound.so.2";
	private const string LibC = "libc.so.6";

	public const uint CapRead = 1 << 0;
	public const uint CapWrite = 1 << 1;
	public const uint CapDuplex = 1 << 4;
	public const uint CapSubsRead = 1 << 5;
	public const uint CapSubsWrite = 1 << 6;
	private const uint CapNoExport = 1 << 7;

	public const uint TypeMidiGeneric = 1 << 1;
	public const uint TypeApplication = 1 << 20;

	private const int OpenDuplex = 3;
	private const int NonBlock = 1;
	private const short PollIn = 1;
	private const int EAgain = 11;
	private const int ENoSpc = 28;

	// snd_seq_event_t: type, flags, tag, queue, an 8-byte time stamp, source and dest addresses, then 12 bytes of data.
	private const int EventSize = 28;
	private const byte EventSysEx = 130;
	private const byte EventNone = 255;
	private const byte EventClientStart = 60;
	private const byte EventPortExit = 64;
	private const byte EventPortChange = 65;
	private const byte EventClientExit = 61;
	private const byte QueueDirect = 253;
	private const byte AddressUnknown = 253;
	private const byte AddressSubscribers = 254;

	private const int SystemClient = 0;
	private const int SystemAnnounce = 1;

	private const int CoderBuffer = 2 * MidiStreamParser.SysExMaxLength;

	private const string SeqDevice = "/dev/snd/seq";
	private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

	private static readonly Lock SharedLock = new();
	private static AlsaSeq? _shared;
	private static long _nextTry;

	private readonly nint _seq;
	private readonly nint _encoder;
	private readonly nint _decoder;
	private readonly Lock _lock = new();
	private readonly ConcurrentDictionary<int, Action<ReadOnlySpan<byte>>> _readers = new();
	private readonly Thread _thread;
	private int _announcePort = -1;
	private volatile bool _stopping;
	private bool _disposed;

	private AlsaSeq(nint seq, nint encoder, nint decoder, string clientName)
	{
		_seq = seq;
		_encoder = encoder;
		_decoder = decoder;
		Id = snd_seq_client_id(seq);
		_thread = new Thread(ReadLoop) { IsBackground = true, Name = "ALSA MIDI " + clientName };
		_thread.Start();
	}

	public static event Action? PortsChanged;

	public static event Action<int, int>? PortExited;

	public int Id { get; }

	public static AlsaSeq? Shared
	{
		get
		{
			lock (SharedLock)
			{
				if (_shared is null && Environment.TickCount64 >= _nextTry && File.Exists(SeqDevice))
				{
					try
					{
						var shared = Open("MIDI Router Engine");
						try
						{
							shared.WatchPorts();
						}
						catch (InvalidOperationException)
						{
							// Without the announcements the 2 s poll still finds devices; only replugs are seen late.
						}

						_shared = shared;
					}
					catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
					{
						// Tried again later: the sequencer module may be loaded, or the user given access, while the plugin runs.
						_nextTry = Environment.TickCount64 + (long)RetryDelay.TotalMilliseconds;
					}
				}

				return _shared;
			}
		}
	}

	public static bool IsAvailable => Shared is not null;

	/// <exception cref="InvalidOperationException">The sequencer could not be opened.</exception>
	public static AlsaSeq Open(string clientName)
	{
		nint seq, encoder = 0, decoder = 0;
		Check(snd_seq_open(&seq, "default", OpenDuplex, NonBlock), "snd_seq_open");
		try
		{
			Check(snd_seq_set_client_name(seq, clientName), "snd_seq_set_client_name");
			Check(snd_midi_event_new(CoderBuffer, &encoder), "snd_midi_event_new");
			Check(snd_midi_event_new(CoderBuffer, &decoder), "snd_midi_event_new");

			// A full status byte on every message; the readers expect running status but don't need it.
			snd_midi_event_no_status(decoder, 1);
			return new AlsaSeq(seq, encoder, decoder, clientName);
		}
		catch
		{
			if (encoder != 0)
			{
				snd_midi_event_free(encoder);
			}

			if (decoder != 0)
			{
				snd_midi_event_free(decoder);
			}

			_ = snd_seq_close(seq);
			throw;
		}
	}

	public IReadOnlyList<AlsaPort> ListPorts(bool readable)
	{
		var wanted = readable ? CapRead | CapSubsRead : CapWrite | CapSubsWrite;
		var ports = new List<AlsaPort>();
		lock (_lock)
		{
			if (_disposed)
			{
				return [];
			}

			nint clientInfo, portInfo;
			Check(snd_seq_client_info_malloc(&clientInfo), "snd_seq_client_info_malloc");
			try
			{
				Check(snd_seq_port_info_malloc(&portInfo), "snd_seq_port_info_malloc");
				try
				{
					snd_seq_client_info_set_client(clientInfo, -1);
					while (snd_seq_query_next_client(_seq, clientInfo) >= 0)
					{
						var client = snd_seq_client_info_get_client(clientInfo);
						if (client == SystemClient || client == Id)
						{
							continue;
						}

						snd_seq_port_info_set_client(portInfo, client);
						snd_seq_port_info_set_port(portInfo, -1);
						while (snd_seq_query_next_port(_seq, portInfo) >= 0)
						{
							var caps = snd_seq_port_info_get_capability(portInfo);
							if ((caps & wanted) != wanted || (caps & CapNoExport) != 0)
							{
								continue;
							}

							var name = Marshal.PtrToStringUTF8(snd_seq_port_info_get_name(portInfo))?.Trim();
							ports.Add(new AlsaPort(client, snd_seq_port_info_get_port(portInfo), string.IsNullOrEmpty(name) ? $"{client}:{snd_seq_port_info_get_port(portInfo)}" : name));
						}
					}
				}
				finally
				{
					snd_seq_port_info_free(portInfo);
				}
			}
			finally
			{
				snd_seq_client_info_free(clientInfo);
			}
		}

		var seen = new Dictionary<string, int>(StringComparer.Ordinal);
		for (var i = 0; i < ports.Count; i++)
		{
			var count = seen[ports[i].Name] = seen.GetValueOrDefault(ports[i].Name) + 1;
			if (count > 1)
			{
				ports[i] = ports[i] with { Name = $"{ports[i].Name} #{count}" };
			}
		}

		return ports;
	}

	public AlsaPort? Find(string name, bool readable)
	{
		foreach (var port in ListPorts(readable))
		{
			if (string.Equals(port.Name, name, StringComparison.Ordinal))
			{
				return port;
			}
		}

		return null;
	}

	/// <exception cref="InvalidOperationException">The sequencer refused the port.</exception>
	public int CreatePort(string name, uint caps, uint type, Action<ReadOnlySpan<byte>>? reader)
	{
		lock (_lock)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			var port = snd_seq_create_simple_port(_seq, name, caps, type);
			Check(port, "snd_seq_create_simple_port");
			if (reader is not null)
			{
				_readers[port] = reader;
			}

			return port;
		}
	}

	public void DeletePort(int port)
	{
		_readers.TryRemove(port, out _);
		lock (_lock)
		{
			if (!_disposed)
			{
				_ = snd_seq_delete_simple_port(_seq, port);
			}
		}
	}

	public void ConnectFrom(int port, AlsaPort source)
	{
		lock (_lock)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			Check(snd_seq_connect_from(_seq, port, source.Client, source.Port), "snd_seq_connect_from");
		}
	}

	public void ConnectTo(int port, AlsaPort destination)
	{
		lock (_lock)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			Check(snd_seq_connect_to(_seq, port, destination.Client, destination.Port), "snd_seq_connect_to");
		}
	}

	public void Send(int port, ReadOnlySpan<byte> message)
	{
		if (message.IsEmpty)
		{
			return;
		}

		var ev = stackalloc byte[EventSize];
		lock (_lock)
		{
			if (_disposed)
			{
				return;
			}

			snd_midi_event_reset_encode(_encoder);
			fixed (byte* bytes = message)
			{
				var offset = 0;
				while (offset < message.Length)
				{
					new Span<byte>(ev, EventSize).Clear();
					var used = snd_midi_event_encode(_encoder, bytes + offset, message.Length - offset, ev);
					if (used <= 0)
					{
						return;
					}

					offset += (int)used;
					if (ev[0] == EventNone)
					{
						continue;
					}

					// snd_seq_ev_set_direct, snd_seq_ev_set_source and snd_seq_ev_set_subs.
					ev[3] = QueueDirect;
					ev[13] = (byte)port;
					ev[14] = AddressSubscribers;
					ev[15] = AddressUnknown;
					_ = snd_seq_event_output_direct(_seq, ev);
				}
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
		}

		_stopping = true;
		if (Thread.CurrentThread != _thread)
		{
			_thread.Join(TimeSpan.FromSeconds(2));
		}

		_readers.Clear();
		snd_midi_event_free(_encoder);
		snd_midi_event_free(_decoder);
		_ = snd_seq_close(_seq);
	}

	private void WatchPorts()
	{
		var port = CreatePort("announcements", CapWrite, TypeApplication, null);
		_announcePort = port;
		ConnectFrom(port, new AlsaPort(SystemClient, SystemAnnounce, string.Empty));
	}

	private void ReadLoop()
	{
		var count = snd_seq_poll_descriptors_count(_seq, PollIn);
		if (count <= 0)
		{
			return;
		}

		var fds = stackalloc PollFd[count];
		count = snd_seq_poll_descriptors(_seq, fds, (uint)count, PollIn);
		var buffer = stackalloc byte[64];
		while (!_stopping)
		{
			if (poll(fds, (nuint)count, 200) <= 0)
			{
				continue;
			}

			while (!_stopping)
			{
				byte* ev;
				var result = snd_seq_event_input(_seq, &ev);
				if (result == -ENoSpc)
				{
					// The input queue overran and lost events; what is left still reads.
					continue;
				}

				if (result < 0 || ev is null)
				{
					// -EAGAIN: nothing more for now.
					break;
				}

				try
				{
					Dispatch(ev, buffer);
				}
				catch (Exception)
				{
					// A failing reader must not stop the others.
				}
			}
		}
	}

	private void Dispatch(byte* ev, byte* buffer)
	{
		int port = ev[15];
		if (port == _announcePort)
		{
			Announced(ev);
			return;
		}

		if (!_readers.TryGetValue(port, out var reader))
		{
			return;
		}

		if (ev[0] == EventSysEx)
		{
			var length = Unsafe.ReadUnaligned<uint>(ev + 16);
			var data = (byte*)Unsafe.ReadUnaligned<nint>(ev + 20);
			if (data is not null && length > 0)
			{
				reader(new ReadOnlySpan<byte>(data, (int)Math.Min(length, int.MaxValue)));
			}

			return;
		}

		var decoded = snd_midi_event_decode(_decoder, buffer, 64, ev);
		if (decoded > 0)
		{
			reader(new ReadOnlySpan<byte>(buffer, (int)decoded));
		}
	}

	private void Announced(byte* ev)
	{
		var type = ev[0];
		if (type is < EventClientStart or > EventPortChange)
		{
			return;
		}

		// The data is the address that changed; this client's own ports are not devices.
		int client = ev[16];
		if (client == Id)
		{
			return;
		}

		if (type is EventPortExit or EventClientExit)
		{
			PortExited?.Invoke(client, type == EventClientExit ? -1 : ev[17]);
		}

		PortsChanged?.Invoke();
	}

	private static void Check(int result, string call)
	{
		if (result < 0)
		{
			throw new InvalidOperationException($"ALSA {call} failed: {Marshal.PtrToStringUTF8(snd_strerror(result))} ({result}).");
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct PollFd
	{
		public int Fd;
		public short Events;
		public short REvents;
	}

	[LibraryImport(Asound, StringMarshalling = StringMarshalling.Utf8)]
	private static partial int snd_seq_open(nint* handle, string name, int streams, int mode);

	[LibraryImport(Asound)]
	private static partial int snd_seq_close(nint handle);

	[LibraryImport(Asound)]
	private static partial int snd_seq_client_id(nint handle);

	[LibraryImport(Asound, StringMarshalling = StringMarshalling.Utf8)]
	private static partial int snd_seq_set_client_name(nint handle, string name);

	[LibraryImport(Asound, StringMarshalling = StringMarshalling.Utf8)]
	private static partial int snd_seq_create_simple_port(nint handle, string name, uint caps, uint type);

	[LibraryImport(Asound)]
	private static partial int snd_seq_delete_simple_port(nint handle, int port);

	[LibraryImport(Asound)]
	private static partial int snd_seq_connect_from(nint handle, int myPort, int sourceClient, int sourcePort);

	[LibraryImport(Asound)]
	private static partial int snd_seq_connect_to(nint handle, int myPort, int destinationClient, int destinationPort);

	[LibraryImport(Asound)]
	private static partial int snd_seq_event_output_direct(nint handle, byte* ev);

	[LibraryImport(Asound)]
	private static partial int snd_seq_event_input(nint handle, byte** ev);

	[LibraryImport(Asound)]
	private static partial int snd_seq_poll_descriptors_count(nint handle, short events);

	[LibraryImport(Asound)]
	private static partial int snd_seq_poll_descriptors(nint handle, PollFd* fds, uint space, short events);

	[LibraryImport(Asound)]
	private static partial int snd_seq_client_info_malloc(nint* info);

	[LibraryImport(Asound)]
	private static partial void snd_seq_client_info_free(nint info);

	[LibraryImport(Asound)]
	private static partial void snd_seq_client_info_set_client(nint info, int client);

	[LibraryImport(Asound)]
	private static partial int snd_seq_client_info_get_client(nint info);

	[LibraryImport(Asound)]
	private static partial int snd_seq_query_next_client(nint handle, nint info);

	[LibraryImport(Asound)]
	private static partial int snd_seq_port_info_malloc(nint* info);

	[LibraryImport(Asound)]
	private static partial void snd_seq_port_info_free(nint info);

	[LibraryImport(Asound)]
	private static partial void snd_seq_port_info_set_client(nint info, int client);

	[LibraryImport(Asound)]
	private static partial void snd_seq_port_info_set_port(nint info, int port);

	[LibraryImport(Asound)]
	private static partial int snd_seq_port_info_get_port(nint info);

	[LibraryImport(Asound)]
	private static partial nint snd_seq_port_info_get_name(nint info);

	[LibraryImport(Asound)]
	private static partial uint snd_seq_port_info_get_capability(nint info);

	[LibraryImport(Asound)]
	private static partial int snd_seq_query_next_port(nint handle, nint info);

	[LibraryImport(Asound)]
	private static partial int snd_midi_event_new(nuint bufferSize, nint* coder);

	[LibraryImport(Asound)]
	private static partial void snd_midi_event_free(nint coder);

	[LibraryImport(Asound)]
	private static partial void snd_midi_event_reset_encode(nint coder);

	[LibraryImport(Asound)]
	private static partial void snd_midi_event_no_status(nint coder, int on);

	[LibraryImport(Asound)]
	private static partial nint snd_midi_event_encode(nint coder, byte* bytes, nint count, byte* ev);

	[LibraryImport(Asound)]
	private static partial nint snd_midi_event_decode(nint coder, byte* bytes, nint count, byte* ev);

	[LibraryImport(Asound)]
	private static partial nint snd_strerror(int error);

	[LibraryImport(LibC, SetLastError = true)]
	private static partial int poll(PollFd* fds, nuint count, int timeout);
}
