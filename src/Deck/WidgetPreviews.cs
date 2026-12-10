using MacroDeck.Ui.Dsl;
using MacroDeck.Ui.Model.Surfaces;
using MacroDeck.Ui.Previews;

namespace MIDIRouter.Deck;

internal static class WidgetPreviews
{
	private static readonly UiSurface Tile = new() { Kind = UiSurfaceKinds.Widget, SessionMode = UiSessionModes.Exclusive, Attributes = new Dictionary<string, System.Text.Json.JsonElement>() };

	[UiPreview("XY pad", Profile = UiPreviewProfiles.Widget)]
	public static UiElement XyPad() =>
		XyPadWidget.Preview(XyPadWidgetSettings.From(default), art: null, Tile);

	[UiPreview("Slider", Profile = UiPreviewProfiles.Widget)]
	public static UiElement Slider() =>
		SliderWidget.Preview(SliderSettings.Default with { Label = "Volume" }, Tile);
}
