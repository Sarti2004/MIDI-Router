using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MacroDeck.Sdk.Profiles;

namespace MIDIRouter.Deck;

internal sealed record TrackTap(DawTrack? Select, string? Open, bool Exit = false, string? Go = null);

internal sealed record TracksProfileLabels(string ProfileName, string Back, string More, string Exit);

internal sealed record TrackShortcut(string Kind, string Label);

internal sealed class TracksProfile
{
	public const string ProfileId = "midi-router-tracks";
	public const string FolderId = "tracks";
	public const string RootPageId = "tracks-root";

	// Smallest grid first: each folder takes the first one its buttons fit on.
	private static readonly (int Columns, int Rows)[] Grids = [(6, 4), (7, 5), (8, 6)];

	private const string ActionButton = "ActionButton";
	private const string GroupMark = "▸ ";

	private const int PanelColor = 0x242424;
	private readonly List<VirtualFolderDescriptor> _pages = [];
	private readonly Dictionary<(string Page, string Widget), TrackTap> _taps = [];
	private readonly Dictionary<string, (int Columns, int Rows)> _grids = [];
	private readonly TracksProfileLabels _labels;

	private TracksProfile(IReadOnlyList<DawTrack> tracks, TracksProfileLabels labels, IReadOnlyList<TrackShortcut> shortcuts)
	{
		_labels = labels;
		Tracks = tracks;
		Shortcuts = shortcuts;
		AddFolder(RootPageId, labels.ProfileName, null, Entries(tracks, null, RootPageId));
		Pages = InTreeOrder();
	}

	public IReadOnlyList<DawTrack> Tracks { get; }

	public IReadOnlyList<TrackShortcut> Shortcuts { get; }

	public string Name => _labels.ProfileName;

	public IReadOnlyList<VirtualFolderDescriptor> Pages { get; }

	public static TracksProfile Build(IReadOnlyList<DawTrack> tracks, TracksProfileLabels labels, IReadOnlyList<TrackShortcut>? shortcuts = null) =>
		new(tracks, labels, shortcuts ?? []);

	public bool HasPage(string pageId) => Pages.Any(page => page.Id == pageId);

	public VirtualProfileDescriptor Describe(string pageId)
	{
		var page = Pages.FirstOrDefault(page => page.Id == pageId) ?? Pages[0];
		var grid = _grids[page.Id];
		return new VirtualProfileDescriptor(
			ProfileId,
			_labels.ProfileName,
			ProfileLayout.Grid(grid.Rows, grid.Columns),
			[new VirtualFolderDescriptor(FolderId, page.Name, page.Widgets, null, 0)]);
	}

	public TrackTap? Tap(string pageId, string widgetId) => _taps.GetValueOrDefault((pageId, widgetId));
	private sealed record Entry(string Key, string Label, int Color, TrackTap Tap);

	private List<Entry> Entries(IReadOnlyList<DawTrack> tracks, DawTrack? group, string folderId)
	{
		var entries = new List<Entry>();
		if (group is not null)
		{
			entries.Add(new Entry("self", group.Name, group.Color, new TrackTap(group, null)));
		}

		var seen = new Dictionary<string, int>(StringComparer.Ordinal);
		foreach (var track in tracks.Where(track => track.Parent == group?.Position))
		{
			var occurrence = seen[track.Name] = seen.GetValueOrDefault(track.Name) + 1;
			var key = Hash($"{folderId}/{track.Name}/{occurrence}");
			if (track.Kind != DawTrackKind.Group)
			{
				var label = track.Instrument.Length > 0 ? $"{track.Name}\n{track.Instrument}" : track.Name;
				entries.Add(new Entry("t-" + key, label, track.Color, new TrackTap(track, null)));
				continue;
			}

			var groupFolder = "tracks-g-" + key;
			AddFolder(groupFolder, track.Name, folderId, Entries(tracks, track, groupFolder));
			entries.Add(new Entry("g-" + key, GroupMark + track.Name, track.Color, new TrackTap(null, groupFolder)));
		}

		return entries;
	}

