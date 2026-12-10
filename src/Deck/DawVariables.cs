using System.Collections.Concurrent;
using System.Globalization;
using MacroDeck.Localization;
using MacroDeck.Sdk.Variables;
using MIDIRouter.Integration;
using Serilog;

namespace MIDIRouter.Deck;

// Variables catalog, folders not supported
internal sealed class DawVariables : IDisposable
{
	public const string Prefix = "daw-";

	private const string Cc = "cc";
	private const string Note = "note";
	private const string Program = "program";
	private const string ChannelFolder = "-channel-";

	// Fix: DAW echoes of a CC just sent ignored this long, so  dragged slider doesn't jump back.
	private const long TouchHoldMs = 400;
	private static readonly TimeSpan PushDebounce = TimeSpan.FromMilliseconds(30);

	private readonly DevicePort _port;
	private readonly Func<IReadOnlyCollection<string>, Task> _refresh;
	private readonly ILogger _logger;
	private readonly ConcurrentDictionary<string, int> _values = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, long> _touched = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, bool> _watched = new(StringComparer.Ordinal);
	private readonly Lock _pushLock = new();
	private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
	private volatile IVariableSink? _sink;

	// refresh: how changes reach the host when it attached no push sink.
	public DawVariables(DevicePort port, Func<IReadOnlyCollection<string>, Task> refresh, ILogger logger)
	{
		_port = port;
		_refresh = refresh;
		_logger = logger.ForContext<DawVariables>();
		_port.Received += OnReceived;
		_port.Sent += OnSent;
		_port.StateChanged += OnPowerChanged;
	}

	public event Action? InUseChanged;

	// A CC's value changed on the port, from the DAW or sent to it: channel, controller, value.
	public event Action<int, int, int>? ControlChanged;

	public bool InUse => !_watched.IsEmpty;

	public static bool Owns(string localId) => localId.StartsWith(Prefix, StringComparison.Ordinal);

	public void Attach(IVariableSink sink) => _sink = sink;

	public static VariableCatalogPage Discover(VariableCatalogQuery query)
	{
		var parentId = query.ParentId ?? string.Empty;
		IReadOnlyList<VariableDefinition> children = parentId switch
		{
			"" =>
			[
				Folder(Prefix + Cc, Strings.Daw.Folders.Cc(), null),
				Folder(Prefix + Note, Strings.Daw.Folders.Note(), null),
				Folder(Prefix + Program, Strings.Daw.Folders.Program(), null),
			],
			Prefix + Cc or Prefix + Note => [.. Channels().Select(channel => Folder(
				parentId + ChannelFolder + Invariant(channel), Strings.Daw.Folders.Channel(channel: Invariant(channel)), parentId))],
			Prefix + Program => [.. Channels().Select(channel => Leaf(new MidiBinding(MidiMessageKind.ProgramChange, channel, 0)))],
			_ when TryParseFolder(parentId, out var kind, out var channel) =>
				[.. Enumerable.Range(0, 128).Select(number => Leaf(new MidiBinding(kind, channel, number)))],
			_ => [],
		};

		var offset = int.TryParse(query.ContinuationToken, NumberStyles.None, CultureInfo.InvariantCulture, out var start)
			? Math.Clamp(start, 0, children.Count)
			: 0;
		var size = query.PageSize > 0 ? query.PageSize : children.Count;
		var next = offset + size;
		return new VariableCatalogPage
		{
			Items = [.. children.Skip(offset).Take(size)],
			ContinuationToken = next < children.Count ? Invariant(next) : null,
		};
	}

	public VariableDefinition? Resolve(string localId)
	{
		if (TryParse(localId, out var binding))
		{
			Watch(localId);
			return Leaf(binding);
		}

		return TryParseFolder(localId, out _, out _) || localId is Prefix + Cc or Prefix + Note or Prefix + Program
			? Discover(new VariableCatalogQuery { ParentId = ParentOf(localId) }).Items.FirstOrDefault(item => item.Id == localId)
			: null;
	}

	public VariableReading Read(string localId)
	{
		if (!TryParse(localId, out _))
		{
			return VariableReading.Unavailable;
		}

		Watch(localId);
		return Reading(localId);
	}

