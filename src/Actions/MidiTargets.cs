using System.Globalization;
using MacroDeck.Sdk.Actions;
using MIDIRouter.Deck;
using MIDIRouter.Routing;

namespace MIDIRouter.Actions;

// Send actions to: the router port, or virtual device port.
internal sealed class MidiTargets(MidiRouter router, DevicePort device, Action offerPowerOn)
{
	public const string PortParameter = "port";
	public const string RouterPort = "router";
	public const string DevicePortValue = "device";

	public static IReadOnlyList<ActionParameter> WithPort(IReadOnlyList<ActionParameter> parameters) =>
		DevicePort.CanOpen ? [.. parameters, PortChoice()] : parameters;

	public static ActionResult DeviceOff() => ActionResult.Failed("device-off", Strings.Device.SendWhileOff());

	public Task<IMidiOut?> ResolveAsync<T>(IReadOnlyDictionary<string, T> parameters)
	{
		var port = parameters.TryGetValue(PortParameter, out var value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
		if (port != DevicePortValue || !DevicePort.CanOpen)
		{
			return Task.FromResult<IMidiOut?>(router);
		}

		if (device.State == DevicePortState.On)
		{
			return Task.FromResult<IMidiOut?>(device);
		}

		offerPowerOn();
		return Task.FromResult<IMidiOut?>(null);
	}

	private static ActionParameter PortChoice() =>
		ActionParameter.Choice(
			PortParameter,
			options:
			[
				new ActionParameterOption { Value = RouterPort, Label = Strings.Actions.Port.Router() },
				new ActionParameterOption { Value = DevicePortValue, Label = Strings.Actions.Port.Device() },
			],
			label: Strings.Actions.Port.Label(),
			description: Strings.Actions.Port.Description(),
			defaultValue: RouterPort);
}
