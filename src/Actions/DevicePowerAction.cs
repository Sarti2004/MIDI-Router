using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MIDIRouter.Deck;

namespace MIDIRouter.Actions;

internal sealed class DevicePowerAction(DevicePort port, Func<bool, Task> setPower) :
	IActionDefinition,
	IStateProviderActionDefinition
{
	private const string SwitchParameter = "switch";
	private const string SwitchToggle = "toggle";
	private const string SwitchOn = "on";
	private const string SwitchOff = "off";

	private static readonly IReadOnlyList<ActionStateDefinition> States =
	[
		new(SwitchOn, Strings.Actions.DevicePower.StateOn())
		{
			DefaultAppearance = new ActionStateAppearance { BackgroundColor = "#2E7D32" },
		},
		new(SwitchOff, Strings.Actions.DevicePower.StateOff()),
	];

	internal DevicePort Port { get; } = port;

	internal Func<bool, Task> SetPower { get; } = setPower;

	public string Id => "device-on-off";

	public LocalizedText Name => Strings.Actions.DevicePower.Name();

	public LocalizedText Description => Strings.Actions.DevicePower.Description();

	public IReadOnlyList<ActionParameter> Parameters { get; } =
	[
		ActionParameter.Choice(
			SwitchParameter,
			options:
			[
				new ActionParameterOption { Value = SwitchToggle, Label = Strings.Actions.Routing.Switch.Toggle() },
				new ActionParameterOption { Value = SwitchOn, Label = Strings.Actions.Routing.Switch.On() },
				new ActionParameterOption { Value = SwitchOff, Label = Strings.Actions.Routing.Switch.Off() },
			],
			label: Strings.Actions.Routing.Switch.Label(),
			description: Strings.Actions.Routing.Switch.Description(),
			defaultValue: SwitchToggle),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.Windows | MacroDeckPlatform.MacOs | MacroDeckPlatform.Linux;

	public TimeSpan StatePollInterval => TimeSpan.FromSeconds(2);

	// starts with on, pressing btn again switches it off.
	private bool IsOn => Port.State != DevicePortState.Off;

	public Task<ActionStateSnapshot?> GetActionStateAsync(IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken) =>
		Task.FromResult<ActionStateSnapshot?>(new(States, IsOn ? SwitchOn : SwitchOff));

	public IActionExecutor CreateExecutor() => new Executor(this);

	private sealed class Executor(DevicePowerAction action) : IActionExecutor
	{
		public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
		{
			var requested = context.Parameters.TryGetValue(SwitchParameter, out var value) ? value?.ToString() : null;
			var on = requested switch
			{
				SwitchOn => true,
				SwitchOff => false,
				_ => !action.IsOn,
			};

			// it takes some time to create ports
			await Task.Run(() => action.SetPower(on), context.CancellationToken).ConfigureAwait(false);

			if (on && !action.IsOn)
			{
				return ActionResult.Failed("power-failed", Strings.Device.PowerFailed());
			}

			return ActionResult.Success(action.IsOn ? SwitchOn : SwitchOff);
		}
	}
}
