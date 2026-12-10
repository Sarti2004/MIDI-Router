using System.Globalization;
using System.Text.Json;
using MacroDeck.Sdk.Widgets;
using MacroDeck.Ui.Components;
using MacroDeck.Ui.Config;
using MacroDeck.Ui.Dsl;
using MacroDeck.Ui.Model.Surfaces;
using MacroDeck.Ui.Runtime;
using MacroDeck.Ui.Widgets;

namespace MIDIRouter.Deck;

internal sealed record XyPadWidgetSettings(string? Color, XyPadSettings Pad)
{
	public const int DefaultChannel = 16;
	public const int DefaultX = 24;
	public const int DefaultY = 25;
	public const int DefaultTouch = 26;

	public static XyPadWidgetSettings From(JsonElement data)
	{
		if (data.ValueKind != JsonValueKind.Object)
		{
			return new XyPadWidgetSettings(null, new XyPadSettings(DefaultChannel, DefaultX, DefaultY, null, false, false));
		}

		var pad = new XyPadSettings(
			WidgetData.Number(data, XyPadWidget.ChannelKey, 1, 16, DefaultChannel),
			WidgetData.Number(data, XyPadWidget.XKey, 0, 127, DefaultX),
			WidgetData.Number(data, XyPadWidget.YKey, 0, 127, DefaultY),
			WidgetData.Flag(data, XyPadWidget.TouchKey) ? WidgetData.Number(data, XyPadWidget.TouchControllerKey, 0, 127, DefaultTouch) : null,
			WidgetData.Flag(data, XyPadWidget.FineKey),
			WidgetData.Flag(data, XyPadWidget.ReturnKey));
		return new XyPadWidgetSettings(WidgetData.Color(data, XyPadWidget.ColorKey), pad.FineFits ? pad : pad with { Fine = false });
	}

	public DeviceElement Element(string id) =>
		new(id, DeviceElementKind.XyPad, string.Empty, 0, 0, 1, 1, 0, Color, XyPadSettings.ActionId, Pad.ToParameters());
}

internal sealed class XyPadWidgetModel(DeviceElement element, XyPads pads, ViewPacer pacer, bool powered, Func<bool> isOn, Action offerPower)
{
	public DeviceElement Element { get; } = element;

	public ViewPacer Pacer { get; } = pacer;

	public XyTouches Touches { get; } = new(pads);

	public UiState<(double X, double Y)> Position { get; } = new((pads.Position(element).X, pads.Position(element).Y));

	public UiState<bool> Touched { get; } = new(pads.Position(element).Touched);

	public UiState<bool> Powered { get; } = new(powered);

	public void PointerDown(UiEventData data)
	{
		if (!isOn())
		{
			offerPower();
			return;
		}

		Touches.PointerDown(Element, data);
	}

	public void Refresh()
	{
		var (x, y, touched) = pads.Position(Element);
		Pacer.Set(Position, (x, y));
		Pacer.Set(Touched, touched);
	}
}

internal static class XyPadWidget
{
	public const string TypeId = "midi-xy-pad";

	public const string ColorKey = "color";
	public const string ChannelKey = "channel";
	public const string XKey = "x";
	public const string YKey = "y";
	public const string TouchKey = "touch";
	public const string TouchControllerKey = "touchController";
	public const string FineKey = "fine";
	public const string ReturnKey = "return";

	private const string DefaultAccent = "#5B8DEF";
	private const string DarkLevel = "#3A3C42";
	private const string Rim = "#5E6168";
	private const string Surface = "#121315";
	private const string MutedLegend = "#A4A7AE";

	private const double TextSize = 0.11;
	private const double Radius = 0.08;
	private const double BorderWidth = 0.012;

	private const double DotSize = 0.28;

	private static readonly (double X, double Y) SamplePosition = (0.65, 0.6);

