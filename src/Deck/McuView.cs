using System.Collections.Concurrent;
using System.Globalization;
using MacroDeck.Localization;
using MacroDeck.Ui.Components;
using MacroDeck.Ui.Dsl;
using MacroDeck.Ui.Runtime;

namespace MIDIRouter.Deck;

internal sealed class McuModel
{
	public McuModel(McuSurface surface, MixerArt? art, ViewPacer pacer, FaderStream? stream = null)
	{
		Surface = surface;
		Art = art;
		Pacer = pacer;
		Drags = new FaderDrags<int>(stream);

		Names = [.. Enumerable.Range(0, McuSurface.Strips).Select(strip => new UiState<string>(surface.Text(0, strip)))];
		Values = [.. Enumerable.Range(0, McuSurface.Strips).Select(strip => new UiState<string>(surface.Text(1, strip)))];
		Faders = [.. Enumerable.Range(0, McuSurface.Strips).Select(strip => new UiState<double>(surface.Fader(strip)))];
	}

	public McuSurface Surface { get; }

	public MixerArt? Art { get; }

	public ViewPacer Pacer { get; }

	public FaderDrags<int> Drags { get; }

	public UiState<DevicePortState> Power { get; } = new(DevicePortState.Off);

	public Func<CancellationToken, Task>? PowerPressed { get; init; }

	public UiState<bool> PowerHeld { get; } = new(false);

	public UiState<bool> Tracks { get; } = new(false);

	public Func<CancellationToken, Task>? TracksPressed { get; init; }

	public UiState<bool> TracksHeld { get; } = new(false);

	public bool Powered => Power.Value == DevicePortState.On;

	public IReadOnlyList<UiState<string>> Names { get; }

	public IReadOnlyList<UiState<string>> Values { get; }

	public IReadOnlyList<UiState<double>> Faders { get; }

	public ConcurrentDictionary<int, UiState<bool>> Lights { get; } = new();

	public ConcurrentDictionary<int, UiState<bool>> Held { get; } = new();

	public UiState<bool> Light(int note) => Lights.GetOrAdd(note, _ => new UiState<bool>(Surface.Light(note) != McuLight.Off));

	public UiState<bool> HeldState(int note) => Held.GetOrAdd(note, _ => new UiState<bool>(false));
}

internal static class McuView
{
	private const string Panel = "#2B2D32";
	private const string PanelEdge = "#1A1B1E";
	private const string Rim = "#5E6168";
	private const string Legend = "#E6E4DE";
	private const string MutedLegend = "#A4A7AE";
	private const string Transparent = "#00000000";
	private const string Channel = "#121315D9";
	private const string DisplayFace = "#0E1114";
	private const string DisplayText = "#BFE3FF";
	private const string DisplayValue = "#7FA6C4";
	private const string DarkLevel = "#3A3C42";
	private const string FaderLevel = "#5B8DEF";
	private const string PowerOnLed = "#46D369";
	private const string PowerStartingLed = "#FFB547";
	private const string PowerOffLed = "#5A2A2A";

	private const string RecColor = "#E5484D";
	private const string SoloColor = "#F5C542";
	private const string MuteColor = "#F0883E";
	private const string SelectColor = "#5B8DEF";
	private const string NavigationColor = "#5B8DEF";
	private const string PlayColor = "#46D369";
	private const string StopColor = "#A4A7AE";

	private const int Columns = McuSurface.Strips;
	private const int Rows = 9;
	private const int FaderRows = 5;

	private const double PanelPadding = 0.03;
	private const double CellGap = 0.012;
	private const double KeyRadius = 0.014;
	private const double FaderThickness = 0.02;

	private const double Unit = (1 - (2 * PanelPadding)) / Rows;

	private static readonly UiGradient PanelFace = UiGradient.Linear(
		180,
		new UiGradientStop { Offset = 0.00, Color = "#34363C" },
		new UiGradientStop { Offset = 1.00, Color = "#1D1E22" });

	private static readonly UiGradient KeyFace = UiGradient.Linear(
		180,
		new UiGradientStop { Offset = 0.00, Color = "#4C4F55" },
		new UiGradientStop { Offset = 0.50, Color = "#303237" },
		new UiGradientStop { Offset = 1.00, Color = "#1E1F23" });

	private static readonly UiGradient KeyFaceHeld = UiGradient.Linear(
		180,
		new UiGradientStop { Offset = 0.00, Color = "#6A6D75" },
		new UiGradientStop { Offset = 0.50, Color = "#45474E" },
		new UiGradientStop { Offset = 1.00, Color = "#2B2D32" });