	private void AddFolder(string id, string name, string? parentId, List<Entry> entries)
	{
		var page = 1;
		var pageId = id;
		var pageParent = parentId;
		var rest = entries.AsEnumerable();
		var fixedButtons = 1 + Shortcuts.Count + (parentId is not null ? 1 : 0);
		var grid = Array.Find(Grids, g => fixedButtons + entries.Count <= g.Columns * g.Rows);
		if (grid == default)
		{
			grid = Grids[^1];
		}

		var cells = grid.Columns * grid.Rows;
		while (true)
		{
			_grids[pageId] = grid;
			var widgets = new List<VirtualWidgetDescriptor>();
			widgets.Add(Button(pageId, "exit", widgets.Count, _labels.Exit, null, new TrackTap(null, null, Exit: true)));
			foreach (var shortcut in Shortcuts)
			{
				widgets.Add(Button(pageId, "go-" + shortcut.Kind, widgets.Count, shortcut.Label, PanelColor, new TrackTap(null, null, Go: shortcut.Kind)));
			}

			if (pageParent is not null)
			{
				widgets.Add(Button(pageId, "back", widgets.Count, _labels.Back, null, new TrackTap(null, pageParent)));
			}

			var left = rest.Count();
			var fits = left <= cells - widgets.Count ? left : cells - widgets.Count - 1;
			foreach (var entry in rest.Take(fits))
			{
				widgets.Add(Button(pageId, entry.Key, widgets.Count, entry.Label, entry.Color, entry.Tap));
				if (entry.Tap.Open is { } group && pageId != id)
				{
					Reparent(group, pageId);
				}
			}

			rest = rest.Skip(fits).ToList();
			var nextId = $"{id}-p{page + 1}";
			if (rest.Any())
			{
				widgets.Add(Button(pageId, "more", widgets.Count, _labels.More, null, new TrackTap(null, nextId)));
			}

			_pages.Add(new VirtualFolderDescriptor(pageId, page == 1 ? name : $"{name} ({page})", widgets, pageParent, 0));
			if (!rest.Any())
			{
				return;
			}

			pageParent = pageId;
			pageId = nextId;
			page++;
		}
	}

	private void Reparent(string folderId, string parentId)
	{
		var at = _pages.FindIndex(folder => folder.Id == folderId);
		_pages[at] = _pages[at] with { ParentId = parentId };
		var back = (folderId, "w-" + Hash($"{folderId}/back"));
		_taps[back] = new TrackTap(null, parentId);
	}

	private List<VirtualFolderDescriptor> InTreeOrder()
	{
		var children = _pages.ToLookup(folder => folder.ParentId);
		var ordered = new List<VirtualFolderDescriptor>(_pages.Count);
		void Add(VirtualFolderDescriptor folder)
		{
			ordered.Add(folder with { Order = ordered.Count });
			foreach (var child in children[folder.Id])
			{
				Add(child);
			}
		}

		Add(_pages.Single(folder => folder.Id == RootPageId));
		return ordered;
	}

	private VirtualWidgetDescriptor Button(string folderId, string key, int cell, string label, int? color, TrackTap tap)
	{
		var widgetId = "w-" + Hash($"{folderId}/{key}");
		_taps[(folderId, widgetId)] = tap;
		var data = new Dictionary<string, object> { ["label"] = label };
		if (color is { } rgb)
		{
			data["backgroundColor"] = Hex(rgb);
			data["labelColor"] = IsLight(rgb) ? "#000000" : "#ffffff";
		}
		var columns = _grids[folderId].Columns;
		return new VirtualWidgetDescriptor(widgetId, ActionButton, cell % columns, cell / columns, 1, 1, JsonSerializer.Serialize(data));
	}

	private static string Hex(int rgb) => $"#{rgb & 0xFFFFFF:x6}";

	private static bool IsLight(int rgb) => (((rgb >> 16) & 0xFF) * 299) + (((rgb >> 8) & 0xFF) * 587) + ((rgb & 0xFF) * 114) > 150_000;

	private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 5);
}