	private static readonly string Schema = $$"""
		{
		  "type": "object",
		  "properties": {
		    "{{ColorKey}}": { "type": ["string", "null"] },
		    "{{ChannelKey}}": { "type": "number", "minimum": 1, "maximum": 16 },
		    "{{XKey}}": { "type": "number", "minimum": 0, "maximum": 127 },
		    "{{YKey}}": { "type": "number", "minimum": 0, "maximum": 127 },
		    "{{TouchKey}}": { "type": "boolean" },
		    "{{TouchControllerKey}}": { "type": "number", "minimum": 0, "maximum": 127 },
		    "{{FineKey}}": { "type": "boolean" },
		    "{{ReturnKey}}": { "type": "boolean" }
		  }
		}
		""";

	private static readonly string DefaultData = JsonSerializer.Serialize(new Dictionary<string, object>
	{
		[ChannelKey] = XyPadWidgetSettings.DefaultChannel,
		[XKey] = XyPadWidgetSettings.DefaultX,
		[YKey] = XyPadWidgetSettings.DefaultY,
		[TouchKey] = false,
		[TouchControllerKey] = XyPadWidgetSettings.DefaultTouch,
		[FineKey] = false,
		[ReturnKey] = false,
	});

	public static WidgetTypeDescriptor Descriptor { get; } = new(
		TypeId,
		Strings.Widgets.XyPad.Name(),
		Strings.Widgets.XyPad.Description(),
		DefaultData: DefaultData,
		DataSchema: Schema,
		HasConfiguration: true);

	// The live tile.
	public static UiElement Face(XyPadWidgetModel model, XyPadWidgetSettings settings, MixerArt? art, UiSurface surface) =>
		Layout(settings.Pad, settings.Color, art, model.Position, model.Touched, model.Powered, Events(model), surface);

	public static UiElement Preview(XyPadWidgetSettings settings, MixerArt? art, UiSurface surface) =>
		Layout(settings.Pad, settings.Color, art, new UiState<(double X, double Y)>(SamplePosition), new UiState<bool>(false), new UiState<bool>(true), [], surface);

	public static UiElement Config(JsonElement data)
	{
		var settings = XyPadWidgetSettings.From(data);
		var pad = settings.Pad;
		var color = new UiState<string>(settings.Color ?? string.Empty);
		var channel = new UiState<double>(pad.Channel);
		var x = new UiState<double>(pad.X);
		var y = new UiState<double>(pad.Y);
		var touch = new UiState<bool>(pad.Touch is not null);
		var touchController = new UiState<double>(pad.Touch ?? WidgetData.Number(data, TouchControllerKey, 0, 127, XyPadWidgetSettings.DefaultTouch));
		var fine = new UiState<bool>(WidgetData.Flag(data, FineKey));
		var spring = new UiState<bool>(pad.Return);
		bool FineMisfits() => fine.Value && !(XyPadSettings.FitsFine((int)Math.Round(x.Value)) && XyPadSettings.FitsFine((int)Math.Round(y.Value)));

		return new UiWidgetConfiguration
		{
			Key = "root",
			Properties = new UiWidgetProperties
			{
				Key = "properties",
				Children =
				[
					new UiColorInput { Key = ColorKey, Label = Strings.Editor.Color(), Binding = Bind.To(color) },
					new UiConfigStack
					{
						Key = "ccs",
						Direction = UiComponentDirections.Horizontal,
						Children =
						[
							Number(ChannelKey, Strings.Editor.XyPad.Channel(), 1, 16, channel),
							Number(XKey, Strings.Editor.XyPad.X(), 0, 127, x),
							Number(YKey, Strings.Editor.XyPad.Y(), 0, 127, y),
						],
					},
					new UiConfigStack
					{
						Key = "options",
						Children =
						[
							ConfigSwitch.Row(TouchKey, Strings.Editor.XyPad.Touch(), Bind.To(touch)),
							ConfigSwitch.Row(FineKey, Strings.Editor.XyPad.Fine(), Bind.To(fine)),
							ConfigSwitch.Row(ReturnKey, Strings.Editor.XyPad.Return(), Bind.To(spring)),
						],
					},
					new UiWhen
					{
						Key = "fine-range-when",
						Condition = FineMisfits,
						Content = () => new UiBanner { Key = "fine-range", Severity = "warning", Text = Strings.Editor.XyPad.FineRange() },
					},
					new UiWhen
					{
						Key = "touch-when",
						Condition = () => touch.Value,
						Content = () => Number(TouchControllerKey, Strings.Editor.XyPad.TouchCc(), 0, 127, touchController),
					},
				],
			},
		};
	}