	public static UiElement Folder(McuModel model) => new UiLayer
	{
		Key = "m",
		Fill = true,
		Children =
		[
			Background(model),
			new UiGrid
			{
				Key = "g",
				Fill = true,
				Columns = Columns,
				Rows = Rows,
				Gap = UiSize.FromBasis(CellGap),
				Padding = UiSize.FromBasis(PanelPadding),
				Children =
				[
					.. Header(model),
					Display(model),
					.. Enumerable.Range(0, McuSurface.Strips).Select(strip =>
						Pair(model, strip, (McuSurface.RecArm, Strings.Mcu.Rec(), RecColor), (McuSurface.Solo, Strings.Mcu.Solo(), SoloColor))),
					.. Enumerable.Range(0, McuSurface.Strips).Select(strip =>
						Pair(model, strip, (McuSurface.Mute, Strings.Mcu.Mute(), MuteColor), (McuSurface.Select, Strings.Mcu.Select(), SelectColor))),
					.. Enumerable.Range(0, McuSurface.Strips).Select(strip => Fader(model, strip)),
				],
			},
		],
	};

	private static UiModifier Background(McuModel model) =>
		model.Art is { } art
			? new UiModifier
			{
				Key = "bg-style",
				Radius = UiSize.FromBasis(0),
				Child = new UiButton { Key = "bg", Fill = true, Background = Panel, Source = art.Panel, Fit = UiComponentImageFits.Cover },
			}
			: new UiModifier { Key = "bg-style", Background = PanelFace, Child = new UiStack { Key = "bg", Fill = true } };

	private static IEnumerable<UiElement> Header(McuModel model)
	{
		var text = Unit * 0.2;
		var icon = Unit * 0.3;
		yield return Key(model, McuSurface.BankLeft, NavigationColor, Strings.Mcu.BankLeft(), small: false,
			[Icon(UiIcons.ArrowLeft, icon), Text(Strings.Mcu.Bank(), text)]);
		yield return Key(model, McuSurface.BankRight, NavigationColor, Strings.Mcu.BankRight(), small: false,
			[Text(Strings.Mcu.Bank(), text), Icon(UiIcons.ArrowRight, icon)]);
		yield return Key(model, McuSurface.ChannelLeft, NavigationColor, Strings.Mcu.ChannelLeft(), small: false,
			[Icon(UiIcons.ArrowLeft, icon), Text(Strings.Mcu.Channel(), text)]);
		yield return Key(model, McuSurface.ChannelRight, NavigationColor, Strings.Mcu.ChannelRight(), small: false,
			[Text(Strings.Mcu.Channel(), text), Icon(UiIcons.ArrowRight, icon)]);
		yield return Key(model, McuSurface.Stop, StopColor, Strings.Mcu.Stop(), small: false,
			[Mark(UiComponentShapes.Rectangle, Legend, Unit * 0.24)]);
		yield return Key(model, McuSurface.Play, PlayColor, Strings.Mcu.Play(), small: false,
			[Icon(UiIcons.Play, icon)]);
		yield return Key(model, McuSurface.Record, RecColor, Strings.Mcu.Record(), small: false,
			[Mark(UiComponentShapes.Circle, RecColor, Unit * 0.28)]);

		yield return new UiStack
		{
			Key = "power-cell",
			Fill = true,
			Direction = UiComponentDirections.Horizontal,
			Gap = UiSize.FromBasis(CellGap / 2),
			Children =
			[
				new UiWhen
				{
					Key = "tracks-when",
					Condition = () => model.Tracks.Value && model.TracksPressed is not null,
					Content = () => TracksKey(model),
				},
				PowerKey(model),
			],
		};
	}

	private static UiModifier TracksKey(McuModel model) => new()
	{
		Key = "tracks-style",
		Background = UiBackgroundValue.From(() => model.TracksHeld.Value ? KeyFaceHeld : KeyFace),
		Radius = UiSize.FromBasis(KeyRadius),
		AccessibilityLabel = Strings.Tracks.Open(),
		Child = new UiButton
		{
			Key = "tracks",
			Fill = true,
			Justify = UiComponentJustify.Center,
			Align = UiComponentAlignments.Center,
			Background = Transparent,
			BorderStyle = UiComponentBorderStyles.Static,
			BorderColor = Rim,
			Events =
			[
				UiEventHandler.On(UiComponentEvents.PressStart, () => model.TracksHeld.Set(true)),
				UiEventHandler.On(UiComponentEvents.PressEnd, () => model.TracksHeld.Set(false)),
				UiEventHandler.OnAsync(UiComponentEvents.Press, cancellationToken => model.TracksPressed?.Invoke(cancellationToken) ?? Task.CompletedTask),
			],
			Children = [Icon(UiIcons.ListPlay, Unit * 0.3)],
		},
	};

