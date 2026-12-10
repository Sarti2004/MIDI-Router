using System.Globalization;
using System.Text.Json;
using MacroDeck.Localization;
using MacroDeck.Sdk.Actions;
using MacroDeck.Ui.Components;
using MacroDeck.Ui.Config;
using MacroDeck.Ui.Config.Options;
using MacroDeck.Ui.Dsl;
using MacroDeck.Ui.Runtime;

namespace MIDIRouter.Deck;

internal sealed class DeviceEditorView : IDisposable
{
	public const string PageId = "virtual-device";

	private const string PlaceMode = "place";
	private const string MoveMode = "move";
	private const int DefaultChannel = 16;
	private const int FirstNote = 36;
	private const int FirstController = 20;

	// A change to the device redraws the preview in one patch, which Macro Deck takes up to 64 KB.
	private const int MaxPreviewBytes = 56 * 1024;

	private readonly DeviceStore _store;
	private readonly DeviceActions _actions;
	private readonly MixerModel _mixer;
	private readonly Func<Task> _switchOn;
	private readonly UiState<DeviceElementKind> _placeKind = new(DeviceElementKind.Button);
	private readonly UiState<string> _mode = new(PlaceMode);
	private readonly UiState<(LocalizedText Text, string Severity)> _status = new((Strings.Editor.Status.Hint(), "info"));

	public DeviceEditorView(DeviceStore store, DeviceActions actions, MixerArt? art, Func<Task> switchOn)
	{
		_store = store;
		_actions = actions;
		_switchOn = switchOn;
		_mixer = new MixerModel(actions, art) { CellPressed = CellPressed };
		_mixer.Device.Set(store.Device);
		_store.Changed += OnStoreChanged;
	}

	public void Dispose() => _store.Changed -= OnStoreChanged;

	public UiConfigStack Root() => new()
	{
		Key = "d",
		Children =
		[
			DeviceSettings(),
			Palette(),
			MixerView.Preview(_mixer),
			new UiBanner { Key = "status", Severity = UiValue.From(() => _status.Value.Severity), Text = UiText.Optional(() => _status.Value.Text) },
			new UiWhen
			{
				Key = "duplicates-when",
				Condition = () => _mixer.Device.Value.DuplicateBindings().Count > 0,
				Content = () => new UiBanner
				{
					Key = "duplicates",
					Severity = "warning",
					Text = UiText.Optional(() => _mixer.Device.Value.DuplicateBindings() is [var first, ..]
						? Strings.Editor.Status.Duplicate(first.Element.Label, first.Twin.Label, first.Binding.ToString())
						: UiText.None()),
				},
			},
			new UiRepeat<string>
			{
				Key = "inspector-repeat",
				Items = UiValue.From<IReadOnlyList<string>>(() => _mixer.Selected.Value is { } id ? [id] : []),
				KeySelector = id => id,
				Template = (_, _) => Inspector(),
			},
			new UiConfigStack
			{
				Key = "exports",
				Direction = UiComponentDirections.Horizontal,
				Align = UiStackAlignments.Start,
				Children =
				[
					ExportButton("export", Strings.Editor.Export(), DeckExportTarget.Cubase),
					ExportButton("export-ableton", Strings.Editor.ExportAbleton(), DeckExportTarget.Ableton),
					ExportButton("export-camelot", Strings.Editor.ExportCamelot(), DeckExportTarget.Camelot),
					ExportButton("export-virtualdj", Strings.Editor.ExportVirtualDj(), DeckExportTarget.VirtualDj),
				],
			},
		],
	};

	private UiConfigButton ExportButton(string key, LocalizedText label, DeckExportTarget target) => new()
	{
		Key = key,
		Label = label,
		Icon = UiIcons.Upload,
		IconWithLabel = true,
		Variant = UiButtonVariants.Secondary,
		Events = [UiEventHandler.OnAsync(UiConfigEvents.Activate, _ => ExportAsync(target))],
	};