	public IReadOnlyList<VariableValue> Subscribe(IEnumerable<string> localIds)
	{
		var values = new List<VariableValue>();
		foreach (var localId in localIds)
		{
			if (TryParse(localId, out _))
			{
				Watch(localId);
				values.Add(VariableValue.Of(localId, Reading(localId)));
			}
		}

		return values;
	}

	public VariableWriteResult Write(string localId, object? value)
	{
		if (!TryParse(localId, out var binding))
		{
			return VariableWriteResult.NotFound();
		}

		if (binding.Kind == MidiMessageKind.Note)
		{
			return VariableWriteResult.NotWritable();
		}

		if (_port.State != DevicePortState.On
			|| !double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
			|| !double.IsFinite(number))
		{
			return VariableWriteResult.Unavailable();
		}

		var midi = (int)Math.Clamp(Math.Round(number), 0, 127);
		if (binding.Kind == MidiMessageKind.ControlChange)
		{
			_port.SendControlChange(binding.Channel, binding.Number, midi);
		}
		else
		{
			_port.SendProgramChange(binding.Channel, midi);
		}

		return VariableWriteResult.Applied();
	}

	public int ControlValue(int channel, int controller, int fallback = 0) =>
		_values.TryGetValue(Id(new MidiBinding(MidiMessageKind.ControlChange, channel, controller)), out var value) ? value : fallback;

	public void Hold(int channel, int controller)
	{
		if (_port.State == DevicePortState.On)
		{
			_touched[Id(new MidiBinding(MidiMessageKind.ControlChange, channel, controller))] = Environment.TickCount64;
		}
	}

	public void Dispose()
	{
		_port.Received -= OnReceived;
		_port.Sent -= OnSent;
		_port.StateChanged -= OnPowerChanged;
	}

	private void OnReceived(DeviceMessage message)
	{
		switch (message.Kind)
		{
			case MidiMessageKind.ControlChange:
				var id = Id(new MidiBinding(message.Kind, message.Channel, message.Number));
				if ((!_touched.TryGetValue(id, out var touched) || Environment.TickCount64 - touched >= TouchHoldMs) && Set(id, message.Value))
				{
					ControlChanged?.Invoke(message.Channel, message.Number, message.Value);
				}

				break;
			case MidiMessageKind.Note:
				Set(Id(new MidiBinding(message.Kind, message.Channel, message.Number)), message.Value);
				break;
			default:
				Set(Id(new MidiBinding(message.Kind, message.Channel, 0)), message.Number);
				break;
		}
	}

	private void OnSent(DeviceMessage message)
	{
		if (message.Kind == MidiMessageKind.ControlChange)
		{
			var id = Id(new MidiBinding(message.Kind, message.Channel, message.Number));
			_touched[id] = Environment.TickCount64;
			if (Set(id, message.Value))
			{
				ControlChanged?.Invoke(message.Channel, message.Number, message.Value);
			}
		}
		else if (message.Kind == MidiMessageKind.ProgramChange)
		{
			Set(Id(new MidiBinding(message.Kind, message.Channel, 0)), message.Number);
		}
	}

	private void OnPowerChanged()
	{
		if (_port.State != DevicePortState.Off)
		{
			return;
		}

		foreach (var (id, value) in _values)
		{
			if (value != 0 && id.StartsWith(Prefix + Note + "-", StringComparison.Ordinal))
			{
				Set(id, 0);
			}
		}
	}

	private bool Set(string id, int value)
	{
		if (_values.TryGetValue(id, out var previous) && previous == value)
		{
			return false;
		}

		_values[id] = value;
		if (_watched.ContainsKey(id))
		{
			SchedulePush(id);
		}

		return true;
	}

	private void Watch(string id)
	{
		if (_watched.TryAdd(id, true) && _watched.Count == 1)
		{
			InUseChanged?.Invoke();
		}
	}

	// Once per batch, too many to track
	private void SchedulePush(string id)
	{
		lock (_pushLock)
		{
			if (!_pending.Add(id) || _pending.Count > 1)
			{
				return;
			}
		}

		_ = Task.Run(async () =>
		{
			await Task.Delay(PushDebounce).ConfigureAwait(false);
			string[] ids;
			lock (_pushLock)
			{
				ids = [.. _pending];
				_pending.Clear();
			}

			try
			{
				if (_sink is { } sink)
				{
					await sink.PublishAsync([.. ids.Select(id => VariableValue.Of(id, Reading(id)))]).ConfigureAwait(false);
				}
				else
				{
					await _refresh(ids).ConfigureAwait(false);
				}
			}
			catch (Exception ex)
			{
				_logger.Debug(ex, "The DAW variables failed to update.");
			}
		});
	}

