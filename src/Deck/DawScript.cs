using System.Globalization;
using System.Xml.Linq;

namespace MIDIRouter.Deck;

internal enum TitleKind : byte
{
	Track = 0x01,
	Plugin = 0x02,
}

internal static class DawScript
{
	public const string Vendor = "MIDIRouter";

	// The focused QC (Cubase) or the selected parameters (Live) are sent back on channel 15, CC 112-119.
	public const int FocusedChannel = 16;
	public const int LegacyFocusedChannel = 15;
	public const int FocusedFirstCc = 112;
	public const int FocusedCount = 8;

	public static readonly byte[] TitleHeader = [0x7D, 0x4D, 0x52];
	public const int TitleMaxLength = 64;

	// A name from a SysEx a script sent; body is what came between F0 and F7.
	public static bool TryReadTitle(ReadOnlySpan<byte> body, out TitleKind kind, out string title)
	{
		kind = default;
		title = string.Empty;
		var start = TitleHeader.Length + 1;
		if (body.Length < start
			|| !body.StartsWith(TitleHeader)
			|| (TitleKind)body[TitleHeader.Length] is not (TitleKind.Track or TitleKind.Plugin)
			|| (body.Length - start) % 3 != 0)
		{
			return false;
		}

		kind = (TitleKind)body[TitleHeader.Length];
		var units = body[start..];
		var chars = new char[units.Length / 3];
		for (var i = 0; i < chars.Length; i++)
		{
			chars[i] = (char)(((units[i * 3] & 0x03) << 14) | ((units[(i * 3) + 1] & 0x7F) << 7) | (units[(i * 3) + 2] & 0x7F));
		}

		var length = chars.Length > 0 && char.IsHighSurrogate(chars[^1]) ? chars.Length - 1 : chars.Length;
		title = new string(chars, 0, length);
		return true;
	}

	public static string TitleHeaderHex() => string.Join(", ", TitleHeader.Select(b => $"0x{b:X2}"));

	public static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

	// An XML comment can't hold "--".
	public static XComment XmlComment(string text)
	{
		while (text.Contains("--", StringComparison.Ordinal))
		{
			text = text.Replace("--", "- -", StringComparison.Ordinal);
		}

		return new XComment($" {text} ");
	}
}
