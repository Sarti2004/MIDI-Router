using System.Globalization;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;

namespace MIDIRouter.Actions;

internal sealed class SendSysExAction(MidiTargets targets) : IDynamicOptionsActionDefinition
{
	private const string MessageParameter = "message";

	// Hex text, about 20 KB of SysEx.
	private const int MaxTextLength = 65536;

	private const byte SysExStart = 0xF0;
	private const byte SysExEnd = 0xF7;

	private static readonly char[] Separators = [' ', '\t', '\r', '\n', ',', ';'];

	private readonly Lazy<IReadOnlyList<ActionParameter>> _parameters = new(() => MidiTargets.WithPort(BaseParameters));

	internal MidiTargets Targets { get; } = targets;

	public string Id => "send-sysex";

	public LocalizedText Name => Strings.Actions.SendSysEx.Name();

	public LocalizedText Description => Strings.Actions.SendSysEx.Description();

	public IReadOnlyList<ActionParameter> Parameters => _parameters.Value;

	private static IReadOnlyList<ActionParameter> BaseParameters =>
	[
		ActionParameter.MultilineText(
			MessageParameter,
			label: Strings.Actions.SendSysEx.Message.Label(),
			description: Strings.Actions.SendSysEx.Message.Description(),
			placeholder: Strings.Actions.SendSysEx.Message.Placeholder(),
			required: true,
			maxLength: MaxTextLength),
	];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.Windows | MacroDeckPlatform.MacOs | MacroDeckPlatform.Linux;

	public IActionExecutor CreateExecutor() => new Executor(this);

	public Task<DynamicOptionsResult> GetDynamicOptionsAsync(DynamicOptionsContext context, CancellationToken cancellationToken) =>
		Targets.GetOptionsAsync(context, cancellationToken);

	// Hex bytes as manuals print them: "F0 7E 7F 06 01 F7", "0xF0, 0x7E", "F0h 7Eh" or "F07E7F0601F7".
	internal static bool TryParse(string? text, out byte[] body, out LocalizedText error)
	{
		body = [];
		var bytes = new List<byte>();
		foreach (var raw in (text ?? string.Empty).Split(Separators, StringSplitOptions.RemoveEmptyEntries))
		{
			var token = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? raw[2..]
				: raw.Length > 1 && raw[^1] is 'h' or 'H' ? raw[..^1]
				: raw;

			if (token.Length is 0 || (token.Length > 2 && token.Length % 2 != 0))
			{
				error = Strings.Actions.SendSysEx.Errors.NotHex(raw);
				return false;
			}

			for (var i = 0; i < token.Length; i += 2)
			{
				var pair = token.Length - i == 1 ? token[i..] : token.Substring(i, 2);
				if (!byte.TryParse(pair, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
				{
					error = Strings.Actions.SendSysEx.Errors.NotHex(raw);
					return false;
				}

				bytes.Add(value);
			}
		}

		var start = bytes.Count > 0 && bytes[0] == SysExStart ? 1 : 0;
		var end = bytes.Count > start && bytes[^1] == SysExEnd ? bytes.Count - 1 : bytes.Count;
		if (end <= start)
		{
			error = Strings.Actions.SendSysEx.Errors.Empty();
			return false;
		}

		for (var i = start; i < end; i++)
		{
			if (bytes[i] > 0x7F)
			{
				error = Strings.Actions.SendSysEx.Errors.NotData(
					bytes[i].ToString("X2", CultureInfo.InvariantCulture),
					(i + 1).ToString(CultureInfo.InvariantCulture));
				return false;
			}
		}

		body = [.. bytes.GetRange(start, end - start)];
		error = default;
		return true;
	}

	private sealed class Executor(SendSysExAction action) : IActionExecutor
	{
		public Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
		{
			var text = context.Parameters.TryGetValue(MessageParameter, out var value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
			if (!TryParse(text, out var body, out var error))
			{
				return Task.FromResult(ActionResult.Failed("sysex-invalid", error));
			}

			using var target = action.Targets.Resolve(context.Parameters);
			if (target.Output is not { } output)
			{
				return Task.FromResult(target.Failure ?? MidiTargets.DeviceOff());
			}

			// With F0 and F7.
			if (body.Length + 2 > target.MaxSysExLength)
			{
				return Task.FromResult(ActionResult.Failed("sysex-too-long", Strings.Actions.SendSysEx.Errors.TooLong(
					(body.Length + 2).ToString(CultureInfo.InvariantCulture),
					target.MaxSysExLength.ToString(CultureInfo.InvariantCulture))));
			}

			output.SendSysEx(body);
			return Task.FromResult(ActionResult.Success());
		}
	}
}
