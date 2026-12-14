using System.Net;
using System.Net.Sockets;
using Serilog;

namespace MIDIRouter.Deck;

internal sealed class TrackChannel : IDisposable
{
	public const int ScriptPort = 47731;
	public const int PluginPort = 47732;

	// Windows reports a message to a closed port by failing the next receive; SIO_UDP_CONNRESET off stops that.
	private const int SioUdpConnReset = unchecked((int)0x9800000C);

	private static readonly IPEndPoint Script = new(IPAddress.Loopback, ScriptPort);

	private readonly ILogger _logger;
	private readonly CancellationTokenSource _stop = new();
	private readonly UdpClient? _udp;

	public TrackChannel(ILogger logger)
	{
		_logger = logger.ForContext<TrackChannel>();
		try
		{
			_udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, PluginPort));
			if (OperatingSystem.IsWindows())
			{
				_udp.Client.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
			}

			_ = ReceiveAsync(_udp, _stop.Token);
		}
		catch (SocketException ex)
		{
			_logger.Debug("UDP port {Port} is unavailable: no track list from Live. {Error}", PluginPort, ex.Message);
			_udp?.Dispose();
			_udp = null;
		}
	}

	public event Action<byte[]>? Received;

	// Nothing listening (Live not running, or without the script) loses the message.
	public void Send(byte[] message)
	{
		try
		{
			_udp?.Send(message, message.Length, Script);
		}
		catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
		{
		}
	}

	public void Dispose()
	{
		_stop.Cancel();
		_udp?.Dispose();
		_stop.Dispose();
	}

	private async Task ReceiveAsync(UdpClient udp, CancellationToken cancellationToken)
	{
		while (!cancellationToken.IsCancellationRequested)
		{
			UdpReceiveResult result;
			try
			{
				result = await udp.ReceiveAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
			{
				return;
			}
			catch (SocketException ex)
			{
				_logger.Debug("UDP receive failed: {Error}", ex.Message);
				await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
				continue;
			}

			Received?.Invoke(result.Buffer);
		}
	}
}