	private UiConfigStack DeviceSettings() => new()
	{
		Key = "settings",
		Direction = UiComponentDirections.Horizontal,
		Children =
		[
			new UiStringInput
			{
				Key = "name",
				Label = Strings.Editor.Name(),
				RowWeight = 2,
				Binding = Bind.Custom(() => _mixer.Device.Value.Name, name => Change(device => device with { Name = name })),
			},
			Number("columns", Strings.Editor.Columns(), 1, VirtualDevice.MaxGridSize, () => _mixer.Device.Value.Columns,
				columns => Change(device => device with { Columns = columns })),
			Number("rows", Strings.Editor.Rows(), 1, VirtualDevice.MaxGridSize, () => _mixer.Device.Value.Rows,
				rows => Change(device => device with { Rows = rows })),
		],
	};

	private UiConfigStack Palette() => new()
	{
		Key = "palette",
		Direction = UiComponentDirections.Horizontal,
		Align = UiStackAlignments.Start,
		Children =
		[
			.. Enum.GetValues<DeviceElementKind>().Select(kind => new UiConfigButton
			{
				Key = "place-" + kind.ToString().ToLowerInvariant(),
				Label = KindName(kind),
				Icon = Icon(kind),
				IconWithLabel = true,
				Variant = UiValue.From(() => _placeKind.Value == kind && _mode.Value == PlaceMode ? UiButtonVariants.Primary : UiButtonVariants.Secondary),
				Events = [UiEventHandler.On(UiConfigEvents.Activate, () =>
				{
					_placeKind.Set(kind);
					_mode.Set(PlaceMode);
					Status(Strings.Editor.Status.Hint(), "info");
				})],
			}),
			new UiConfigButton
			{
				Key = "move",
				Label = Strings.Editor.Modes.Move(),
				Icon = UiIcons.Crosshair,
				IconWithLabel = true,
				Variant = UiValue.From(() => _mode.Value == MoveMode ? UiButtonVariants.Primary : UiButtonVariants.Ghost),
				Events = [UiEventHandler.On(UiConfigEvents.Activate, () =>
				{
					_mode.Set(MoveMode);
					Status(_mixer.Selected.Peek() is null ? Strings.Editor.Status.MoveHint() : Strings.Editor.Status.MoveTargetSelected(), "info");
				})],
			},

			new UiConfigButton
			{
				Key = "delete-element",
				Label = Strings.Editor.Delete(),
				Icon = UiIcons.Trash,
				IconWithLabel = true,
				Variant = UiValue.From(() => Selected() is null ? UiButtonVariants.Ghost : UiButtonVariants.Danger),
				Events = [UiEventHandler.On(UiConfigEvents.Activate, DeleteSelected)],
			},
		],
	};

