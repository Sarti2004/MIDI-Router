using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using MacroDeck.Sdk.Decks;
using MacroDeck.Sdk.Profiles;
using MacroDeck.Sdk.Storage;
using Serilog;

namespace MIDIRouter.Deck;

internal sealed class TrackDeck : IDisposable
{
	private const string ShortPress = "onShortPress";

	private const string ScopedProfileId = "com.sarti2004.midi-router::" + TracksProfile.ProfileId;

	// How long a deck may take to report a new profile.
	private static readonly TimeSpan ProfileLoadWait = TimeSpan.FromSeconds(0.5);
	private static readonly TimeSpan FolderSettleWait = TimeSpan.FromSeconds(1.1);
	private const int FolderRetries = 3;

	private readonly DeviceStore _store;
	private readonly DevicePort _port;
	private readonly Func<VirtualDevice, TracksProfileLabels> _labels;
	private readonly Action _offerPowerOn;
	private readonly ILogger _logger;
	private readonly TrackChannel _channel;
	private readonly TrackListAssembler _assembler = new();
	private readonly Lock _sync = new();
	private volatile TracksProfile? _profile;
	private volatile string _page = TracksProfile.RootPageId;
	private IDeckNavigator? _deck;

	private readonly ConcurrentDictionary<string, (string Profile, string Folder)> _origins = new();
	private readonly ViewFolders _views;
	private readonly IReadOnlyList<string> _viewIds;
	private readonly Func<string, TrackShortcut> _shortcut;

	public TrackDeck(
		DeviceStore store,
		DevicePort port,
		Func<VirtualDevice, TracksProfileLabels> labels,
		Func<string, TrackShortcut> shortcut,
		IReadOnlyList<string> viewIds,
		Action offerPowerOn,
		ILogger logger)
	{
		_store = store;
		_port = port;
		_labels = labels;
		_shortcut = shortcut;
		_viewIds = viewIds;
		_offerPowerOn = offerPowerOn;
		_logger = logger.ForContext<TrackDeck>();
		_views = new ViewFolders(logger);
		_channel = new TrackChannel(logger);
		_channel.Received += OnReceived;
		_port.StateChanged += OnPowerChanged;
		_store.Changed += OnDeviceChanged;
		_views.Changed += OnDeviceChanged;
	}

	public event Action<bool>? Changed;

	public IReadOnlyList<VirtualProfileDescriptor> Profiles => _profile is { } profile ? [profile.Describe(_page)] : [];

	public bool Available => _profile is not null;

	public async Task AttachAsync(IDeckNavigator deck, IIntegrationStorage storage)
	{
		Detach();
		await _views.LoadAsync(storage).ConfigureAwait(false);
		_deck = deck;
		try
		{
			if (deck.GetFolders() is { Count: > 0 } folders)
			{
				_views.Keep([.. folders.Select(folder => folder.Id)]);
			}

			foreach (var client in deck.GetClients())
			{
				Remember(client.ClientId, client.ProfileId, client.FolderId);
			}

			deck.ClientChanged += OnClientChanged;
		}
		catch (Exception ex)
		{
			_logger.Warning(ex, "The decks can't be followed: Exit won't leave the tracks profile.");
		}
	}

	public void ViewShown(string viewId, string? folderId)
	{
		if (string.IsNullOrEmpty(folderId) || !_viewIds.Contains(viewId))
		{
			return;
		}

		string? profileId = null;
		try
		{
			profileId = _deck?.GetClients()
				.FirstOrDefault(c => ViewFolders.Same(c.FolderId, folderId) && !IsTracksProfile(c.ProfileId))?.ProfileId;
		}
		catch (Exception ex)
		{
			_logger.Debug(ex, "The decks could not be listed.");
		}

		_views.Shown(viewId, folderId, string.IsNullOrEmpty(profileId) ? null : profileId);
	}

	public void Detach()
	{
		if (Interlocked.Exchange(ref _deck, null) is { } deck)
		{
			deck.ClientChanged -= OnClientChanged;
		}
	}

