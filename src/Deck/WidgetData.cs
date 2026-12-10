using System.Text.Json;

namespace MIDIRouter.Deck;

internal static class WidgetData
{
	public static string? Text(JsonElement data, string key) =>
		data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

	public static string? Color(JsonElement data, string key) => Text(data, key) is { Length: > 0 } color ? color : null;

	public static int Number(JsonElement data, string key, int min, int max, int fallback) =>
		data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
			? (int)Math.Clamp(Math.Round(number), min, max)
			: fallback;

	public static bool Flag(JsonElement data, string key) =>
		data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
}
