using System.Globalization;
using System.Text.Json;
using MacroDeck.Sdk.Widgets;
using MacroDeck.Ui.Components;
using MacroDeck.Ui.Config;
using MacroDeck.Ui.Config.Options;
using MacroDeck.Ui.Dsl;
using MacroDeck.Ui.Model.Surfaces;
using MacroDeck.Ui.Runtime;
using MacroDeck.Ui.Widgets;

namespace MIDIRouter.Deck;

// Mostly copy of Virtual Device
internal sealed record SliderSettings(string Label, string? Color, int Channel, int Controller, bool Vertical, bool Centered)
{
	public const int DefaultChannel = 16;
	public const int DefaultController = 20;

	public static SliderSettings Default { get; } = new(string.Empty, null, DefaultChannel, DefaultController, true, false);

	public static SliderSettings From(JsonElement data) => data.ValueKind != JsonValueKind.Object
		? Default
		: new SliderSettings(
			WidgetData.Text(data, SliderWidget.LabelKey) ?? string.Empty,
			WidgetData.Color(data, SliderWidget.ColorKey),
			WidgetData.Number(data, SliderWidget.ChannelKey, 1, 16, DefaultChannel),
			WidgetData.Number(data, SliderWidget.ControllerKey, 0, 127, DefaultController),
			WidgetData.Text(data, SliderWidget.OrientationKey) != SliderWidget.Horizontal,
			WidgetData.Flag(data, SliderWidget.CenteredKey));

	public int Rest => Centered ? DeviceActions.Center : 0;
}

internal sealed class SliderWidgetModel(SliderSettings settings, DawVariables daw, DevicePort port, ViewPacer pacer, FaderStream? stream, Action offerPower)
{
	public SliderSettings Settings { get; } = settings;

	public ViewPacer Pacer { get; } = pacer;

	public FaderDrags<string> Drags { get; } = new(stream);

	public UiState<double> Level { get; } = new(daw.ControlValue(settings.Channel, settings.Controller, settings.Rest) / 127.0);

	public UiState<int> Shown { get; } = new(daw.ControlValue(settings.Channel, settings.Controller, settings.Rest));

	public UiState<bool> Powered { get; } = new(port.State == DevicePortState.On);

	public void Send(int value)
	{
		if (port.State != DevicePortState.On)
		{
			offerPower();
			return;
		}

		port.SendControlChange(Settings.Channel, Settings.Controller, DeviceActions.Snap(value, Settings.Centered));
	}

	public void Hold() => daw.Hold(Settings.Channel, Settings.Controller);

	public void Follow(int value)
	{
		Pacer.Set(Shown, value);
		Pacer.Post(Level, () =>
		{
			if (!Drags.IsDragging(SliderWidget.FaderKey))
			{
				Level.Set(value / 127.0);
			}
		});
	}

	public void Settle(double final)
	{
		var value = port.State == DevicePortState.On
			? DeviceActions.Snap((int)Math.Round(final * 127), Settings.Centered)
			: daw.ControlValue(Settings.Channel, Settings.Controller, Settings.Rest);
		Pacer.Set(Level, value / 127.0);
		Pacer.Set(Shown, value);
	}
}

internal static class SliderWidget
{
	public const string TypeId = "midi-slider";

	public const string FaderKey = "fd";

	public const string LabelKey = "label";
	public const string ColorKey = "color";
	public const string ChannelKey = "channel";
	public const string ControllerKey = "controller";
	public const string OrientationKey = "orientation";
	public const string CenteredKey = "centered";

	public const string Vertical = "vertical";
	public const string Horizontal = "horizontal";

	private const string DefaultAccent = "#5B8DEF";
	private const string DarkLevel = "#3A3C42";
	private const string Legend = "#E6E4DE";
	private const string MutedLegend = "#A4A7AE";
	private const string Transparent = "#00000000";

	private const double TextSize = 0.13;
	private const double Thickness = 0.07;
	private const double SampleLevel = 0.6;