	public Task PressAsync(string widgetId, WidgetInteraction interaction)
	{
		if (interaction.TriggerType != ShortPress)
		{
			return Task.CompletedTask;
		}

		if (_profile is not { } profile || profile.Tap(_page, widgetId) is not { } tap)
		{
			return Task.CompletedTask;
		}

		if (tap.Select is { } track)
		{
			Select(track);
		}
		else if (tap.Open is { } page)
		{
			_page = page;
			Changed?.Invoke(true);
		}
		else if (tap.Exit)
		{
			return LeaveAsync("Exit", Origin);
		}
		else if (tap.Go is { } viewId && _views.Get(viewId) is { } view)
		{
			return LeaveAsync(viewId, _ => (view.Profile, view.Folder));
		}

		return Task.CompletedTask;
	}

	public void Dispose()
	{
		Detach();
		_views.Changed -= OnDeviceChanged;
		_channel.Received -= OnReceived;
		_channel.Dispose();
		_port.StateChanged -= OnPowerChanged;
		_store.Changed -= OnDeviceChanged;
	}

	private void Select(DawTrack track)
	{
		if (_port.State != DevicePortState.On)
		{
			_logger.Warning("Track {Track} not selected: the Virtual Device is off.", track.Name);
			_offerPowerOn();
			return;
		}

		_channel.Send(TrackMessages.SelectTrack(track));
	}

	public async Task OpenAsync(string? folderId)
	{
		if (_deck is not { } deck || _profile is null)
		{
			_logger.Information("Tracks pressed with no track list or no decks to move.");
			return;
		}

		try
		{
			var here = deck.GetClients().Where(c => !string.IsNullOrEmpty(folderId) && ViewFolders.Same(c.FolderId, folderId)).ToList();
			if (here.Count == 0)
			{
				_logger.Information("No deck found on folder {Folder} to open the tracks profile.", folderId);
				return;
			}

			var profileId = deck.GetProfiles().FirstOrDefault(p => IsTracksProfile(p.Id))?.Id ?? ScopedProfileId;
			foreach (var client in here)
			{
				Remember(client.ClientId, client.ProfileId, client.FolderId);
				await deck.ChangeProfileAsync(profileId, client.ClientId, CancellationToken.None).ConfigureAwait(false);
			}
		}
		catch (Exception ex)
		{
			_logger.Information(ex, "Opening the tracks profile failed.");
		}
	}

	private async Task LeaveAsync(string button, Func<DeckClient, (string? Profile, string Folder)?> destination)
	{
		if (_deck is not { } deck)
		{
			_logger.Information("{Button} pressed before the decks could be followed.", button);
			return;
		}

		try
		{
			var clients = deck.GetClients();

			var onTracks = clients.Where(c => IsTracksProfile(c.ProfileId)).ToList();
			var moves = new List<Task>();
			foreach (var client in onTracks.Count > 0 ? onTracks : clients)
			{
				if (destination(client) is not { } place)
				{
					_logger.Warning("Deck {Deck} has no place to go back to.", client.ClientId);
					continue;
				}

				moves.Add(MoveAsync(deck, client.ClientId, place.Profile, place.Folder));
			}

			await Task.WhenAll(moves).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			_logger.Warning(ex, "{Button} from the tracks profile failed.", button);
		}
	}

	private static async Task MoveAsync(IDeckNavigator deck, string clientId, string? profileId, string folderId)
	{
		using var reports = new ClientReports(deck, clientId);
		if (!string.IsNullOrEmpty(profileId))
		{
			await deck.ChangeProfileAsync(profileId, clientId, CancellationToken.None).ConfigureAwait(false);
			await reports.NextAsync(ProfileLoadWait).ConfigureAwait(false);
		}

		if (string.IsNullOrEmpty(folderId))
		{
			return;
		}

		await deck.ChangeFolderAsync(folderId, clientId, CancellationToken.None).ConfigureAwait(false);
		var settle = Stopwatch.StartNew();
		for (var retries = 0; retries < FolderRetries && settle.Elapsed < FolderSettleWait;)
		{
			if (await reports.NextAsync(FolderSettleWait - settle.Elapsed).ConfigureAwait(false) is not { } report)
			{
				return;
			}

			if (!ViewFolders.Same(report.FolderId, folderId) && !IsTracksProfile(report.ProfileId)
				&& (string.IsNullOrEmpty(profileId) || report.ProfileId == profileId))
			{
				retries++;
				await deck.ChangeFolderAsync(folderId, clientId, CancellationToken.None).ConfigureAwait(false);
			}
		}
	}