	private static UiModifier PowerKey(McuModel model) => new()
	{
		Key = "power-style",
		Background = UiBackgroundValue.From(() => model.PowerHeld.Value ? KeyFaceHeld : KeyFace),
		Radius = UiSize.FromBasis(KeyRadius),
		AccessibilityLabel = Strings.Mixer.Power(),
		Child = new UiButton
		{
			Key = "power",
			Fill = true,
			Direction = UiComponentDirections.Horizontal,
			Justify = UiComponentJustify.Center,
			Align = UiComponentAlignments.Center,
			Gap = UiSize.FromBasis(Unit * 0.12),
			Background = Transparent,
			BorderStyle = UiComponentBorderStyles.Static,
			BorderColor = Rim,
			Events =
			[
				UiEventHandler.On(UiComponentEvents.PressStart, () => model.PowerHeld.Set(true)),
				UiEventHandler.On(UiComponentEvents.PressEnd, () => model.PowerHeld.Set(false)),
				UiEventHandler.OnAsync(UiComponentEvents.Press, cancellationToken => model.PowerPressed?.Invoke(cancellationToken) ?? Task.CompletedTask),
			],
			Children =
			[
				new UiModifier
				{
					Key = "lamp",
					Frame = new UiFrame { Width = UiLength.OfBasis(Unit * 0.16), Height = UiLength.OfBasis(Unit * 0.16) },
					Child = new UiShape
					{
						Key = "dot",
						Shape = UiComponentShapes.Circle,
						Color = UiValue.From(() => model.Power.Value switch
						{
							DevicePortState.On => PowerOnLed,
							DevicePortState.Starting => PowerStartingLed,
							_ => PowerOffLed,
						}),
					},
				},
				new UiIcon
				{
					Key = "icon",
					Icon = UiIcons.Power,
					Size = UiSize.FromBasis(Unit * 0.34),
					Color = UiValue.From(() => model.Powered ? Legend : MutedLegend),
				},
			],
		},
	};

	private static UiModifier Display(McuModel model) => new()
	{
		Key = "display",
		ColumnSpan = Columns,
		Background = PanelEdge,
		Radius = UiSize.FromBasis(KeyRadius),
		BorderWidth = UiSize.FromBasis(0.003),
		BorderColor = Rim,
		Clip = UiComponentClips.Bounds,
		Child = new UiGrid
		{
			Key = "lcd",
			Columns = Columns,
			Rows = 1,
			Gap = UiSize.FromBasis(0.004),
			Padding = UiSize.FromBasis(0.004),
			Children =
			[
				.. Enumerable.Range(0, McuSurface.Strips).Select(strip => new UiStack
				{
					Key = Invariant($"s{strip}"),
					Fill = true,
					Direction = UiComponentDirections.Vertical,
					Justify = UiComponentJustify.SpaceBetween,
					Padding = UiSize.FromBasis(Unit * 0.1),
					Align = UiComponentAlignments.Center,
					Background = DisplayFace,
					Children =
					[
						Line("name", model.Names[strip], DisplayText, Unit * 0.24, UiComponentTextWeights.SemiBold, model),
						Line("value", model.Values[strip], DisplayValue, Unit * 0.2, UiComponentTextWeights.Medium, model),
					],
				}),
			],
		},
	};

	private static UiTextRun Line(string key, UiState<string> text, string color, double size, string weight, McuModel model) => new()
	{
		Key = key,
		// An empty line is a no-break space: it keeps its height, so it never collapses and pulls the other line over.
		Text = UiText.From(() => text.Value.Length > 0 ? text.Value : " "),
		Size = UiSize.FromBasis(size),
		Weight = weight,

		Color = UiValue.From(() => model.Powered ? color : Transparent),
		Align = UiComponentAlignments.Center,
		MaxLines = 1,
	};

	private static UiStack Pair(McuModel model, int strip, (int Base, LocalizedText Label, string Color) top, (int Base, LocalizedText Label, string Color) bottom) => new()
	{
		Key = Invariant($"p{top.Base + strip}"),
		Fill = true,
		Direction = UiComponentDirections.Vertical,
		Gap = UiSize.FromBasis(CellGap / 2),
		Children =
		[
			Key(model, top.Base + strip, top.Color, top.Label, small: true, [Text(top.Label, Math.Min(0.026, Unit * 0.18))]),
			Key(model, bottom.Base + strip, bottom.Color, bottom.Label, small: true, [Text(bottom.Label, Math.Min(0.026, Unit * 0.18))]),
		],
	};