	private VariableReading Reading(string id) => VariableReading.Of(_values.GetValueOrDefault(id), 0, 127, 1);

	private static VariableDefinition Folder(string id, LocalizedText name, string? parentId) =>
		VariableDefinition.OnDemand(id, VariableType.Text) with
		{
			Name = VariableName(id),
			DisplayName = name,
			ParentId = parentId,
			IsContainer = true,
			IsBindable = false,
		};

	private static VariableDefinition Leaf(MidiBinding binding)
	{
		var id = Id(binding);
		var channel = Invariant(binding.Channel);
		var number = Invariant(binding.Number);
		var (name, description, parentId) = binding.Kind switch
		{
			MidiMessageKind.ControlChange => (
				Strings.Daw.Cc.Name(number: number, channel: channel),
				Strings.Daw.Cc.Description(),
				Prefix + Cc + ChannelFolder + channel),
			MidiMessageKind.Note => (
				Strings.Daw.Note.Name(note: RouterEvents.NoteName(binding.Number), number: number, channel: channel),
				Strings.Daw.Note.Description(),
				Prefix + Note + ChannelFolder + channel),
			_ => (
				Strings.Daw.Program.Name(channel: channel),
				Strings.Daw.Program.Description(),
				Prefix + Program),
		};

		return VariableDefinition.OnDemand(id, VariableType.Numeric) with
		{
			Name = VariableName(id),
			DisplayName = name,
			Description = description,
			ParentId = parentId,
			Write = binding.Kind == MidiMessageKind.Note ? null : new VariableWriteCapability(),
		};
	}

	private static string Id(MidiBinding binding) => binding.Kind switch
	{
		MidiMessageKind.ControlChange => Invariant($"{Prefix}{Cc}-{binding.Channel}-{binding.Number}"),
		MidiMessageKind.Note => Invariant($"{Prefix}{Note}-{binding.Channel}-{binding.Number}"),
		_ => Invariant($"{Prefix}{Program}-{binding.Channel}"),
	};

	// daw-cc-1-7 → midi_router_daw_cc_1_7
	private static string VariableName(string id) => VariableNames.Sanitize("midi_router_" + id.Replace('-', '_'));

	private static bool TryParse(string localId, out MidiBinding binding)
	{
		binding = default;
		if (!Owns(localId))
		{
			return false;
		}

		var parts = localId[Prefix.Length..].Split('-');
		var kind = parts[0] switch
		{
			Cc => MidiMessageKind.ControlChange,
			Note => MidiMessageKind.Note,
			Program => MidiMessageKind.ProgramChange,
			_ => (MidiMessageKind?)null,
		};

		if (kind is not { } found
			|| parts.Length != (found == MidiMessageKind.ProgramChange ? 2 : 3)
			|| !TryNumber(parts[1], 1, 16, out var channel))
		{
			return false;
		}

		var number = 0;
		if (found != MidiMessageKind.ProgramChange && !TryNumber(parts[2], 0, 127, out number))
		{
			return false;
		}

		binding = new MidiBinding(found, channel, number);
		return true;
	}

	// daw-cc-channel-1, daw-note-channel-1
	private static bool TryParseFolder(string localId, out MidiMessageKind kind, out int channel)
	{
		foreach (var (folder, folderKind) in new[] { (Prefix + Cc, MidiMessageKind.ControlChange), (Prefix + Note, MidiMessageKind.Note) })
		{
			var start = folder + ChannelFolder;
			if (localId.StartsWith(start, StringComparison.Ordinal) && TryNumber(localId[start.Length..], 1, 16, out channel))
			{
				kind = folderKind;
				return true;
			}
		}

		kind = default;
		channel = 0;
		return false;
	}

	private static string? ParentOf(string folderId) =>
		folderId.IndexOf(ChannelFolder, StringComparison.Ordinal) is var at and >= 0 ? folderId[..at] : null;

	private static bool TryNumber(string text, int min, int max, out int number) =>
		int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number >= min && number <= max;

	private static IEnumerable<int> Channels() => Enumerable.Range(1, 16);

	private static string Invariant(int value) => value.ToString(CultureInfo.InvariantCulture);

	private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