	private static readonly string Schema = $$"""
		{
		  "type": "object",
		  "properties": {
		    "{{LabelKey}}": { "type": ["string", "null"] },
		    "{{ColorKey}}": { "type": ["string", "null"] },
		    "{{ChannelKey}}": { "type": "number", "minimum": 1, "maximum": 16 },
		    "{{ControllerKey}}": { "type": "number", "minimum": 0, "maximum": 127 },
		    "{{OrientationKey}}": { "type": "string", "enum": ["{{Vertical}}", "{{Horizontal}}"] },
		    "{{CenteredKey}}": { "type": "boolean" }
		  }
		}
		""";

	private static readonly string DefaultData = JsonSerializer.Serialize(new Dictionary<string, object>
	{
		[LabelKey] = string.Empty,
		[ChannelKey] = SliderSettings.DefaultChannel,
		[ControllerKey] = SliderSettings.DefaultController,
		[OrientationKey] = Vertical,
		[CenteredKey] = false,
	});

	public static WidgetTypeDescriptor Descriptor { get; } = new(
		TypeId,
		Strings.Widgets.Slider.Name(),
		Strings.Widgets.Slider.Description(),
		DefaultData: DefaultData,
		DataSchema: Schema,
		HasConfiguration: true);

	public static UiElement Face(SliderWidgetModel model, UiSurface surface)
	{
		var settings = model.Settings;
		var fader = Fader(settings, model.Level, model.Powered, model);
		return Layout(settings, fader, model.Shown, model.Powered, surface);
	}

	public static UiElement Preview(SliderSettings settings, UiSurface surface)
	{
		var level = new UiState<double>(settings.Centered ? 0.5 : SampleLevel);
		var shown = new UiState<int>((int)Math.Round(level.Peek() * 127));
		var powered = new UiState<bool>(true);
		return Layout(settings, Fader(settings, level, powered, model: null), shown, powered, surface);
	}

	public static UiElement Config(JsonElement data)
	{
		var settings = SliderSettings.From(data);
		var label = new UiState<string>(settings.Label);
		var color = new UiState<string>(settings.Color ?? string.Empty);
		var channel = new UiState<double>(settings.Channel);
		var controller = new UiState<double>(settings.Controller);
		var orientation = new UiState<string>(settings.Vertical ? Vertical : Horizontal);
		var centered = new UiState<bool>(settings.Centered);

		return new UiWidgetConfiguration
		{
			Key = "root",
			Properties = new UiWidgetProperties
			{
				Key = "properties",
				Children =
				[
					new UiConfigStack
					{
						Key = "name-row",
						Direction = UiComponentDirections.Horizontal,
						Children =
						[
							new UiStringInput { Key = LabelKey, Label = Strings.Editor.Label(), RowWeight = 2, Binding = Bind.To(label) },
							new UiColorInput { Key = ColorKey, Label = Strings.Editor.Color(), RowWeight = 1, Binding = Bind.To(color) },
						],
					},
					new UiConfigStack
					{
						Key = "midi-row",
						Direction = UiComponentDirections.Horizontal,
						Children =
						[
							new UiNumberInput { Key = ChannelKey, Label = Strings.Events.Channel.Label(), RowWeight = 1, Min = 1, Max = 16, Step = 1, Binding = Bind.To(channel) },
							new UiNumberInput { Key = ControllerKey, Label = Strings.Events.Controller.Label(), RowWeight = 1, Min = 0, Max = 127, Step = 1, Binding = Bind.To(controller) },
						],
					},
					new UiChoiceInput
					{
						Key = OrientationKey,
						Label = Strings.Widgets.Slider.Orientation(),
						Segmented = true,
						Options = UiValue.Of<IReadOnlyList<UiOption>>(
						[
							UiOption.Of(Vertical, Strings.Editor.Kinds.VerticalSlider()),
							UiOption.Of(Horizontal, Strings.Editor.Kinds.HorizontalSlider()),
						]),
						Binding = Bind.To(orientation),
					},
					ConfigSwitch.Row(CenteredKey, Strings.Editor.Centered.Label(), Bind.To(centered), Strings.Editor.Centered.Description()),
				],
			},
		};
	}

	public static bool IsFor(UiSurface surface, string? qualifiedId) =>
		UiWidgetSurface.IsFor(surface, TypeId) || (qualifiedId is { Length: > 0 } && UiWidgetSurface.IsFor(surface, qualifiedId));