	private sealed class ClientReports : IDisposable
	{
		private readonly IDeckNavigator _deck;
		private readonly string _clientId;
		private readonly Channel<DeckClient> _reports = Channel.CreateUnbounded<DeckClient>();

		public ClientReports(IDeckNavigator deck, string clientId)
		{
			_deck = deck;
			_clientId = clientId;
			_deck.ClientChanged += OnClientChanged;
		}

		public async Task<DeckClient?> NextAsync(TimeSpan wait)
		{
			if (wait <= TimeSpan.Zero)
			{
				return null;
			}

			using var timeout = new CancellationTokenSource(wait);
			try
			{
				return await _reports.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return null;
			}
		}

		public void Dispose() => _deck.ClientChanged -= OnClientChanged;

		private void OnClientChanged(object? sender, DeckClientChangedEventArgs e)
		{
			if (e.Client.ClientId == _clientId)
			{
				_reports.Writer.TryWrite(e.Client);
			}
		}
	}

	private (string? Profile, string Folder)? Origin(DeckClient client)
	{
		if (!IsTracksProfile(client.ProfileId) && !string.IsNullOrEmpty(client.ProfileId))
		{
			return (client.ProfileId, client.FolderId ?? "");
		}

		return _origins.TryGetValue(client.ClientId, out var origin) ? origin : null;
	}

	private void OnClientChanged(object? sender, DeckClientChangedEventArgs e)
	{
		if (!Remember(e.Client.ClientId, e.Client.ProfileId, e.Client.FolderId))
		{
			Remember(e.Client.ClientId, e.PreviousProfileId, e.PreviousFolderId);
		}
	}

	private bool Remember(string? clientId, string? profileId, string? folderId)
	{
		if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(profileId) || IsTracksProfile(profileId))
		{
			return false;
		}

		_origins[clientId] = (profileId, folderId ?? "");
		if (!string.IsNullOrEmpty(folderId))
		{
			_views.Seen(folderId, profileId);
		}

		return true;
	}

	private static bool IsTracksProfile(string? profileId) =>
		profileId is not null
		&& (profileId == TracksProfile.ProfileId || profileId.EndsWith("::" + TracksProfile.ProfileId, StringComparison.Ordinal));

	private void OnReceived(byte[] message)
	{
		if (!TrackMessages.TryRead(message, out var read))
		{
			return;
		}

		IReadOnlyList<DawTrack>? tracks;
		lock (_sync)
		{
			tracks = _assembler.Add(read);
		}

		if (tracks is not null)
		{
			Apply(tracks);
		}
	}

	private void Apply(IReadOnlyList<DawTrack> tracks)
	{
		lock (_sync)
		{
			var labels = _labels(_store.Device);
			List<TrackShortcut> shortcuts = [.. _viewIds.Where(id => _views.Get(id) is not null).Select(_shortcut)];
			if (_profile is { } current
				&& current.Tracks.SequenceEqual(tracks)
				&& current.Name == labels.ProfileName
				&& current.Shortcuts.SequenceEqual(shortcuts))
			{
				return;
			}

			_profile = TracksProfile.Build(tracks, labels, shortcuts);

			if (!_profile.HasPage(_page))
			{
				_page = TracksProfile.RootPageId;
			}
		}

		_logger.Debug("Track list: {Count} track(s).", tracks.Count);
		Changed?.Invoke(false);
	}

	private void OnPowerChanged()
	{
		if (_port.State == DevicePortState.On)
		{
			_channel.Send(TrackMessages.RequestList());
		}
	}

	private void OnDeviceChanged()
	{
		if (_profile is { } profile)
		{
			Apply(profile.Tracks);
		}
	}
}
