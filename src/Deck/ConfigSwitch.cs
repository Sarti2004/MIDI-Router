using MacroDeck.Ui.Components;
using MacroDeck.Ui.Config;
using MacroDeck.Ui.Dsl;

namespace MIDIRouter.Deck;

internal static class ConfigSwitch
{
	public static UiConfigStack Row(string key, UiText label, UiBinding<bool> binding, UiText? description = null)
	{
		var row = new UiConfigStack
		{
			Key = key + "-row",
			Direction = UiComponentDirections.Horizontal,
			Align = UiStackAlignments.Start,
			Gap = UiStackGaps.Small,
			Children =
			[
				new UiBooleanInput { Key = key, Label = label, HideLabel = true, Binding = binding },
				new UiProse { Key = key + "-label", Text = label },
			],
		};

		return description is not { } text
			? row
			: new UiConfigStack
			{
				Key = key + "-block",
				Gap = UiStackGaps.Small,
				Children = [row, new UiProse { Key = key + "-description", Text = text }],
			};
	}
}