	public static bool IsConfigurationFor(UiSurface surface, string? qualifiedId) =>
		UiWidgetSurface.IsConfigurationFor(surface, TypeId) || (qualifiedId is { Length: > 0 } && UiWidgetSurface.IsConfigurationFor(surface, qualifiedId));

	private static UiModifier Layout(SliderSettings settings, UiElement fader, UiState<int> shown, UiState<bool> powered, UiSurface surface)
	{
		var readout = new UiTextRun
		{
			Key = "val",
			Text = UiText.From(() => MixerView.Readout(settings.Centered, shown.Value)),
			Size = UiSize.FromBasis(TextSize),
			Weight = UiComponentTextWeights.Medium,

			// A dark display while the device is off.
			Color = UiValue.From(() => powered.Value ? MutedLegend : Transparent),
			Align = UiComponentAlignments.Center,
			MaxLines = 1,
		};

		UiElement[] label = settings.Label.Length == 0 ? [] :
		[
			new UiTextRun
			{
				Key = "label",
				Text = UiText.Of(settings.Label),
				Size = UiSize.FromBasis(TextSize),
				Weight = UiComponentTextWeights.SemiBold,
				Color = Legend,
				Align = UiComponentAlignments.Center,
				MaxLines = 1,
			},
		];

		IReadOnlyList<UiElement> children = settings.Vertical
			? [readout, fader, .. label]
			:
			[
				.. label,
				new UiStack
				{
					Key = "row",
					Fill = true,
					Direction = UiComponentDirections.Horizontal,
					Align = UiComponentAlignments.Center,
					Children = [fader],
				},
			];

		return new UiModifier
		{
			Key = "slider",
			AccessibilityLabel = UiText.Of(settings.Label.Length > 0 ? settings.Label : Invariant($"CC {settings.Controller}")),
			Child = new UiStack
			{
				Key = "face",
				Fill = true,
				Direction = UiComponentDirections.Vertical,
				Align = UiComponentAlignments.Center,
				Gap = UiSize.FromBasis(0.03),
				Padding = UiWidgetSafeArea.For(surface),
				Children = children,
			},
		};
	}

	private static UiSlider Fader(SliderSettings settings, UiState<double> level, UiState<bool> powered, SliderWidgetModel? model) => new()
	{
		Key = FaderKey,
		Fill = true,
		Level = UiValue.From(() => level.Value),
		Step = 1.0 / 127,
		Direction = settings.Vertical ? UiComponentDirections.Vertical : UiComponentDirections.Horizontal,
		Interaction = UiComponentSliderInteractions.Relative,
		LevelColor = settings.Centered ? Transparent : UiValue.From(() => powered.Value ? settings.Color ?? DefaultAccent : DarkLevel),
		Thickness = UiSize.FromBasis(Thickness),
		Events = model is null ? [] : Events(model),
	};

	private static IReadOnlyList<UiEventHandler> Events(SliderWidgetModel model)
	{
		var drags = model.Drags;
		var hooks = new FaderHooks<string>(
			FaderKey,
			model.Settings.Vertical,
			127,
			value => DeviceActions.Snap(value, model.Settings.Centered),
			model.Level.Peek,
			model.Send,
			level => model.Send((int)Math.Round(level * 127)),
			_ => model.Hold(),
			model.Settle);
		return
		[
			UiEventHandler.On(UiComponentEvents.PointerDown, data => drags.PointerDown(hooks, data)),
			UiEventHandler.On(UiComponentEvents.PointerMove, data => drags.PointerMove(hooks, data)),
			UiEventHandler.On(UiComponentEvents.PointerUp, data => drags.PointerUp(hooks, data)),
			UiEventHandler.On(UiComponentEvents.Adjust, data => drags.Adjust(hooks, data)),
			UiEventHandler.On(UiComponentEvents.Change, data => drags.Change(hooks, data)),
			UiEventHandler.On(UiComponentEvents.DragEnd, () => drags.DragEnd(hooks)),
			.. model.Settings.Centered
				? [UiEventHandler.On(UiComponentEvents.DoublePress, () => drags.Change(hooks, DeviceActions.Center / 127.0))]
				: Array.Empty<UiEventHandler>(),
		];
	}

	private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
