namespace MIDIRouter.Deck;

internal enum DawTrackKind : byte
{
	Midi = 0,
	Audio = 1,
	Group = 2,
	Return = 3,
	Master = 4,
}

internal sealed record DawTrack(int Position, int? Parent, DawTrackKind Kind, string Name, int Color, string Instrument);

internal enum TrackMessageKind : byte
{
	ListBegin = 0x10,
	Track = 0x11,
	ListEnd = 0x12,
	Selected = 0x13,

	// Plugin -> script
	SelectTrack = 0x20,
	RequestList = 0x21,
}

internal readonly record struct TrackMessage(TrackMessageKind Kind, int Generation, int Count, DawTrack? Track, int? Selected);

internal static class TrackMessages
{
	public const int InstrumentMaxLength = 32;
	public const int MaxTracks = 0x3FFF;

	private const int None = 0x3FFF;
	private const byte Separator = 0x7F;

	public static bool TryRead(ReadOnlySpan<byte> body, out TrackMessage message)
	{
		message = default;
		var start = DawScript.TitleHeader.Length + 1;
		if (body.Length < start || !body.StartsWith(DawScript.TitleHeader) || body.ContainsAnyInRange((byte)0x80, (byte)0xFF))
		{
			return false;
		}

		var data = body[start..];
		switch ((TrackMessageKind)body[DawScript.TitleHeader.Length])
		{
			case TrackMessageKind.ListBegin when data.Length == 3:
				message = new TrackMessage(TrackMessageKind.ListBegin, data[0], Number(data[1..]), null, null);
				return Number(data[1..]) <= MaxTracks;
			case TrackMessageKind.ListEnd when data.Length == 1:
				message = new TrackMessage(TrackMessageKind.ListEnd, data[0], 0, null, null);
				return true;
			case TrackMessageKind.Selected when data.Length == 2:
				var selected = Number(data);
				message = new TrackMessage(TrackMessageKind.Selected, 0, 0, null, selected == None ? null : selected);
				return true;
			case TrackMessageKind.Track:
				return TryReadTrack(data, out message);
			default:
				return false;
		}
	}

	private static bool TryReadTrack(ReadOnlySpan<byte> data, out TrackMessage message)
	{
		message = default;
		const int Fixed = 10;
		if (data.Length < Fixed + 1 || data[5] > (byte)DawTrackKind.Master || data[6] > 0x07)
		{
			return false;
		}

		var position = Number(data[1..]);
		var parent = Number(data[3..]);
		var separator = Fixed;
		while (separator < data.Length && data[separator] != Separator)
		{
			separator += 3;
		}

		if (separator >= data.Length
			|| !TryDecode(data[Fixed..separator], DawScript.TitleMaxLength, out var name)
			|| !TryDecode(data[(separator + 1)..], InstrumentMaxLength, out var instrument)
			|| position == None
			|| (parent != None && parent >= position))
		{
			return false;
		}

		var color = (data[6] << 21) | (data[7] << 14) | (data[8] << 7) | data[9];
		message = new TrackMessage(
			TrackMessageKind.Track,
			data[0],
			0,
			new DawTrack(position, parent == None ? null : parent, (DawTrackKind)data[5], name, color, instrument),
			null);
		return true;
	}

	public static byte[] SelectTrack(DawTrack track) =>
	[
		.. DawScript.TitleHeader,
		(byte)TrackMessageKind.SelectTrack,
		(byte)(track.Position >> 7),
		(byte)(track.Position & 0x7F),
		.. Encode(track.Name),
	];

	public static byte[] RequestList() => [.. DawScript.TitleHeader, (byte)TrackMessageKind.RequestList];

	private static int Number(ReadOnlySpan<byte> data) => (data[0] << 7) | data[1];

	// Each UTF-16 unit as 3 bytes, as the titles; a unit's first byte is 0-3, so 7F can't be one.
	private static bool TryDecode(ReadOnlySpan<byte> units, int maxLength, out string text)
	{
		text = string.Empty;
		if (units.Length % 3 != 0 || units.Length / 3 > maxLength)
		{
			return false;
		}

		var chars = new char[units.Length / 3];
		for (var i = 0; i < chars.Length; i++)
		{
			if (units[i * 3] > 0x03)
			{
				return false;
			}

			chars[i] = (char)((units[i * 3] << 14) | (units[(i * 3) + 1] << 7) | units[(i * 3) + 2]);
		}

		text = new string(chars);
		return true;
	}

	private static IEnumerable<byte> Encode(string text) =>
		text.Take(DawScript.TitleMaxLength).SelectMany(unit => new[] { (byte)(unit >> 14), (byte)((unit >> 7) & 0x7F), (byte)(unit & 0x7F) });
}

internal sealed class TrackListAssembler
{
	private int _generation = -1;
	private DawTrack?[] _slots = [];

	public IReadOnlyList<DawTrack>? Add(TrackMessage message)
	{
		switch (message.Kind)
		{
			case TrackMessageKind.ListBegin:
				_generation = message.Generation;
				_slots = new DawTrack?[message.Count];
				return null;
			case TrackMessageKind.Track when message.Generation == _generation && message.Track is { } track && track.Position < _slots.Length:
				_slots[track.Position] = track;
				return null;
			case TrackMessageKind.ListEnd when message.Generation == _generation:
				var slots = _slots;
				_generation = -1;
				_slots = [];
				return IsWhole(slots) ? [.. slots!] : null;
			default:
				return null;
		}
	}

	private static bool IsWhole(DawTrack?[] slots) =>
		slots.All(track => track is not null
			&& (track.Parent is not { } parent || slots[parent]?.Kind == DawTrackKind.Group));
}
