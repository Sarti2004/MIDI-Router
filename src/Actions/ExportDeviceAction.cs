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

	public string Id => Target switch
	{
		DeckExportTarget.Ableton => "export-ableton",
		DeckExportTarget.Camelot => "export-camelot",
		DeckExportTarget.VirtualDj => "export-virtualdj",
		_ => "export-cubase",
	};

	public LocalizedText Name => Target switch
	{
		DeckExportTarget.Ableton => Strings.Actions.ExportAbleton.Name(),
		DeckExportTarget.Camelot => Strings.Actions.ExportCamelot.Name(),
		DeckExportTarget.VirtualDj => Strings.Actions.ExportVirtualDj.Name(),
		_ => Strings.Actions.ExportCubase.Name(),
	};

	public LocalizedText Description => Target switch
	{
		DeckExportTarget.Ableton => Strings.Actions.ExportAbleton.Description(),
		DeckExportTarget.Camelot => Strings.Actions.ExportCamelot.Description(),
		DeckExportTarget.VirtualDj => Strings.Actions.ExportVirtualDj.Description(),
		_ => Strings.Actions.ExportCubase.Description(),
	};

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

			var assigned = string.Join(", ", result.Assigned);
			var (title, detail) = (action.Target, result.FallbackFolder) switch
			{
				(DeckExportTarget.Camelot, { } fallback) => (Strings.Actions.ExportCamelot.ExportedToFolder(), Strings.Actions.ExportCamelot.ExportedToFolderDetail(fallback)),
				(DeckExportTarget.Camelot, null) => (Strings.Actions.ExportCamelot.Exported(), result.Assigned.Count == 0
					? Strings.Actions.ExportCamelot.ExportedEmptyDetail()
					: Strings.Actions.ExportCamelot.ExportedDetail(assigned)),
				(DeckExportTarget.VirtualDj, { } fallback) => (Strings.Actions.ExportVirtualDj.ExportedToFolder(), Strings.Actions.ExportVirtualDj.ExportedToFolderDetail(fallback)),
				(DeckExportTarget.VirtualDj, null) => (Strings.Actions.ExportVirtualDj.Exported(), Strings.Actions.ExportVirtualDj.ExportedDetail()),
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