	private static UiModifier Key(McuModel model, int note, string color, LocalizedText label, bool small, IReadOnlyList<UiElement> face)
	{
		var held = model.HeldState(note);
		var light = model.Light(note);
		var glow = Glow(color);
		return new UiModifier
		{
			Key = Invariant($"n{note}"),
			Background = UiBackgroundValue.From(() => held.Value ? KeyFaceHeld : light.Value && model.Powered ? glow : KeyFace),
			Radius = UiSize.FromBasis(KeyRadius),
			AccessibilityLabel = label,
			Disabled = UiValue.From(() => !model.Powered),
			Child = new UiButton
			{
				Key = Invariant($"k{note}"),

				Fill = small,
				Direction = UiComponentDirections.Horizontal,
				Justify = UiComponentJustify.Center,
				Align = UiComponentAlignments.Center,
				Gap = UiSize.FromBasis(Unit * 0.06),
				Background = Transparent,
				BorderStyle = UiComponentBorderStyles.Static,
				BorderColor = Rim,
				Events =
				[
					UiEventHandler.On(UiComponentEvents.PressStart, () =>
					{
						held.Set(true);
						model.Surface.Press(note);
					}),
					UiEventHandler.On(UiComponentEvents.PressEnd, () =>
					{
						held.Set(false);
						model.Surface.Release(note);
					}),
				],
				Children = face,
			},
		};
	}

	private static UiModifier Fader(McuModel model, int strip)
	{
		var level = model.Faders[strip];
		var hooks = Hooks(model, strip, level);
		return new UiModifier
		{
			Key = Invariant($"f{strip}"),
			RowSpan = FaderRows,
			Radius = UiSize.FromBasis(KeyRadius),
			BorderWidth = UiSize.FromBasis(0.003),
			BorderColor = Rim,
			Clip = UiComponentClips.Bounds,
			Disabled = UiValue.From(() => !model.Powered),
			Child = new UiStack
			{
				Key = "ch",
				Direction = UiComponentDirections.Vertical,
				Align = UiComponentAlignments.Center,
				Gap = UiSize.FromBasis(0.008),
				Padding = UiSize.FromBasis(0.012),
				Background = Channel,
				Children =
				[
					new UiSlider
					{
						Key = "fd",
						Fill = true,
						Level = UiValue.From(() => level.Value),
						Step = 1.0 / 1023,
						Direction = UiComponentDirections.Vertical,

						Interaction = UiComponentSliderInteractions.Relative,
						LevelColor = UiValue.From(() => model.Powered ? FaderLevel : DarkLevel),
						Thickness = UiSize.FromBasis(FaderThickness),
						Events =
						[
							UiEventHandler.On(UiComponentEvents.PointerDown, data => model.Drags.PointerDown(hooks, data)),
							UiEventHandler.On(UiComponentEvents.PointerMove, data => model.Drags.PointerMove(hooks, data)),
							UiEventHandler.On(UiComponentEvents.PointerUp, data => model.Drags.PointerUp(hooks, data)),
							UiEventHandler.On(UiComponentEvents.DragEnd, () => model.Drags.DragEnd(hooks)),
							UiEventHandler.On(UiComponentEvents.Adjust, data => model.Drags.Adjust(hooks, data)),
							UiEventHandler.On(UiComponentEvents.Change, data => model.Drags.Change(hooks, data)),
						],
					},
					Text(LocalizedText.FromLiteral(Invariant($"{strip + 1}")), Math.Min(0.026, Unit * 0.2)),
				],
			},
		};
	}

	private static FaderHooks<int> Hooks(McuModel model, int strip, UiState<double> level) => new(
		strip,
		true,
		McuSurface.FaderMax,
		null,
		level.Peek,
		value => model.Surface.Move(strip, value / (double)McuSurface.FaderMax),
		value => model.Surface.Move(strip, value),
		pointer => model.Surface.Touch(strip, true, pinned: pointer),
		final =>
		{
			model.Pacer.Set(level, final);
			model.Surface.Touch(strip, false);
		});

	private static UiTextRun Text(LocalizedText text, double size) => new()
	{
		Key = "label",
		Text = text,
		Size = UiSize.FromBasis(size),
		Weight = UiComponentTextWeights.SemiBold,
		Color = Legend,
		Align = UiComponentAlignments.Center,
		MaxLines = 1,
	};

	private static UiIcon Icon(string icon, double size) => new()
	{
		Key = "icon-" + icon,
		Icon = icon,
		Size = UiSize.FromBasis(size),
		Color = Legend,
	};

	private static UiModifier Mark(string shape, string color, double size) => new()
	{
		Key = "mark",
		Frame = new UiFrame { Width = UiLength.OfBasis(size), Height = UiLength.OfBasis(size) },
		Child = new UiShape { Key = "shape", Shape = shape, Color = color },
	};

	// The light's color, strong at the top and fading down, over the panel.
	private static UiGradient Glow(string color) => UiGradient.Linear(
		180,
		new UiGradientStop { Offset = 0.00, Color = color + "E6" },
		new UiGradientStop { Offset = 1.00, Color = color + "80" });

	private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
