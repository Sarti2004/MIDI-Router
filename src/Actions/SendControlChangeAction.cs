using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;

namespace MIDIRouter.Actions;

internal sealed class SendControlChangeAction(MidiTargets targets) : IDynamicOptionsActionDefinition
{
	private const string ChannelParameter = "channel";
	private const string ControllerParameter = "controller";
	private const string ValueParameter = "value";

	// Lazy:
	private readonly Lazy<IReadOnlyList<ActionParameter>> _parameters = new(() => MidiTargets.WithPort(BaseParameters));

	internal MidiTargets Targets { get; } = targets;

	public string Id => "send-cc";

	public LocalizedText Name => Strings.Actions.SendCc.Name();

	public LocalizedText Description => Strings.Actions.SendCc.Description();

	public IReadOnlyList<ActionParameter> Parameters => _parameters.Value;

	private static IReadOnlyList<ActionParameter> BaseParameters =>
	[
		ActionParameter.Number(
			ChannelParameter,
			label: Strings.Actions.SendCc.Channel(),
			min: 1,
			max: 16,
			step: 1,
			defaultValue: 1),
		ActionParameter.Number(
			ControllerParameter,
			label: Strings.Actions.SendCc.Controller(),
			min: 0,
			max: 127,
			step: 1,
			defaultValue: 7),
		ActionParameter.Number(
			ValueParameter,
			label: Strings.Actions.SendCc.Value(),
			min: 0,
			max: 127,
			step: 1,
			defaultValue: 127),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.Windows | MacroDeckPlatform.MacOs | MacroDeckPlatform.Linux;

	public IActionExecutor CreateExecutor() => new Executor(this);

	public Task<DynamicOptionsResult> GetDynamicOptionsAsync(DynamicOptionsContext context, CancellationToken cancellationToken) =>
		Targets.GetOptionsAsync(context, cancellationToken);

	private sealed class Executor(SendControlChangeAction action) : IActionExecutor
	{
		public Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
		{
			using var target = action.Targets.Resolve(context.Parameters);
			if (target.Output is not { } output)
			{
				return Task.FromResult(target.Failure ?? MidiTargets.DeviceOff());
			}

			output.SendControlChange(
				ActionParameters.ReadNumber(context.Parameters, ChannelParameter, 1, 16, 1),
				ActionParameters.ReadNumber(context.Parameters, ControllerParameter, 0, 127, 7),
				ActionParameters.ReadNumber(context.Parameters, ValueParameter, 0, 127, 127));
			return Task.FromResult(ActionResult.Success());
		}
	}
}
