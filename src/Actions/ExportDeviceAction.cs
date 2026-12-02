using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Notifications;
using MIDIRouter.Deck;

namespace MIDIRouter.Actions;

internal sealed class ExportDeviceAction(DeviceStore store, Func<INotificationService?> notifications, Func<Task> switchOn, DeckExportTarget target)
	: IActionDefinition
{
	internal DeviceStore Store { get; } = store;

	internal Func<INotificationService?> Notifications { get; } = notifications;

	// The DAW finds the script by the device's ports, so they must be up
	internal Func<Task> SwitchOn { get; } = switchOn;

	internal DeckExportTarget Target { get; } = target;

	public string Id => Target == DeckExportTarget.Ableton ? "export-ableton" : "export-cubase";

	public LocalizedText Name => Target == DeckExportTarget.Ableton ? Strings.Actions.ExportAbleton.Name() : Strings.Actions.ExportCubase.Name();

	public LocalizedText Description =>
		Target == DeckExportTarget.Ableton ? Strings.Actions.ExportAbleton.Description() : Strings.Actions.ExportCubase.Description();

	public IReadOnlyList<ActionParameter> Parameters { get; } = [];

	public MacroDeckPlatform Platforms => MacroDeckPlatform.Windows | MacroDeckPlatform.MacOs;

	public IActionExecutor CreateExecutor() => new Executor(this);

	private sealed class Executor(ExportDeviceAction action) : IActionExecutor
	{
		public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
		{
			if (action.Store.Device.Elements.Count == 0)
			{
				var empty = Strings.Actions.Export.NoElements();
				await NotifyAsync(empty, Strings.Actions.Export.NoElementsDetail(), NotificationSeverity.Warning).ConfigureAwait(false);
				return ActionResult.Failed("no-elements", empty);
			}

			DeckExportResult result;
			try
			{
				result = await DeckExport.ExportAsync(action.Store.Device, action.Target, context.CancellationToken).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				var failed = Strings.Actions.Export.Failed();
				await NotifyAsync(failed, LocalizedText.FromLiteral(ex.Message), NotificationSeverity.Error).ConfigureAwait(false);
				return ActionResult.Failed("write-failed", failed);
			}

			var (title, detail) = (action.Target, result.FallbackFolder) switch
			{
				(DeckExportTarget.Ableton, { } fallback) => (Strings.Actions.ExportAbleton.ExportedToFolder(), Strings.Actions.ExportAbleton.ExportedToFolderDetail(fallback)),
				(DeckExportTarget.Ableton, null) => (Strings.Actions.ExportAbleton.Exported(), Strings.Actions.ExportAbleton.ExportedDetail()),
				(_, { } fallback) => (Strings.Actions.ExportCubase.ExportedToFolder(), Strings.Actions.ExportCubase.ExportedToFolderDetail(fallback)),
				_ => (Strings.Actions.ExportCubase.Exported(result.Apps), Strings.Actions.ExportCubase.ExportedDetail()),
			};
			await NotifyAsync(title, detail, NotificationSeverity.Success).ConfigureAwait(false);
			await action.SwitchOn().ConfigureAwait(false);

			return ActionResult.Success();
		}

		private async Task NotifyAsync(LocalizedText title, LocalizedText? message, NotificationSeverity severity)
		{
			if (action.Notifications() is not { } service)
			{
				return;
			}

			try
			{
				await service.ShowAsync(new NotificationOptions { Title = title, Message = message, Severity = severity }).ConfigureAwait(false);
			}
			catch (NotificationException)
			{
				// Notifications are best effort
			}
		}
	}
}