	private UiConfigStack Inspector() => new()
	{
		Key = "inspector",
		Children =
		[
			new UiHeading
			{
				Key = "selected",
				Text = UiText.Optional(() => Selected() is { } element ? Strings.Editor.Selected(element.Label, Position(element)) : UiText.None()),
				Badge = UiText.Optional(() => Selected() is { } element ? KindName(element.Kind) : UiText.None()),
			},
			new UiWhen
			{
				Key = "look-when",
				Condition = () => Selected() is not { Kind: DeviceElementKind.XyPad },
				Content = () => new UiConfigStack
				{
					Key = "look",
					Direction = UiComponentDirections.Horizontal,
					Children =
					[
						new UiStringInput
						{
							Key = "label",
							Label = Strings.Editor.Label(),
							RowWeight = 2,
							Binding = Bind.Custom(() => Selected()?.Label ?? string.Empty, label => ChangeSelected(element => element with { Label = label })),
						},
						ColorInput("color"),
					],
				},
			},
			new UiWhen
			{
				Key = "pad-look-when",
				Condition = () => Selected() is { Kind: DeviceElementKind.XyPad },
				Content = () => ColorInput("pad-color"),
			},
			new UiWhen
			{
				Key = "size-when",
				Condition = () => Selected() is { Kind: not DeviceElementKind.SmallButton },
				Content = () => new UiConfigStack
				{
					Key = "size",
					Direction = UiComponentDirections.Horizontal,
					Children =
					[
						Number("width", Strings.Editor.Width(), 1, VirtualDevice.MaxGridSize, () => Selected()?.Width ?? 1,
							width => ChangeSelected(element => element with { Width = width })),
						Number("height", Strings.Editor.Height(), 1, VirtualDevice.MaxGridSize, () => Selected()?.Height ?? 1,
							height => ChangeSelected(element => element with { Height = height })),
					],
				},
			},
			new UiWhen
			{
				Key = "centered-when",
				Condition = () => Selected() is { IsSlider: true },
				Content = () => ConfigSwitch.Row(
					"centered",
					Strings.Editor.Centered.Label(),
					Bind.Custom(() => Selected()?.Centered == true, centered => ChangeSelected(element => element with { Centered = centered })),
					Strings.Editor.Centered.Description()),
			},
			new UiWhen
			{
				Key = "slot-when",
				Condition = () => Selected() is { Kind: DeviceElementKind.SmallButton },
				Content = () => new UiChoiceInput
				{
					Key = "slot",
					Label = Strings.Editor.Slot(),
					Segmented = true,
					Options = UiValue.Of<IReadOnlyList<UiOption>>([UiOption.Of("0", Strings.Editor.Slots.Top()), UiOption.Of("1", Strings.Editor.Slots.Bottom())]),
					Binding = Bind.Custom(() => Selected()?.Slot == 1 ? "1" : "0", slot => ChangeSelected(element => element with { Slot = slot == "1" ? 1 : 0 })),
				},
			},
			new UiWhen
			{
				Key = "action-when",
				Condition = () => Selected() is { Kind: not DeviceElementKind.XyPad },
				Content = () => new UiChoiceInput
				{
					Key = "action",
					Label = Strings.Editor.Action(),
					Searchable = true,
					Required = true,
					Options = UiValue.From<IReadOnlyList<UiOption>>(() => Selected() is { } element
						? [.. _actions.For(element.Kind).Select(action => UiOption.Of(action.Id, action.Name))]
						: []),
					Binding = Bind.Custom(() => Selected()?.ActionId ?? string.Empty, ChangeAction),
				},
			},
			new UiWhen
			{
				Key = "pad-when",
				Condition = () => Selected() is { Kind: DeviceElementKind.XyPad },
				Content = PadSettings,
			},
			// As on DoriDeck's MIDI keys page: the chosen action's own parameters.
			.. _actions.All.Where(action => action.Parameters.Count > 0).Select(action => new UiWhen
			{
				Key = action.Id + "-when",
				Condition = () => Selected()?.ActionId == action.Id,
				Content = () => new UiFragment
				{
					Key = action.Id + "-parameters",
					Children = [.. action.Parameters.Select(parameter => Parameter(action, parameter))],
				},
			}),
		],
	};

	private UiConfigStack PadSettings() => new()
	{
		Key = "pad",
		Children =
		[
			new UiConfigStack
			{
				Key = "pad-ccs",
				Direction = UiComponentDirections.Horizontal,
				Children =
				[
					Number("pad-channel", Strings.Editor.XyPad.Channel(), 1, 16, () => Pad().Channel, channel => ChangePad(pad => pad with { Channel = channel })),
					Number("pad-x", Strings.Editor.XyPad.X(), 0, 127, () => Pad().X, x => ChangePad(pad => pad with { X = x })),
					Number("pad-y", Strings.Editor.XyPad.Y(), 0, 127, () => Pad().Y, y => ChangePad(pad => pad with { Y = y })),
				],
			},
			new UiConfigStack
			{
				Key = "pad-options",
				Children =
				[
					ConfigSwitch.Row("pad-touch", Strings.Editor.XyPad.Touch(), Bind.Custom(() => Pad().Touch is not null,
						on => ChangePad(pad => pad with { Touch = on ? NextFree([.. Used(pad), .. pad.Bindings().Select(binding => binding.Number)], FirstController) : null }))),
					ConfigSwitch.Row("pad-fine", Strings.Editor.XyPad.Fine(), Bind.Custom(() => Pad().Fine, on => ChangePad(pad => on ? Fine(pad) : pad with { Fine = false }))),
					ConfigSwitch.Row("pad-return", Strings.Editor.XyPad.Return(), Bind.Custom(() => Pad().Return, on => ChangePad(pad => pad with { Return = on }))),
				],
			},
			new UiWhen
			{
				Key = "pad-touch-when",
				Condition = () => Pad().Touch is not null,
				Content = () => Number("pad-touch-cc", Strings.Editor.XyPad.TouchCc(), 0, 127, () => Pad().Touch ?? 0, touch => ChangePad(pad => pad with { Touch = touch })),
			},
			new UiConfigStack
			{
				Key = "pad-learn",
				Direction = UiComponentDirections.Horizontal,
				Align = UiStackAlignments.Start,
				Children =
				[
					LearnButton("pad-send-x", Strings.Editor.XyPad.SendX(), XyPadPart.X),
					LearnButton("pad-send-y", Strings.Editor.XyPad.SendY(), XyPadPart.Y),
					new UiWhen
					{
						Key = "pad-send-touch-when",
						Condition = () => Pad().Touch is not null,
						Content = () => LearnButton("pad-send-touch", Strings.Editor.XyPad.SendTouch(), XyPadPart.Touch),
					},
				],
			},
		],
	};