	public static bool IsFor(UiSurface surface, string? qualifiedId) =>
		UiWidgetSurface.IsFor(surface, TypeId) || (qualifiedId is { Length: > 0 } && UiWidgetSurface.IsFor(surface, qualifiedId));

	public static bool IsConfigurationFor(UiSurface surface, string? qualifiedId) =>
		UiWidgetSurface.IsConfigurationFor(surface, TypeId) || (qualifiedId is { Length: > 0 } && UiWidgetSurface.IsConfigurationFor(surface, qualifiedId));

	private static UiModifier Layout(XyPadSettings pad, string? color, MixerArt? art, UiState<(double X, double Y)> position, UiState<bool> touched,
		UiState<bool> powered, IReadOnlyList<UiEventHandler> events, UiSurface surface)
	{
		var accent = color ?? DefaultAccent;
		var travel = 1 - DotSize;

		var button = new UiButton
		{
			Key = "pad",
			Direction = UiComponentDirections.Vertical,
			Justify = UiComponentJustify.Center,
			Align = UiComponentAlignments.Center,
			Background = Surface,
			Events = events,
		};
		button = art?.Dot is { } dot
			? button with
			{
				Source = dot,
				Fit = UiComponentImageFits.Contain,
				Zoom = DotSize,
				OffsetX = UiValue.From(() => (position.Value.X - 0.5) * travel),
				OffsetY = UiValue.From(() => (0.5 - position.Value.Y) * travel),
				Tint = UiValue.From(() => powered.Value ? accent : DarkLevel),
			}
			: button with
			{
				Children =
				[
					new UiTextRun
					{
						Key = "val",
						Text = UiText.From(() => string.Create(CultureInfo.InvariantCulture,
							$"{pad.Value(position.Value.X)} · {pad.Value(position.Value.Y)}")),
						Size = UiSize.FromBasis(TextSize),
						Color = UiValue.From(() => powered.Value ? MutedLegend : DarkLevel),
						Align = UiComponentAlignments.Center,
						MaxLines = 1,
					},
				],
			};

		return new UiModifier
		{
			Key = "xy",
			Padding = UiWidgetSafeArea.For(surface),
			AccessibilityLabel = UiText.Of(pad.ToString()),
			Child = new UiModifier
			{
				Key = "rim",
				Radius = UiSize.FromBasis(Radius),
				BorderWidth = UiSize.FromBasis(BorderWidth),
				BorderColor = UiValue.From(() => touched.Value ? accent : Rim),
				Clip = UiComponentClips.Bounds,
				Child = button,
			},
		};
	}

	private static IReadOnlyList<UiEventHandler> Events(XyPadWidgetModel model) =>
	[
		UiEventHandler.On(UiComponentEvents.PointerDown, model.PointerDown),
		UiEventHandler.On(UiComponentEvents.PointerMove, data => model.Touches.PointerMove(model.Element, data)),
		UiEventHandler.On(UiComponentEvents.PointerUp, data => model.Touches.PointerUp(model.Element, data)),
	];

	private static UiNumberInput Number(string key, UiText label, int min, int max, UiState<double> state) => new()
	{
		Key = key,
		Label = label,
		RowWeight = 1,
		Min = min,
		Max = max,
		Step = 1,
		Binding = Bind.To(state),
	};
}
