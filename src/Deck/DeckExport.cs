namespace MIDIRouter.Deck;

internal enum DeckExportTarget
{
	Cubase,
	Ableton,
}

internal sealed record DeckExportResult(string Apps, string? FallbackFolder);

internal static class DeckExport
{
	public static Task<DeckExportResult> ExportAsync(VirtualDevice device, DeckExportTarget target, CancellationToken cancellationToken) =>
		target == DeckExportTarget.Ableton ? ExportAbletonAsync(device, cancellationToken) : ExportCubaseAsync(device, cancellationToken);

	private static string FallbackFolder(string name) => OperatingSystem.IsMacOS()
		? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "MIDI Router", name)
		: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MIDI Router", name);

	private static async Task<DeckExportResult> ExportCubaseAsync(VirtualDevice device, CancellationToken cancellationToken)
	{
		var targets = CubaseScript.DriverScriptFolders();
		var fallback = targets.Count == 0 ? FallbackFolder("Cubase export") : null;
		if (fallback is not null)
		{
			targets = [fallback];
		}

		var script = CubaseScript.Generate(device);
		foreach (var target in targets)
		{
			var path = Path.Combine(target, CubaseScript.RelativePath(device));
			RemoveOtherCubaseScripts(Path.Combine(target, CubaseScript.VendorFolder()), Path.GetDirectoryName(path)!);
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			await File.WriteAllTextAsync(path, script, cancellationToken).ConfigureAwait(false);
		}

		var apps = fallback is null
			? string.Join(", ", targets.Select(target => Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(target)))))
			: string.Empty;
		return new DeckExportResult(apps, fallback);
	}

	private static async Task<DeckExportResult> ExportAbletonAsync(VirtualDevice device, CancellationToken cancellationToken)
	{
		var remoteScripts = AbletonScript.RemoteScriptsFolder();
		var fallback = remoteScripts is null ? FallbackFolder("Ableton export") : null;
		var target = remoteScripts ?? fallback!;

		var folder = Path.Combine(target, AbletonScript.FolderName(device));
		RemoveOtherAbletonScripts(target, folder);
		Directory.CreateDirectory(folder);
		await File.WriteAllTextAsync(Path.Combine(folder, AbletonScript.FileName), AbletonScript.Generate(device), cancellationToken)
			.ConfigureAwait(false);

		return new DeckExportResult(fallback is null ? "Ableton Live" : string.Empty, fallback);
	}

	private static void RemoveOtherCubaseScripts(string vendorFolder, string keep)
	{
		if (!Directory.Exists(vendorFolder))
		{
			return;
		}

		foreach (var folder in Directory.GetDirectories(vendorFolder))
		{
			var files = Directory.GetFileSystemEntries(folder);
			if (!SameFolder(folder, keep)
				&& files.Length == 1
				&& Path.GetFileName(files[0]).Equals($"{DawScript.Vendor}_{Path.GetFileName(folder)}.js", StringComparison.OrdinalIgnoreCase))
			{
				Directory.Delete(folder, recursive: true);
			}
		}
	}

	private static void RemoveOtherAbletonScripts(string remoteScripts, string keep)
	{
		if (!Directory.Exists(remoteScripts))
		{
			return;
		}

		foreach (var folder in Directory.GetDirectories(remoteScripts))
		{
			if (!SameFolder(folder, keep) && AbletonScript.IsGenerated(folder))
			{
				Directory.Delete(folder, recursive: true);
			}
		}
	}

	private static bool SameFolder(string folder, string other) =>
		string.Equals(Path.GetFullPath(folder), Path.GetFullPath(other), StringComparison.OrdinalIgnoreCase);
}