	private UiColorInput ColorInput(string key) => new()
	{
		Key = key,
		Label = Strings.Editor.Color(),
		RowWeight = 1,
		Binding = Bind.Custom(() => Selected()?.Color ?? string.Empty,
			color => ChangeSelected(element => element with { Color = string.IsNullOrWhiteSpace(color) ? null : color })),
	};

	private UiConfigButton LearnButton(string key, LocalizedText label, XyPadPart part) => new()
	{
		Key = key,
		Label = label,
		Variant = UiButtonVariants.Secondary,
		Events = [UiEventHandler.On(UiConfigEvents.Activate, () => SendPad(part))],
	};

	private XyPadSettings Pad() => Selected() is { Kind: DeviceElementKind.XyPad } element
		? XyPadSettings.Of(element)
		: new XyPadSettings(DefaultChannel, FirstController, FirstController + 1, null, false, false);

	// The pad's own CCs must differ, and in 14-bit fit CC 1-31: a change that breaks either is refused.
	private void ChangePad(Func<XyPadSettings, XyPadSettings> change)
	{
		if (Selected(_store.Device) is not { Kind: DeviceElementKind.XyPad } element)
		{
			return;
		}

		var pad = change(XyPadSettings.Of(element));
		if (!pad.FineFits)
		{
			Status(Strings.Editor.XyPad.FineRange(), "warning");
		}
		else if (!pad.Distinct)
		{
			Status(Strings.Editor.XyPad.Same(), "warning");
		}
		else
		{
			ChangeSelected(selected => selected with { Parameters = pad.ToParameters() });
		}
	}

	private XyPadSettings Fine(XyPadSettings pad)
	{
		var used = Used(pad);
		if (pad.Touch is { } touch)
		{
			used.Add(touch);
		}

		bool Fits(int controller) => XyPadSettings.FitsFine(controller) && !used.Contains(controller + XyPadSettings.FineOffset);
		var x = Fits(pad.X) && !used.Contains(pad.X) ? pad.X : NextFree([.. used, pad.Y], 1, Fits);
		used.UnionWith([x, x + XyPadSettings.FineOffset]);
		var y = Fits(pad.Y) && !used.Contains(pad.Y) ? pad.Y : NextFree(used, 1, Fits);
		return pad with { Fine = true, X = x, Y = y };
	}

	// The CCs the other elements send on the pad's channel.
	private HashSet<int> Used(XyPadSettings pad) =>
		Used(_store.Device, MidiMessageKind.ControlChange, pad.Channel, _mixer.Selected.Peek());

	private void SendPad(XyPadPart part)
	{
		if (Selected(_store.Device) is not { Kind: DeviceElementKind.XyPad } element)
		{
			return;
		}

		if (_actions.Pads.Send(element, part) is { } sent)
		{
			Status(Strings.Editor.XyPad.Sent(sent.ToString()), "success");
		}
		else
		{
			Status(Strings.Editor.XyPad.Off(), "warning");
		}
	}

