using System.Globalization;
using System.Text.Json;
using MacroDeck.Localization;
using MacroDeck.Plugin.Hosting.Integrations.HostApis;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.ConfigFlow;
using MacroDeck.Sdk.Events;
using MacroDeck.Sdk.Issues;
using MacroDeck.Sdk.Notifications;
using MacroDeck.Sdk.FolderViews;
using MacroDeck.Sdk.Profiles;
using MacroDeck.Sdk.Ui;
using MacroDeck.Sdk.Variables;
using MacroDeck.Sdk.Widgets;
using MacroDeck.Ui.Model.Surfaces;
using MacroDeck.Ui.Runtime;
using MacroDeck.Ui.Widgets;
using MIDIRouter.Actions;
using MIDIRouter.Deck;
using MIDIRouter.Integration;
using MIDIRouter.Routing;
using Serilog;

namespace MIDIRouter;

internal sealed class PluginIntegration :
	IPluginIntegration,
	IEventProvider,
	IDynamicEventOptionsProvider,
	IVariableProvider,
	IUiConfigFlowProvider,
	IIntegrationIssueProvider,
	IFolderViewProvider,
	IWidgetTypeProvider,
	IUiProvider,
	IProfileProvider,
	IDisposable
{
	private const string EnabledStorageKey = "routing-enabled";
	private const string PowerStorageKey = "virtual-device-power";

	private const string FaderDelayVariable = "MIDI_ROUTER_FADER_DELAY_MS";

	private const string PowerOnActionId = "power-on";

	private static readonly TimeSpan PowerOfferDuration = TimeSpan.FromSeconds(15);

	private static readonly TimeSpan VariableFallbackRefresh = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan StateDebounce = TimeSpan.FromMilliseconds(30);

	private static readonly TimeSpan ProfilesDebounce = TimeSpan.FromMilliseconds(250);

	//Renaming the device delay to move its ports to the new name.
	private static readonly TimeSpan RenameDelay = TimeSpan.FromSeconds(1.5);

	private static readonly (string Name, string Id, VariableType Type, Func<MidiRouter, object?> Read)[] VariableSpecs =
	[
		("midi_router_mode", "mode", VariableType.Text, router => router.Modes.CurrentName),
		("midi_router_enabled", "enabled", VariableType.Boolean, router => router.Status.Enabled),
		("midi_router_status", "status", VariableType.Text, router => router.Status.Text),
		("midi_router_learned_device", "learned-device", VariableType.Text, router => router.LastLearned?.Device),
		("midi_router_learned_type", "learned-type", VariableType.Text, router => router.LastLearned?.Kind switch
		{
			null => null,
			MidiKinds.ControlChange => "cc",
			MidiKinds.ProgramChange => "program-change",
			_ => "note",
		}),
		("midi_router_learned_number", "learned-number", VariableType.Numeric, router => router.LastLearned?.Number),
		("midi_router_learned_channel", "learned-channel", VariableType.Numeric, router => router.LastLearned?.Channel),
	];

	private static readonly IReadOnlyCollection<string> VariableIds = [.. VariableSpecs.Select(spec => spec.Id)];

	private static readonly IReadOnlyList<VariableDefinition> RouterVariables =
		[.. VariableSpecs.Select(spec => VariableDefinition.Eager(spec.Name, spec.Type, refreshInterval: VariableFallbackRefresh) with { Id = spec.Id })];

	private readonly MidiRouter _router;
	private readonly PluginApi _pluginApi;
	private readonly ClaimSink _sink;
	private readonly IPluginCatalogNotifier _catalogNotifier;
	private readonly DeviceStore _device;
	private readonly DevicePort _port;
	private readonly DevicePort _mcuPort;
	private readonly OutputPool _outputs = new();
	private readonly McuSurface _mcu;
	private readonly DawVariables _daw;
	private readonly DeviceActions _deviceActions;
	private readonly TrackDeck _tracks;
	private readonly FaderStream _faders;
	private readonly Lock _sliderRefreshLock = new();
	private readonly HashSet<string> _movedSliders = new(StringComparer.Ordinal);
	private readonly ILogger _logger;
	private readonly HashSet<string> _warnedOperators = new(StringComparer.Ordinal);
	private readonly Lock _refreshLock = new();
	private readonly IReadOnlyList<IActionDefinition> _staticActions;
	private readonly IActionDefinition _powerAction;
	private readonly Lock _actionsLock = new();

	private volatile IIntegrationContext? _context;
	private CancellationTokenSource? _lifetime;
	private bool _refreshScheduled;
	private int _disposed;
	private volatile IReadOnlyList<VariableDefinition> _variables = RouterVariables;
	private volatile IReadOnlyList<IActionDefinition> _actions;
	private CancellationTokenSource? _rename;
	private int _offeringPower;
	private int _profilesRefreshing;

	public PluginIntegration(MidiRouter router, IPluginCatalogNotifier catalogNotifier, ILogger logger)
	{
		_router = router;
		_catalogNotifier = catalogNotifier;
		_logger = logger.ForContext<PluginIntegration>();
		_pluginApi = new PluginApi(router, logger);
		_sink = new ClaimSink(this);
		_device = new DeviceStore(logger);
		_port = new DevicePort(logger);
		_mcuPort = new DevicePort(logger, McuSurface.Drops, "MCU");
		_mcu = new McuSurface(_mcuPort);
		_daw = new DawVariables(_port, RefreshVariablesAsync, logger);
		var targets = new MidiTargets(router, _port, _outputs, () => [_device.Device.Name, McuSurface.PortName], OfferPowerOn);

		_powerAction = new DevicePowerAction(_port, SetPowerAsync);
		_staticActions =
		[
			new SetModeAction(router),
			new RoutingSwitchAction(router, SaveEnabledAsync),
			new SendControlChangeAction(targets),
			new SendNoteAction(targets),
			new SendProgramChangeAction(targets),
			new SendSysExAction(targets),
			new PanicAction(router),
			new LearnCodeAction(router, () => _context?.NotificationService),
			new ExportDeviceAction(_device, () => _context?.NotificationService, () => SetPowerAsync(true), DeckExportTarget.Cubase),
			new ExportDeviceAction(_device, () => _context?.NotificationService, () => SetPowerAsync(true), DeckExportTarget.Ableton),
			new ExportDeviceAction(_device, () => _context?.NotificationService, () => SetPowerAsync(true), DeckExportTarget.Camelot),
			new ExportDeviceAction(_device, () => _context?.NotificationService, () => SetPowerAsync(true), DeckExportTarget.VirtualDj),
		];
		_actions = _staticActions;
		_deviceActions = new DeviceActions(_staticActions, _device, _port);
		_tracks = new TrackDeck(
			_device,
			_port,
			TrackLabels,
			viewId => new TrackShortcut(
				viewId,
				viewId == McuFolderView.Id ? Text(Strings.FolderViews.Mcu.Name()) : Text(Strings.Pages.VirtualDevice())),
			[MixerFolderView.Id, McuFolderView.Id],
			() => OfferPowerOn(Strings.Tracks.OffMessage()),
			logger);
		_faders = new FaderStream(logger, FaderDelay());

		_router.Modes.Changed += OnStateChanged;
		_router.StatusChanged += OnStatusChanged;
		_router.Learned += OnStateChanged;
		_device.Changed += OnDeviceChanged;
		_deviceActions.SliderMoved += OnSliderMoved;
		_deviceActions.TitleChanged += RefreshDeviceVariable;
		_daw.InUseChanged += RefreshActions;
		_tracks.Changed += RefreshProfiles;
	}

	public IReadOnlyList<IActionDefinition> Actions => _actions;

	public string ProviderName => "MIDI Router";

	public IReadOnlyList<EventDefinition> EventDefinitions => RouterEvents.Definitions;

	public IReadOnlyList<VariableDefinition> Variables => _variables;

	public IReadOnlyList<VariableDefinition> DeclaredVariables => Variables;

	// The DAW variables: a catalog of the virtual device port's messages.
	public bool SupportsCatalog => DevicePort.CanOpen;

	public string CatalogName => "DAW (Virtual MIDI Device)";

	public bool SupportsSearch => false;

	public bool SupportsPush => DevicePort.CanOpen;

	public bool AllowsMultipleConfigurations => false;

	public bool RequiresConfiguration => false;

	public bool ServesConfigUiTree => true;

	public async Task InitializeAsync(IIntegrationContext context)
	{
		_lifetime?.Cancel();
		_lifetime = new CancellationTokenSource();
		_context = context;

		context.Events.BindingsChanged -= ApplyBindings;
		context.Events.BindingsChanged += ApplyBindings;

		var enabled = await context.Storage.ReadAsync(EnabledStorageKey).ConfigureAwait(false);
		//var power = await context.Storage.ReadAsync(PowerStorageKey).ConfigureAwait(false);
		await _device.LoadAsync(context.Storage).ConfigureAwait(false);
		_mixerArt ??= await RegisterMixerArtAsync(context).ConfigureAwait(false);
		var config = await ReadConfigAsync(context).ConfigureAwait(false);

		// Opening devices can take some time
		await Task.Run(() =>
		{
			_router.SetEnabled(!bool.TryParse(enabled.Content, out var on) || on);
			_router.Apply(config);
		}).ConfigureAwait(false);

		ApplyBindings();
		_router.Sink = _sink;
		try
		{
			await _tracks.AttachAsync(context.Deck, context.Storage).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			_logger.Warning(ex, "The decks are unavailable: Exit won't leave the tracks profile.");
		}

		/* if (bool.TryParse(power.Content, out var on) && on)
		{
			_ = SetPowerAsync(true);
		} */

		try
		{
			await _pluginApi.RegisterAsync(context.Messages, _lifetime.Token).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			_logger.Warning(ex, "The plugin subscription API is unavailable.");
		}

		_logger.Information(
			"Initialized: {Inputs} keyboard(s) selected, output {Output}, mode {Mode}.",
			config.InputDevices.Count,
			config.OutputName.Length > 0 ? config.OutputName : "(none)",
			_router.Modes.CurrentName);
		_ = NotifyDeclarationsAsync(context);
		_ = RefreshHostState(issuesChanged: true);
	}

	public Task ShutdownAsync()
	{
		if (_context is { } context)
		{
			context.Events.BindingsChanged -= ApplyBindings;
		}

		_router.Sink = null;
		_tracks.Detach();
		_lifetime?.Cancel();
		_context = null;

		// The ports go with the plugin
		_deviceActions.Pads.ReleaseAll();
		return Task.WhenAll(_port.SwitchOffAsync(), _mcuPort.SwitchOffAsync());
	}

	public void Dispose()
	{
		// The host can dispose it twice when it stops before serving; the second pass would cancel disposed tokens.
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}

		_router.Modes.Changed -= OnStateChanged;
		_router.StatusChanged -= OnStatusChanged;
		_router.Learned -= OnStateChanged;
		_device.Changed -= OnDeviceChanged;
		_deviceActions.SliderMoved -= OnSliderMoved;
		_deviceActions.TitleChanged -= RefreshDeviceVariable;
		_daw.InUseChanged -= RefreshActions;
		_tracks.Changed -= RefreshProfiles;
		_rename?.Cancel();
		_tracks.Dispose();
		_faders.Dispose();
		_daw.Dispose();
		_port.Dispose();
		_mcu.Dispose();
		_mcuPort.Dispose();
		_outputs.Dispose();
		_pluginApi.Dispose();
		_lifetime?.Dispose();
	}

	public IConfigFlow CreateConfigFlow() => new RouterConfigFlow(_router);

	// The tracks profile, once the Live script has sent a track list.
	public IReadOnlyList<VirtualProfileDescriptor> GetProfiles() => _tracks.Profiles;

	public Task HandleWidgetInteractionAsync(string profileId, string folderId, string widgetId, WidgetInteraction interaction) =>
		_tracks.PressAsync(widgetId, interaction);

	private static TracksProfileLabels TrackLabels(VirtualDevice device) =>
		new(Text(Strings.Tracks.ProfileName(device.Name)), Text(Strings.Tracks.Back()), Text(Strings.Tracks.More()), Text(Strings.Tracks.Exit()));

	private static string Text(LocalizedString text)
	{
		var catalog = Strings.LocalizationCatalog;
		if (!catalog.TryGetTemplate(CultureInfo.CurrentUICulture.Name, text.Key.Name, out var template)
			&& !catalog.TryGetTemplate(catalog.DefaultCulture, text.Key.Name, out template))
		{
			return text.Key.Name;
		}

		foreach (var (name, value) in text.Arguments ?? new Dictionary<string, object?>())
		{
			var argument = value is LocalizedText literal ? literal.Literal : Convert.ToString(value, CultureInfo.InvariantCulture);
			template = template.Replace("{" + name + "}", argument, StringComparison.Ordinal);
		}

		return template;
	}

	private void RefreshProfiles(bool now)
	{
		if (now)
		{
			_catalogNotifier.CatalogChanged("virtual-profiles", "provider", "Tracks page turned");
			return;
		}

		if (Interlocked.Exchange(ref _profilesRefreshing, 1) != 0)
		{
			return;
		}

		_ = Task.Run(async () =>
		{
			await Task.Delay(ProfilesDebounce).ConfigureAwait(false);
			Volatile.Write(ref _profilesRefreshing, 0);
			_catalogNotifier.CatalogChanged("virtual-profiles", "provider", "Track list changed");
		});
	}

	private static FolderViewDescriptor MixerFolderView { get; } = new(
		"mixer",
		Strings.FolderViews.Mixer.Name(),
		Strings.FolderViews.Mixer.Description());

	private static FolderViewDescriptor McuFolderView { get; } = new(
		"mcu",
		Strings.FolderViews.Mcu.Name(),
		Strings.FolderViews.Mcu.Description());

	private string? _qualifiedMixerViewId;
	private string? _qualifiedMcuViewId;
	private volatile MixerArt? _mixerArt;

	public IReadOnlyList<FolderViewDescriptor> GetFolderViews() => [MixerFolderView, McuFolderView];

	public async Task InitializeAsync(IFolderViewProviderContext context, CancellationToken cancellationToken = default)
	{
		var registration = await context.RegisterFolderViewAsync(MixerFolderView, cancellationToken).ConfigureAwait(false);
		_qualifiedMixerViewId = registration.FolderViewId;
		var mcu = await context.RegisterFolderViewAsync(McuFolderView, cancellationToken).ConfigureAwait(false);
		_qualifiedMcuViewId = mcu.FolderViewId;
	}

	private string? _qualifiedSliderId;
	private string? _qualifiedXyPadId;

	public IReadOnlyList<WidgetTypeDescriptor> GetWidgetTypes() => [SliderWidget.Descriptor, XyPadWidget.Descriptor];

	public async Task InitializeAsync(IWidgetTypeProviderContext context, CancellationToken cancellationToken = default)
	{
		var slider = await context.RegisterWidgetTypeAsync(SliderWidget.Descriptor, cancellationToken).ConfigureAwait(false);
		_qualifiedSliderId = slider.WidgetTypeId;
		var pad = await context.RegisterWidgetTypeAsync(XyPadWidget.Descriptor, cancellationToken).ConfigureAwait(false);
		_qualifiedXyPadId = pad.WidgetTypeId;
	}

	// The widget's settings page comes on the config surface, which the config flow already declares.
	public IReadOnlyList<UiSurfaceDeclaration> Surfaces { get; } =
	[
		new UiSurfaceDeclaration { Kind = UiSurfaceKinds.Page, SessionMode = UiSessionModes.Exclusive },
		new UiSurfaceDeclaration { Kind = UiSurfaceKinds.Folder, SessionMode = UiSessionModes.Shared },
		new UiSurfaceDeclaration { Kind = UiSurfaceKinds.Widget, SessionMode = UiSessionModes.Exclusive },
		new UiSurfaceDeclaration { Kind = UiSurfaceKinds.Preview, SessionMode = UiSessionModes.Exclusive },
	];

	public IReadOnlyList<UiPageDeclaration> Pages { get; } =
		[new UiPageDeclaration { Id = DeviceEditorView.PageId, Title = Strings.Pages.VirtualDevice(), IconName = "sliders" }];

	public Task<IUiSession?> CreateSessionAsync(UiSessionRequest request, CancellationToken cancellationToken)
	{
		var surface = request.Surface;
		if (surface.Kind == UiSurfaceKinds.Page && Attribute(surface, UiPageSurfaceAttributes.PageId) == DeviceEditorView.PageId)
		{
			var editor = new DeviceEditorView(_device, _deviceActions, _mixerArt, () => SetPowerAsync(true));
			return Task.FromResult<IUiSession?>(new ViewSession(new UiView(surface, editor.Root()), editor.Dispose));
		}

		if (surface.Kind == UiSurfaceKinds.Folder
			&& Attribute(surface, UiFolderSurfaceAttributes.ViewId) is { } viewId
			&& (viewId == MixerFolderView.Id || viewId == _qualifiedMixerViewId))
		{
			var pacer = new ViewPacer(_logger);
			var folderId = Attribute(surface, UiFolderSurfaceAttributes.FolderId);
			_tracks.ViewShown(MixerFolderView.Id, folderId);
			var mixer = new MixerModel(_deviceActions, _mixerArt, pacer, _faders)
			{
				PowerPressed = TogglePowerAsync,
				TracksPressed = _ => _tracks.OpenAsync(folderId),
			};
			mixer.Device.Set(_device.Device);
			mixer.Power.Set(_port.State);
			mixer.Tracks.Set(_tracks.Available);
			void OnTracks(bool _) => pacer.Set(mixer.Tracks, _tracks.Available);
			void OnChanged() => pacer.Set(mixer.Device, _device.Device);
			void OnPower() => pacer.Set(mixer.Power, _port.State);
			void OnActivity(bool input) => (input ? mixer.MidiIn : mixer.MidiOut).Pulse(pacer);
			void OnTitle(string variableId)
			{
				if (variableId == DeviceActions.TrackTitleVariableId)
				{
					pacer.Set(mixer.Track, _deviceActions.Title(variableId));
				}
			}

			void OnSlider(string variableId, int value)
			{
				var elementId = variableId[DeviceActions.SliderPrefix.Length..];
				if (mixer.Readouts.TryGetValue(elementId, out var readout))
				{
					pacer.Set(readout, value);
				}

				if (mixer.Levels.TryGetValue(elementId, out var level))
				{
					pacer.Post(level, () =>
					{
						if (!mixer.Drags.IsDragging(elementId))
						{
							level.Set(value / 127.0);
						}
					});
				}
			}

			void OnLed(string elementId, bool lit)
			{
				if (mixer.Leds.TryGetValue(elementId, out var led))
				{
					pacer.Set(led, lit);
				}
			}

			void OnPad(string elementId)
			{
				if (_device.Device.Elements.FirstOrDefault(element => element.Id == elementId) is not { } pad)
				{
					return;
				}

				var (x, y, touched) = _deviceActions.Pads.Position(pad);
				if (mixer.PadPositions.TryGetValue(elementId, out var position))
				{
					pacer.Set(position, (x, y));
				}

				if (mixer.Lit.TryGetValue(elementId, out var lit))
				{
					pacer.Set(lit, touched);
				}
			}

			var view = new UiView(surface, MixerView.Folder(mixer));
			pacer.Attach(view);
			_device.Changed += OnChanged;
			_tracks.Changed += OnTracks;
			_port.StateChanged += OnPower;
			_port.Activity += OnActivity;
			_deviceActions.SliderMoved += OnSlider;
			_deviceActions.LedChanged += OnLed;
			_deviceActions.TitleChanged += OnTitle;
			_deviceActions.Pads.Changed += OnPad;
			return Task.FromResult<IUiSession?>(new ViewSession(view, () =>
			{
				mixer.Touches.Dispose();
				foreach (var element in _device.Device.Elements.Where(element => mixer.Lit.TryGetValue(element.Id, out var held) && held.Peek()))
				{
					_deviceActions.Release(element);
				}

				_device.Changed -= OnChanged;
				_tracks.Changed -= OnTracks;
				_port.StateChanged -= OnPower;
				_port.Activity -= OnActivity;
				_deviceActions.SliderMoved -= OnSlider;
				_deviceActions.LedChanged -= OnLed;
				_deviceActions.TitleChanged -= OnTitle;
				_deviceActions.Pads.Changed -= OnPad;
				mixer.Drags.Dispose();
				pacer.Dispose();
			}));
		}

		if (surface.Kind == UiSurfaceKinds.Folder
			&& Attribute(surface, UiFolderSurfaceAttributes.ViewId) is { } mcuViewId
			&& (mcuViewId == McuFolderView.Id || mcuViewId == _qualifiedMcuViewId))
		{
			return Task.FromResult<IUiSession?>(CreateMcuSession(surface));
		}

		if (SliderWidget.IsConfigurationFor(surface, _qualifiedSliderId))
		{
			return Task.FromResult<IUiSession?>(new ViewSession(new UiView(surface, SliderWidget.Config(UiWidgetSurface.Data(surface))), () => { }));
		}

		if (SliderWidget.IsFor(surface, _qualifiedSliderId))
		{
			var settings = SliderSettings.From(UiWidgetSurface.Data(surface));
			return Task.FromResult<IUiSession?>(surface.Kind == UiSurfaceKinds.Preview
				? new ViewSession(new UiView(surface, SliderWidget.Preview(settings, surface)), () => { })
				: CreateSliderSession(surface, settings));
		}

		if (XyPadWidget.IsConfigurationFor(surface, _qualifiedXyPadId))
		{
			return Task.FromResult<IUiSession?>(new ViewSession(new UiView(surface, XyPadWidget.Config(UiWidgetSurface.Data(surface))), () => { }));
		}

		if (XyPadWidget.IsFor(surface, _qualifiedXyPadId))
		{
			var settings = XyPadWidgetSettings.From(UiWidgetSurface.Data(surface));
			return Task.FromResult<IUiSession?>(surface.Kind == UiSurfaceKinds.Preview
				? new ViewSession(new UiView(surface, XyPadWidget.Preview(settings, _mixerArt, surface)), () => { })
				: CreateXyPadSession(surface, settings));
		}

		return Task.FromResult<IUiSession?>(null);
	}

	private ViewSession CreateXyPadSession(MacroDeck.Ui.Model.Surfaces.UiSurface surface, XyPadWidgetSettings settings)
	{
		var widgetId = UiWidgetSurface.WidgetId(surface) ?? Guid.NewGuid();
		var element = settings.Element("widget-" + widgetId.ToString("N", CultureInfo.InvariantCulture));
		var pads = _deviceActions.Pads;
		var pacer = new ViewPacer(_logger);
		var model = new XyPadWidgetModel(element, pads, pacer, _port.State == DevicePortState.On, () => _port.State == DevicePortState.On, OfferPowerOn);
		void OnPower() => pacer.Set(model.Powered, _port.State == DevicePortState.On);
		void OnReceived(DeviceMessage message) => pads.Follow(element, message);
		void OnPad(string elementId)
		{
			if (elementId == element.Id)
			{
				model.Refresh();
			}
		}

		_port.StateChanged += OnPower;
		_port.Received += OnReceived;
		pads.Changed += OnPad;
		var view = new UiView(surface, XyPadWidget.Face(model, settings, _mixerArt, surface));
		pacer.Attach(view);
		return new ViewSession(view, () =>
		{
			_port.StateChanged -= OnPower;
			_port.Received -= OnReceived;
			pads.Changed -= OnPad;
			model.Touches.Dispose();
			pacer.Dispose();
		});
	}

	private ViewSession CreateSliderSession(MacroDeck.Ui.Model.Surfaces.UiSurface surface, SliderSettings settings)
	{
		var pacer = new ViewPacer(_logger);
		var model = new SliderWidgetModel(settings, _daw, _port, pacer, _faders, OfferPowerOn);
		void OnPower() => pacer.Set(model.Powered, _port.State == DevicePortState.On);
		void OnControl(int channel, int controller, int value)
		{
			if (channel == settings.Channel && controller == settings.Controller)
			{
				model.Follow(value);
			}
		}

		_port.StateChanged += OnPower;
		_daw.ControlChanged += OnControl;
		var view = new UiView(surface, SliderWidget.Face(model, surface));
		pacer.Attach(view);
		return new ViewSession(view, () =>
		{
			_port.StateChanged -= OnPower;
			_daw.ControlChanged -= OnControl;
			model.Drags.Dispose();
			pacer.Dispose();
		});
	}

	private ViewSession CreateMcuSession(MacroDeck.Ui.Model.Surfaces.UiSurface surface)
	{
		var pacer = new ViewPacer(_logger);
		var folderId = Attribute(surface, UiFolderSurfaceAttributes.FolderId);
		_tracks.ViewShown(McuFolderView.Id, folderId);
		var model = new McuModel(_mcu, _mixerArt, pacer, _faders)
		{
			PowerPressed = ToggleMcuPowerAsync,
			TracksPressed = _ => _tracks.OpenAsync(folderId),
		};
		model.Power.Set(_mcuPort.State);
		model.Tracks.Set(_tracks.Available);
		void OnPower() => pacer.Set(model.Power, _mcuPort.State);
		void OnTracks(bool _) => pacer.Set(model.Tracks, _tracks.Available);
		void OnDisplay(int strip)
		{
			pacer.Set(model.Names[strip], _mcu.Text(0, strip));
			pacer.Set(model.Values[strip], _mcu.Text(1, strip));
		}

		void OnLight(int note)
		{
			if (model.Lights.TryGetValue(note, out var light))
			{
				pacer.Set(light, _mcu.Light(note) != McuLight.Off);
			}
		}

		void OnFader(int fader)
		{
			if (fader < model.Faders.Count)
			{
				var state = model.Faders[fader];
				var level = _mcu.Fader(fader);
				pacer.Post(state, () =>
				{
					if (!model.Drags.IsDragging(fader))
					{
						state.Set(level);
					}
				});
			}
		}

		var view = new UiView(surface, McuView.Folder(model));
		pacer.Attach(view);
		_mcuPort.StateChanged += OnPower;
		_tracks.Changed += OnTracks;
		_mcu.DisplayChanged += OnDisplay;
		_mcu.LightChanged += OnLight;
		_mcu.FaderMoved += OnFader;
		return new ViewSession(view, () =>
		{
			_mcuPort.StateChanged -= OnPower;
			_tracks.Changed -= OnTracks;
			_mcu.DisplayChanged -= OnDisplay;
			_mcu.LightChanged -= OnLight;
			_mcu.FaderMoved -= OnFader;
			model.Drags.Dispose();
			_mcu.ReleaseAll();
			pacer.Dispose();
		});
	}

	private static string? Attribute(MacroDeck.Ui.Model.Surfaces.UiSurface surface, string name) =>
		surface.Attributes.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

	public Task<DynamicOptionsResult> GetEventOptionsAsync(EventOptionsContext context, CancellationToken cancellationToken)
	{
		var learned = _router.LastLearned;
		IReadOnlyList<ActionParameterOption> options = context.ParameterName switch
		{
			RouterEvents.DeviceParameter => LastLearnedFirst(
				[.. _router.Config.InputDevices.Select(name => new ActionParameterOption { Value = name, Label = LocalizedText.FromLiteral(name) })],
				learned?.Device),
			RouterEvents.NoteParameter => LastLearnedFirst(
				RouterEvents.NoteOptions(),
				learned is { Kind: MidiKinds.Note } ? learned.Number.ToString(CultureInfo.InvariantCulture) : null),
			_ => [],
		};

		return Task.FromResult(new DynamicOptionsResult { Options = options });
	}

	private static IReadOnlyList<ActionParameterOption> LastLearnedFirst(IReadOnlyList<ActionParameterOption> options, string? learned)
	{
		if (options.FirstOrDefault(option => string.Equals(option.Value, learned, StringComparison.Ordinal)) is not { } match)
		{
			return options;
		}

		return
		[
			new ActionParameterOption { Value = match.Value, Label = Strings.Events.LastLearned(match.Label), Metadata = match.Metadata },
			.. options.Where(option => !ReferenceEquals(option, match)),
		];
	}

	public ValueTask<VariableCatalogPage> DiscoverAsync(VariableCatalogQuery query, CancellationToken cancellationToken = default) =>
		ValueTask.FromResult(DevicePort.CanOpen ? DawVariables.Discover(query) : VariableCatalogPage.Empty);

	public ValueTask<VariableDefinition?> ResolveAsync(string localId, CancellationToken cancellationToken = default) =>
		ValueTask.FromResult(DawVariables.Owns(localId)
			? _daw.Resolve(localId)
			: _variables.FirstOrDefault(variable => string.Equals(variable.Id, localId, StringComparison.Ordinal)));

	public async ValueTask<IReadOnlyList<VariableValue>> SubscribeAsync(IReadOnlyCollection<string> localIds, CancellationToken cancellationToken = default)
	{
		var values = new List<VariableValue>(_daw.Subscribe(localIds));
		foreach (var localId in localIds.Where(localId => !DawVariables.Owns(localId)))
		{
			values.Add(VariableValue.Of(localId, await ReadAsync(localId, cancellationToken).ConfigureAwait(false)));
		}

		return values;
	}

	public Task OnAttachedAsync(IVariableSink sink, CancellationToken cancellationToken = default)
	{
		_daw.Attach(sink);
		return Task.CompletedTask;
	}

	public ValueTask<VariableReading> ReadAsync(string localId, CancellationToken cancellationToken = default)
	{
		if (DawVariables.Owns(localId))
		{
			return ValueTask.FromResult(_daw.Read(localId));
		}

		if (DeviceActions.OwnsVariable(localId))
		{
			return ValueTask.FromResult(_deviceActions.Read(_device.Device, localId));
		}

		var spec = VariableSpecs.FirstOrDefault(spec => string.Equals(spec.Id, localId, StringComparison.Ordinal));
		return ValueTask.FromResult(spec.Read?.Invoke(_router) is { } value ? VariableReading.Of(value) : VariableReading.Unavailable);
	}

	public ValueTask<VariableWriteResult> SetValueAsync(string localId, object? value, CancellationToken cancellationToken = default) =>
		DawVariables.Owns(localId) ? ValueTask.FromResult(_daw.Write(localId, value))
		: DeviceActions.OwnsVariable(localId) ? _deviceActions.WriteAsync(_device.Device, localId, value, cancellationToken)
		: ValueTask.FromResult(VariableWriteResult.NotWritable());

	public Task<IReadOnlyList<IntegrationIssue>> GetIssuesAsync(CancellationToken cancellationToken = default)
	{
		IReadOnlyList<IntegrationIssue> issues =
		[
			.. _router.Status.Problems
				// Output setup problems are shown on the configuration page, not as notifications.
				.Where(problem => problem.Kind is not (ProblemKind.InputPartialMatch
					or ProblemKind.OutputNotConfigured or ProblemKind.VirtualOutputUnsupported or ProblemKind.OutputMissing))
				.Select(problem => new IntegrationIssue
				{
					Id = problem.Id,
					Title = IssueText.Title(problem),
					Description = IssueText.Description(problem),
					Severity = problem.Severity switch
					{
						ProblemSeverity.Error => IntegrationIssueSeverity.Error,
						ProblemSeverity.Warning => IntegrationIssueSeverity.Warning,
						_ => IntegrationIssueSeverity.Info,
					},
					ActionLabel = Strings.Issues.Configure(),
				}),
		];

		return Task.FromResult(issues);
	}

	public Task<IssueResolution> ResolveIssueAsync(string issueId, CancellationToken cancellationToken = default) =>
		Task.FromResult(IssueResolution.Ok(followUp: IssueResolutionFollowUp.StartConfigFlow));

	private static async Task<RouterConfig> ReadConfigAsync(IIntegrationContext context)
	{
		var entries = await context.Config.GetEntriesAsync().ConfigureAwait(false);
		var entry = entries.FirstOrDefault(entry => string.Equals(entry.Title, RouterConfig.Keys.EntryTitle, StringComparison.Ordinal))
			?? (entries.Count > 0 ? entries[0] : null);
		if (entry is null)
		{
			return RouterConfig.Default;
		}

		var values = new Dictionary<string, string?>(StringComparer.Ordinal);
		foreach (var key in RouterConfig.Keys.All)
		{
			values[key] = await context.Config.GetStringAsync(entry.Id, key).ConfigureAwait(false);
		}

		return RouterConfig.FromStrings(key => values.GetValueOrDefault(key));
	}

	private Task SaveEnabledAsync(bool enabled) =>
		_context?.Storage.WriteAsync(EnabledStorageKey, enabled.ToString(CultureInfo.InvariantCulture)) ?? Task.CompletedTask;

	// The power key
	private Task TogglePowerAsync(CancellationToken cancellationToken) => SetPowerAsync(_port.State == DevicePortState.Off);

	private Task ToggleMcuPowerAsync(CancellationToken cancellationToken) => SetMcuPowerAsync(_mcuPort.State == DevicePortState.Off);

	// The MCU's port name is fixed.
	private async Task SetMcuPowerAsync(bool on)
	{
		if (!on)
		{
			await _mcuPort.SwitchOffAsync().ConfigureAwait(false);
			return;
		}

		var result = await _mcuPort.SwitchOnAsync(McuSurface.PortName, [.. RouterPortName(), _device.Device.Name]).ConfigureAwait(false);
		if (result.Failure != DevicePowerFailure.None)
		{
			await NotifyAsync(Strings.Mcu.PowerFailed(), result.Failure switch
			{
				DevicePowerFailure.Unsupported => OperatingSystem.IsWindows() ? Strings.Device.NoMidiServices() : Strings.Device.Unsupported(),
				DevicePowerFailure.NameTaken => Strings.Mcu.NameTaken(McuSurface.PortName),
				_ => LocalizedText.FromLiteral(result.Error ?? string.Empty),
			}).ConfigureAwait(false);
		}
	}

	private static double FaderDelay() =>
		double.TryParse(Environment.GetEnvironmentVariable(FaderDelayVariable), NumberStyles.Float, CultureInfo.InvariantCulture, out var delay)
		&& delay >= 0
			? delay
			: FaderStream.DefaultDelayMs;

	private string[] RouterPortName() => _router.Config.OutputName is { Length: > 0 } routerPort ? [routerPort] : [];

	private async Task SetPowerAsync(bool on)
	{
		if (on)
		{
			var result = await _port.SwitchOnAsync(_device.Device.Name, [.. RouterPortName(), McuSurface.PortName]).ConfigureAwait(false);
			if (result.Failure != DevicePowerFailure.None)
			{
				await NotifyAsync(Strings.Device.PowerFailed(), result.Failure switch
				{
					DevicePowerFailure.Unsupported => OperatingSystem.IsWindows() ? Strings.Device.NoMidiServices() : Strings.Device.Unsupported(),
					DevicePowerFailure.NameTaken => Strings.Device.NameTaken(_device.Device.Name),
					_ => LocalizedText.FromLiteral(result.Error ?? string.Empty),
				}).ConfigureAwait(false);
			}
		}
		else
		{
			// Touch off while the port can still send it.
			_deviceActions.Pads.ReleaseAll();
			await _port.SwitchOffAsync().ConfigureAwait(false);
		}
/* 
		if (_context is { } context)
		{
			try
			{
				await context.Storage.WriteAsync(PowerStorageKey, (_port.State != DevicePortState.Off).ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				_logger.Warning(ex, "The virtual device's power state could not be saved.");
			}
		} */
	}

	private void OfferPowerOn() => OfferPowerOn(Strings.Device.OffMessage());

	private void OfferPowerOn(LocalizedText message)
	{
		if (_context?.NotificationService is not { } notifications || Interlocked.Exchange(ref _offeringPower, 1) != 0)
		{
			return;
		}

		_ = Task.Run(async () =>
		{
			try
			{
				var result = await notifications.ShowForResultAsync(new NotificationOptions
				{
					Title = Strings.Device.Off(),
					Message = message,
					Severity = NotificationSeverity.Warning,
					Popup = NotificationPopup.Toast,
					Duration = PowerOfferDuration,
					Actions = [new NotificationAction { Id = PowerOnActionId, Label = Strings.Device.TurnOn(), Style = NotificationActionStyle.Primary }],
				}).ConfigureAwait(false);

				if (result.ActionId == PowerOnActionId && _port.State == DevicePortState.Off)
				{
					await SetPowerAsync(true).ConfigureAwait(false);
				}
			}
			catch (Exception ex)
			{
				_logger.Debug(ex, "The offer to switch the Virtual Device on failed.");
			}
			finally
			{
				Volatile.Write(ref _offeringPower, 0);
			}
		});
	}

	// Toasts are best effort.
	private async Task NotifyAsync(LocalizedText title, LocalizedText message)
	{
		if (_context?.NotificationService is not { } notifications)
		{
			return;
		}

		try
		{
			await notifications.ShowAsync(new NotificationOptions { Title = title, Message = message, Severity = NotificationSeverity.Warning }).ConfigureAwait(false);
		}
		catch (NotificationException)
		{
		}
	}

	// A renamed device that is on moves its ports to the new name, as soon as typing pauses.
	private void RenamePorts()
	{
		if (_port.State != DevicePortState.On || _port.Name == _device.Device.Name)
		{
			return;
		}

		var rename = new CancellationTokenSource();
		Interlocked.Exchange(ref _rename, rename)?.Cancel();
		_ = Task.Run(async () =>
		{
			try
			{
				await Task.Delay(RenameDelay, rename.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return;
			}

			if (_port.State == DevicePortState.On && _port.Name != _device.Device.Name)
			{
				await SetPowerAsync(true).ConfigureAwait(false);
			}
		});
	}

	private void ApplyBindings()
	{
		if (_context is not { } context)
		{
			return;
		}

		var subscriber = BindingReader.Read(context.Events.GetBindings(), op =>
		{
			lock (_warnedOperators)
			{
				if (_warnedOperators.Add(op))
				{
					_logger.Warning("Unrecognized operator '{Operator}'.", op);
				}
			}
		});

		_router.SetSubscriber(subscriber);
	}

	private void OnStateChanged() => ScheduleRefresh();

	private async Task<MixerArt?> RegisterMixerArtAsync(IIntegrationContext context)
	{
		try
		{
			async Task<MacroDeck.Ui.Model.Resources.UiResource> Register(string file, string mediaType) =>
				await context.UiResources.RegisterAsync(
					"mixer-" + Path.GetFileNameWithoutExtension(file),
					await File.ReadAllBytesAsync(Path.Combine(MixerArt.Folder, file)).ConfigureAwait(false),
					mediaType).ConfigureAwait(false);

			return new MixerArt(
				await Register("brushed-metal.jpg", "image/jpeg").ConfigureAwait(false),
				await Register("xy-dot.png", "image/png").ConfigureAwait(false));
		}
		catch (Exception ex) when (ex is UiResourceException or IOException or UnauthorizedAccessException)
		{
			_logger.Warning(ex, "Mixer images unavailable; the mixer draws plain shapes.");
			return null;
		}
	}

	private void OnDeviceChanged()
	{
		RenamePorts();
		RefreshActions();
		_variables = [.. RouterVariables, .. DeviceActions.Variables(_device.Device)];
		if (_context is { } context)
		{
			_ = NotifyDeclarationsAsync(context);
		}
	}

	// Show action only if Virtual Midi Device available
	private void RefreshActions()
	{
		var configured = _device.Device.Elements.Count > 0 || _daw.InUse;
		lock (_actionsLock)
		{
			if (configured == _actions.Contains(_powerAction))
			{
				return;
			}

			_actions = configured ? [.. _staticActions, _powerAction] : _staticActions;
		}

		_catalogNotifier.CatalogChanged("actions", reason: configured ? "Virtual device configured" : "Virtual device emptied");
	}

	private async Task NotifyDeclarationsAsync(IIntegrationContext context)
	{
		try
		{
			await context.Variables.NotifyDeclarationsChangedAsync().ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			_logger.Debug(ex, "The slider variables failed to update.");
		}
	}

	private void OnSliderMoved(string variableId, int value) => RefreshDeviceVariable(variableId);

	// DAW variables changed and the host attached no push sink: have it read them again.
	private Task RefreshVariablesAsync(IReadOnlyCollection<string> localIds) =>
		_context?.Variables.RequestDefinitionRefreshAsync(localIds) ?? Task.CompletedTask;

	// A device variable changed: have the host read it again, once per burst of changes.
	private void RefreshDeviceVariable(string variableId)
	{
		lock (_sliderRefreshLock)
		{
			if (!_movedSliders.Add(variableId) || _movedSliders.Count > 1)
			{
				return;
			}
		}

		_ = Task.Run(async () =>
		{
			await Task.Delay(StateDebounce).ConfigureAwait(false);
			string[] moved;
			lock (_sliderRefreshLock)
			{
				moved = [.. _movedSliders];
				_movedSliders.Clear();
			}

			if (_context is { } context)
			{
				try
				{
					await context.Variables.RequestDefinitionRefreshAsync(moved).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					_logger.Debug(ex, "The slider variables failed to refresh.");
				}
			}
		});
	}

	private void OnStatusChanged()
	{
		_catalogNotifier.CatalogChanged("issues", reason: "Router status changed");
		ScheduleRefresh();
	}

	private void ScheduleRefresh()
	{
		lock (_refreshLock)
		{
			if (_refreshScheduled)
			{
				return;
			}

			_refreshScheduled = true;
		}

		_ = Task.Run(async () =>
		{
			await Task.Delay(StateDebounce).ConfigureAwait(false);
			lock (_refreshLock)
			{
				_refreshScheduled = false;
			}

			await RefreshHostState(issuesChanged: false).ConfigureAwait(false);
		});
	}

	private async Task RefreshHostState(bool issuesChanged)
	{
		if (_context is not { } context)
		{
			return;
		}

		try
		{
			if (issuesChanged)
			{
				_catalogNotifier.CatalogChanged("issues", reason: "Router initialized");
			}

			try
			{
				await context.Variables.RequestDefinitionRefreshAsync(VariableIds).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				await context.Variables.RequestRefreshAsync().ConfigureAwait(false);
			}

			await context.Messages.PublishAsync(
				PluginApi.StateChangedTopic,
				JsonSerializer.SerializeToElement(RouterState.From(_router), PluginApi.Json)).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			_logger.Debug(ex, "The router state failed.");
		}
	}

	private sealed class ClaimSink(PluginIntegration owner) : IClaimSink
	{
		public async ValueTask DeliverAsync(ClaimedMessage message, IReadOnlyList<Subscriber> recipients)
		{
			if (owner._context is not { } context)
			{
				return;
			}

			JsonElement? delivered = null;
			HashSet<string>? topics = null;
			foreach (var recipient in recipients)
			{
				if (recipient.Topic is null)
				{
					context.Events.Publish(RouterEvents.EventId(message.Kind), RouterEvents.Payload(message));
					continue;
				}

				if (!(topics ??= new HashSet<string>(StringComparer.Ordinal)).Add(recipient.Topic))
				{
					continue;
				}

				delivered ??= JsonSerializer.SerializeToElement(
					new DeliveredMessage(
						message.Device,
						message.Kind switch
						{
							MidiKinds.NoteOn => "note-on",
							MidiKinds.NoteOff => "note-off",
							MidiKinds.ProgramChange => "program-change",
							_ => "cc",
						},
						message.Channel,
						message.Number,
						message.Value),
					PluginApi.Json);

				try
				{
					await context.Messages.PublishAsync(recipient.Topic, delivered).ConfigureAwait(false);
				}
				catch (Exception)
				{
					// Rate-limited or disconnected
				}
			}
		}
	}
}
