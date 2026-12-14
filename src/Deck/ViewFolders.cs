using System.Text.Json;
using MacroDeck.Sdk.Storage;
using Serilog;

namespace MIDIRouter.Deck;

internal sealed class ViewFolders(ILogger logger)
{
	private const string StorageKey = "view-folders.json";

	private readonly ILogger _logger = logger.ForContext<ViewFolders>();
	private readonly Lock _sync = new();
	private Dictionary<string, ViewFolder> _folders = new(StringComparer.Ordinal);
	private IIntegrationStorage? _storage;
	private Task _writes = Task.CompletedTask;

	internal sealed record ViewFolder(string Folder, string? Profile);

	public event Action? Changed;

	public ViewFolder? Get(string view)
	{
		lock (_sync)
		{
			return _folders.GetValueOrDefault(view);
		}
	}

	public async Task LoadAsync(IIntegrationStorage storage)
	{
		_storage = storage;
		Dictionary<string, ViewFolder>? folders = null;
		try
		{
			var result = await storage.ReadAsync(StorageKey).ConfigureAwait(false);
			if (result.Status == IntegrationStorageReadStatus.Found && result.Content is { } content)
			{
				folders = JsonSerializer.Deserialize<Dictionary<string, ViewFolder>>(content);
			}
		}
		catch (Exception ex)
		{
			_logger.Warning(ex, "The folders of the folder views could not be read.");
		}

		lock (_sync)
		{
			_folders = new Dictionary<string, ViewFolder>(
				(folders ?? []).Where(pair => !string.IsNullOrEmpty(pair.Value?.Folder)),
				StringComparer.Ordinal);
		}

		Changed?.Invoke();
	}

	public void Shown(string view, string folder, string? profile)
	{
		bool moved;
		lock (_sync)
		{
			var known = _folders.GetValueOrDefault(view);
			moved = known is null || !Same(known.Folder, folder);
			var place = new ViewFolder(folder, profile ?? (moved ? null : known!.Profile));
			if (place == known)
			{
				return;
			}

			_folders[view] = place;
			Save();
		}

		if (moved)
		{
			_logger.Debug("Folder view {View} is in folder {Folder}.", view, folder);
			Changed?.Invoke();
		}
	}

	public void Seen(string folder, string profile)
	{
		lock (_sync)
		{
			foreach (var (view, place) in _folders.Where(pair => Same(pair.Value.Folder, folder) && pair.Value.Profile != profile).ToList())
			{
				_folders[view] = place with { Profile = profile };
				Save();
			}
		}
	}

	public void Keep(IReadOnlyCollection<string> folders)
	{
		lock (_sync)
		{
			var gone = _folders.Where(pair => !folders.Any(folder => Same(folder, pair.Value.Folder))).Select(pair => pair.Key).ToList();
			if (gone.Count == 0)
			{
				return;
			}

			foreach (var view in gone)
			{
				_folders.Remove(view);
			}

			Save();
		}

		Changed?.Invoke();
	}

	public static bool Same(string? a, string? b) =>
		string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
		|| (Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) && x == y);

	private void Save()
	{
		if (_storage is not { } storage)
		{
			return;
		}

		var json = JsonSerializer.Serialize(_folders);
		_writes = _writes.ContinueWith(_ => WriteAsync(storage, json), TaskScheduler.Default).Unwrap();
	}

	private async Task WriteAsync(IIntegrationStorage storage, string json)
	{
		try
		{
			await storage.WriteAsync(StorageKey, json).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			_logger.Warning(ex, "The folders of the folder views could not be saved.");
		}
	}
}
