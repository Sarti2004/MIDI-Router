using System.Globalization;
using MacroDeck.Localization;
using MacroDeck.Sdk.Actions;
using MIDIRouter.Deck;
using MIDIRouter.Routing;

namespace MIDIRouter.Actions;

internal readonly record struct MidiTarget(IMidiOut? Output, ActionResult? Failure, int MaxSysExLength = int.MaxValue, IDisposable? Lease = null) : IDisposable
{
	public void Dispose() => Lease?.Dispose();
}

// Send actions to: the router port, or virtual device port.
internal sealed class MidiTargets(MidiRouter router, DevicePort device, OutputPool outputs, Func<IEnumerable<string>> ownPorts, Action offerPowerOn)
{
	public const string PortParameter = "port";
	public const string RouterPort = "router";
	public const string DevicePortValue = "device";

	private const string OutputPrefix = "out:";

	public static IReadOnlyList<ActionParameter> WithPort(IReadOnlyList<ActionParameter> parameters) => [.. parameters, PortChoice()];

	public static ActionResult DeviceOff() => ActionResult.Failed("device-off", Strings.Device.SendWhileOff());

	public MidiTarget Resolve<T>(IReadOnlyDictionary<string, T> parameters)
	{
		var port = parameters.TryGetValue(PortParameter, out var value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
		if (port is not null && port.StartsWith(OutputPrefix, StringComparison.Ordinal))
		{
			return ResolveOutput(port[OutputPrefix.Length..]);
		}

		if (port != DevicePortValue || !DevicePort.CanOpen)
		{
			return RouterTarget();
		}

		if (device.State == DevicePortState.On)
		{
			// The device's raw ports (CoreMIDI, ALSA) drop longer SysEx.
			return new MidiTarget(device, null, MidiStreamParser.SysExMaxLength);
		}

		offerPowerOn();
		return new MidiTarget(null, DeviceOff());
	}

	public Task<DynamicOptionsResult> GetOptionsAsync(DynamicOptionsContext context, CancellationToken cancellationToken)
	{
		if (context.ParameterName != PortParameter)
		{
			return Task.FromResult(new DynamicOptionsResult { Options = [] });
		}

		var config = router.Config;
		var own = ownPorts().Where(name => name.Length > 0).ToList();
		var present = MidiRouter.GetOutputNames()
			.Where(name => !IsOwnPort(name, config, own))
			.Order(StringComparer.OrdinalIgnoreCase)
			.ToList();

		var options = new List<ActionParameterOption> { Option(RouterPort, Strings.Actions.Port.Router()) };
		if (DevicePort.CanOpen)
		{
			options.Add(Option(DevicePortValue, Strings.Actions.Port.Device()));
		}

		options.AddRange(present.Select(name => Option(OutputPrefix + name, LocalizedText.FromLiteral(name))));

		if (context.CurrentParameters.TryGetValue(PortParameter, out var current)
			&& Convert.ToString(current, CultureInfo.InvariantCulture) is { } saved
			&& saved.StartsWith(OutputPrefix, StringComparison.Ordinal)
			&& !present.Contains(saved[OutputPrefix.Length..], StringComparer.Ordinal))
		{
			options.Add(Option(saved, Strings.Actions.Port.NotConnected(saved[OutputPrefix.Length..])));
		}

		return Task.FromResult(new DynamicOptionsResult { Options = options });
	}

	private MidiTarget RouterTarget()
	{
		var limit = OperatingSystem.IsLinux() && router.Config.UsesVirtualOutput ? MidiStreamParser.SysExMaxLength : int.MaxValue;
		return new MidiTarget(router, null, limit);
	}

	private MidiTarget ResolveOutput(string name)
	{
		var config = router.Config;
		if (!config.UsesVirtualOutput && string.Equals(name, config.OutputDevice, StringComparison.Ordinal))
		{
			return RouterTarget();
		}

		var result = outputs.Acquire(name);
		return result.State switch
		{
			OutputState.Open => new MidiTarget(result.Lease, null, Lease: result.Lease),
			OutputState.Missing => new MidiTarget(null, ActionResult.Failed("output-missing", Strings.Actions.Port.Missing(name))),
			_ => new MidiTarget(null, ActionResult.Failed("output-failed", Strings.Actions.Port.Failed(name, result.Error ?? string.Empty))),
		};
	}

	private static bool IsOwnPort(string name, RouterConfig config, List<string> own) =>
		InputDevices.IsRouterOutput(name, config.OutputName)
		|| (OperatingSystem.IsWindows() && name.StartsWith(WindowsLoopback.RouterSidePrefix, StringComparison.Ordinal))
		|| own.Any(port => InputDevices.IsRouterOutput(name, port));

	private static ActionParameterOption Option(string value, LocalizedText label) => new() { Value = value, Label = label };

	private static ActionParameter PortChoice() =>
		ActionParameter.DynamicChoice(
			PortParameter,
			label: Strings.Actions.Port.Label(),
			description: Strings.Actions.Port.Description(),
			placeholder: Strings.Actions.Port.Router());
}