	private UiWhen Parameter(IActionDefinition action, ActionParameter parameter)
	{
		var key = action.Id + "-" + parameter.Name;
		var label = parameter.Label.IsEmpty ? UiText.None() : (UiText)parameter.Label;
		var description = parameter.Description.IsEmpty ? UiText.None() : (UiText)parameter.Description;
		UiElement input = parameter.Type switch
		{
			ActionParameterType.Boolean => new UiBooleanInput
			{
				Key = key,
				Label = label,
				Description = description,
				Binding = Bind.Custom(() => Value(parameter) is true or "true" or "True", value => SetParameter(parameter, value)),
			},
			ActionParameterType.Number => new UiNumberInput
			{
				Key = key,
				Label = label,
				Description = description,
				Required = parameter.Required,
				Min = parameter.Min is { } min ? min : UiValue.None<double>(),
				Max = parameter.Max is { } max ? max : UiValue.None<double>(),
				Step = parameter.Step is { } step ? step : UiValue.None<double>(),
				Binding = Bind.Custom(
					() => double.TryParse(Convert.ToString(Value(parameter), CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0,
					value => SetParameter(parameter, value)),
			},
			ActionParameterType.Choice => new UiChoiceInput
			{
				Key = key,
				Label = label,
				Description = description,
				Required = parameter.Required,
				Searchable = parameter.Searchable,
				Options = UiValue.Of<IReadOnlyList<UiOption>>([.. (parameter.Options ?? []).Select(option => UiOption.Of(option.Value, option.Label))]),
				Binding = Bind.Custom(() => Convert.ToString(Value(parameter), CultureInfo.InvariantCulture) ?? string.Empty, value => SetParameter(parameter, value)),
			},
			_ => new UiStringInput
			{
				Key = key,
				Label = label,
				Description = description,
				Required = parameter.Required,
				Binding = Bind.Custom(() => Convert.ToString(Value(parameter), CultureInfo.InvariantCulture) ?? string.Empty, value => SetParameter(parameter, value)),
			},
		};

		// Hidden for sliders (the value is the slider) and while the action's own condition says so.
		return new UiWhen
		{
			Key = key + "-visible",
			Condition = () => Selected() is { } element && DeviceActions.IsEdited(element, parameter)
				&& (parameter.VisibleWhen is not { } visibility
					|| visibility.Values.Contains(Convert.ToString(element.Parameters.GetValueOrDefault(visibility.ParameterName), CultureInfo.InvariantCulture), StringComparer.Ordinal)),
			Content = () => input,
		};
	}

	private static UiNumberInput Number(string key, UiText label, int min, int max, Func<int> get, Action<int> set) => new()
	{
		Key = key,
		Label = label,
		RowWeight = 1,
		Min = min,
		Max = max,
		Step = 1,
		Binding = Bind.Custom(() => (double)get(), value => set((int)Math.Clamp(Math.Round(value), min, max))),
	};

	private void CellPressed(int x, int y, int slot)
	{
		var device = _store.Device;
		var here = device.Elements.FirstOrDefault(element => element.Covers(x, y)
			&& (element.Kind != DeviceElementKind.SmallButton || element.Slot == slot));
		var selected = Selected(device);

		if (_mode.Peek() == MoveMode)
		{
			if (selected is null || (here is not null && here.Id != selected.Id))
			{
				if (here is not null)
				{
					_mixer.Selected.Set(here.Id);
					Status(Strings.Editor.Status.MoveTarget(here.Label), "info");
				}

				return;
			}

			var moved = selected with { X = x, Y = y, Slot = selected.Kind == DeviceElementKind.SmallButton ? slot : 0 };
			if (Apply(device, moved))
			{
				Status(Strings.Editor.Status.Moved(selected.Label, Position(moved)), "success");
			}

			return;
		}

		if (here is not null)
		{
			_mixer.Selected.Set(here.Id);
			Status(Strings.Editor.Status.Hint(), "info");
			return;
		}

		var placed = NewElement(device, _placeKind.Peek(), x, y, slot);
		if (Apply(device, placed))
		{
			_mixer.Selected.Set(placed.Id);
			Status(Strings.Editor.Status.Hint(), "info");
		}
	}

	// A new element sends the next note (buttons) or CC (sliders, pads) not yet used on its channel.
	private DeviceElement NewElement(VirtualDevice device, DeviceElementKind kind, int x, int y, int slot)
	{
		var pad = kind == DeviceElementKind.XyPad;
		var slider = DeviceElement.IsContinuous(kind) || pad;
		var actionId = pad ? XyPadSettings.ActionId : slider ? DeviceActions.SendControlChange : DeviceActions.SendNote;
		var used = Used(device, slider ? MidiMessageKind.ControlChange : MidiMessageKind.Note, DefaultChannel);
		var number = NextFree(used, slider ? FirstController : FirstNote);
		var parameters = pad
			? new XyPadSettings(DefaultChannel, number, NextFree([.. used, number], FirstController), null, false, false).ToParameters()
			: _actions.Defaults(actionId, DefaultChannel, number);

		var name = DefaultName(kind);
		var count = device.Elements.Count(element => DefaultName(element.Kind) == name);
		string label, id;
		do
		{
			count++;
			label = string.Create(CultureInfo.InvariantCulture, $"{name} {count}");
			id = string.Create(CultureInfo.InvariantCulture, $"{name.ToLowerInvariant()}-{count}");
		}
		while (device.Elements.Any(element => element.Id == id));

		var element = new DeviceElement(id, kind, label, x, y, 1, 1, kind == DeviceElementKind.SmallButton ? slot : 0, null,
			actionId, parameters);

		// Faders start two cells long and pads 2 × 2 when there is room.
		var longer = kind switch
		{
			DeviceElementKind.VerticalSlider => element with { Height = 2 },
			DeviceElementKind.HorizontalSlider => element with { Width = 2 },
			DeviceElementKind.XyPad => element with { Width = 2, Height = 2 },
			_ => element,
		};
		return device.PlacementError(longer) is null ? longer : element;
	}

	// Every number sent on the channel, the 14-bit pads' fine CCs included.
	private static HashSet<int> Used(VirtualDevice device, MidiMessageKind kind, int channel, string? exceptId = null) =>
	[
		.. device.Elements.Where(element => element.Id != exceptId).SelectMany(DeviceActions.Bindings)
			.Where(binding => binding.Kind == kind && binding.Channel == channel).Select(binding => binding.Number),
	];

	private static int NextFree(HashSet<int> used, int first, Func<int, bool>? fits = null) =>
		Enumerable.Range(0, 128).Select(n => (first + n) % 128).FirstOrDefault(n => !used.Contains(n) && fits?.Invoke(n) != false);

	private static string DefaultName(DeviceElementKind kind) => kind switch
	{
		DeviceElementKind.SmallButton => "Small",
		DeviceElementKind.VerticalSlider or DeviceElementKind.HorizontalSlider => "Fader",
		DeviceElementKind.Dial => "Dial",
		DeviceElementKind.XyPad => "XY",
		_ => "Button",
	};

	private void ChangeAction(string actionId)
	{
		if (Selected() is not { } element || element.ActionId == actionId || !_actions.ById.ContainsKey(actionId))
		{
			return;
		}

		var binding = DeviceActions.Binding(element);
		ChangeSelected(selected => selected with
		{
			ActionId = actionId,
			Parameters = _actions.Defaults(actionId, binding?.Channel ?? DefaultChannel, binding?.Number ?? 0),
		});
	}

	private object? Value(ActionParameter parameter) =>
		Selected() is { } element && element.Parameters.TryGetValue(parameter.Name, out var value) ? value : parameter.DefaultValue;

	private void SetParameter(ActionParameter parameter, object? value) =>
		ChangeSelected(element => element with
		{
			Parameters = new Dictionary<string, object?>(element.Parameters, StringComparer.Ordinal) { [parameter.Name] = value },
		});

	private void ChangeSelected(Func<DeviceElement, DeviceElement> change)
	{
		var device = _store.Device;
		if (Selected(device) is { } element)
		{
			Apply(device, change(element));
		}
	}

	private bool Apply(VirtualDevice device, DeviceElement element)
	{
		var changed = device.With(element);
		if (changed.PlacementError(element) is { } error)
		{
			Status(LocalizedText.FromLiteral(error), "warning");
			return false;
		}

		return Store(changed);
	}

	private bool Store(VirtualDevice changed)
	{
		if (MixerView.Size(_actions, _mixer.Art, changed) > MaxPreviewBytes)
		{
			Status(Strings.Editor.Status.Full(), "warning");
			return false;
		}

		_store.Update(_ => changed);
		return true;
	}

	private void Change(Func<VirtualDevice, VirtualDevice> change)
	{
		var changed = change(_store.Device);
		if (changed.Elements.Select(changed.PlacementError).FirstOrDefault(error => error is not null) is { } error)
		{
			Status(LocalizedText.FromLiteral(error), "warning");
			return;
		}

		Store(changed);
	}

	private void DeleteSelected()
	{
		if (Selected(_store.Device) is not { } element)
		{
			Status(Strings.Editor.Status.DeleteHint(), "info");
			return;
		}

		_store.Update(device => device.Without(element.Id));
		_mixer.Selected.Set(null);
		Status(Strings.Editor.Status.Deleted(element.Label), "success");
	}

	private async Task ExportAsync(DeckExportTarget target)
	{
		try
		{
			var result = await DeckExport.ExportAsync(_store.Device, target, CancellationToken.None).ConfigureAwait(false);
			var assigned = string.Join(", ", result.Assigned);
			Status((target, result.FallbackFolder) switch
			{
				(DeckExportTarget.Camelot, { } folder) => Strings.Editor.Status.ExportedCamelotToFolder(folder),
				(DeckExportTarget.Camelot, null) when result.Assigned.Count == 0 => Strings.Editor.Status.ExportedCamelotEmpty(),
				(DeckExportTarget.Camelot, null) => Strings.Editor.Status.ExportedCamelot(assigned),
				(DeckExportTarget.VirtualDj, { } folder) => Strings.Editor.Status.ExportedVirtualDjToFolder(folder),
				(DeckExportTarget.VirtualDj, null) => Strings.Editor.Status.ExportedVirtualDj(_store.Device.Name),
				(DeckExportTarget.Ableton, { } folder) => Strings.Editor.Status.ExportedAbletonToFolder(folder),
				(DeckExportTarget.Ableton, null) => Strings.Editor.Status.ExportedAbleton(_store.Device.FocusedChannel.ToString(CultureInfo.InvariantCulture)),
				(_, { } folder) => Strings.Editor.Status.ExportedToFolder(folder),
				_ => Strings.Editor.Status.Exported(result.Apps),
			}, "success");
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			Status(Strings.Editor.Status.ExportFailed(ex.Message), "error");
			return;
		}

		// The DAW finds the script by the device's ports, so they must be up
		await _switchOn().ConfigureAwait(false);
	}

	private void Status(LocalizedText text, string severity) => _status.Set((text, severity));

	private DeviceElement? Selected() => _mixer.Selected.Value is { } id ? _mixer.Device.Value.Elements.FirstOrDefault(element => element.Id == id) : null;

	private DeviceElement? Selected(VirtualDevice device) => _mixer.Selected.Peek() is { } id ? device.Elements.FirstOrDefault(element => element.Id == id) : null;

	private void OnStoreChanged()
	{
		var device = _store.Device;
		_mixer.Device.Set(device);
		if (_mixer.Selected.Peek() is { } id && device.Elements.All(element => element.Id != id))
		{
			_mixer.Selected.Set(null);
		}
	}

	private static string Position(DeviceElement element) => element.Kind == DeviceElementKind.SmallButton
		? string.Create(CultureInfo.InvariantCulture, $"{element.X + 1},{element.Y + 1} {(element.Slot == 0 ? "▲" : "▼")}")
		: string.Create(CultureInfo.InvariantCulture, $"{element.X + 1},{element.Y + 1} ({element.Width}×{element.Height})");

	private static LocalizedText KindName(DeviceElementKind kind) => kind switch
	{
		DeviceElementKind.SmallButton => Strings.Editor.Kinds.SmallButton(),
		DeviceElementKind.VerticalSlider => Strings.Editor.Kinds.VerticalSlider(),
		DeviceElementKind.HorizontalSlider => Strings.Editor.Kinds.HorizontalSlider(),
		DeviceElementKind.Dial => Strings.Editor.Kinds.Dial(),
		DeviceElementKind.XyPad => Strings.Editor.Kinds.XyPad(),
		_ => Strings.Editor.Kinds.Button(),
	};

	private static string Icon(DeviceElementKind kind) => kind switch
	{
		DeviceElementKind.SmallButton => UiIcons.Grid,
		DeviceElementKind.VerticalSlider => UiIcons.Sliders,
		DeviceElementKind.HorizontalSlider => UiIcons.AlignMiddle,
		DeviceElementKind.Dial => UiIcons.Disc,
		DeviceElementKind.XyPad => UiIcons.Crosshair,
		_ => UiIcons.ActionButtonType,
	};
}
