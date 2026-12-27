using LANCommander.Epic.Api;
using LANCommander.Epic.Download;
using LANCommander.Epic.Manifests;
using LANCommander.Epic.Library;
using LANCommander.Epic.Packaging;
using LANCommander.Plugins.Epic.Api;
using LANCommander.Plugins.Epic.Storage;
using LANCommander.SDK.Enums;
using LANCommander.Server.Plugins;
using Microsoft.Extensions.Logging;

namespace LANCommander.Plugins.Epic.Jobs;

/// <summary>Runs one import from start to finish.</summary>
public interface IEpicImportExecutor
{
    Task<EpicImportOutcome> ExecuteAsync(EpicImportJobSnapshot job, IEpicImportReporter reporter, CancellationToken cancellationToken);
}

/// <summary>
/// Imports a game from Epic: finds the live build, reads its manifest, decides what the package
/// holds, downloads those files (each chunk and file checked against its SHA-1), writes the
/// package and hands it to the server.
/// </summary>
/// <remarks>
/// Each import works in its own folder under the work directory, named after the game, so a
/// failed or cancelled import that is retried keeps the files it already has. The folder goes
/// once the import succeeds, unless the settings keep work files.
/// </remarks>
public sealed class EpicImportExecutor(
    EpicLauncherClient api,
    EpicDownloader downloader,
    EpicSessionManager sessions,
    EpicLibraryCache library,
    EpicSettingsStore settings,
    EpicImportMapStore imports,
    EpicTestMarkStore tested,
    IPackageImporter importer,
    IRedistributableProvider redistributables,
    IGameProvider games,
    ILogger<EpicImportExecutor> logger) : IEpicImportExecutor
{
    public const string Author = "LANCommander.Plugins.Epic";

    public async Task<EpicImportOutcome> ExecuteAsync(
        EpicImportJobSnapshot job,
        IEpicImportReporter reporter,
        CancellationToken cancellationToken)
    {
        var options = settings.Current;
        var work = Path.Combine(settings.WorkDirectory, SafeName(job.AppName));
        var files = Path.Combine(work, "game");
        var chunks = Path.Combine(work, "chunks");
        var package = Path.Combine(work, "package.lcx");
        var succeeded = false;

        try
        {
            // Resolve: where the live build is, and what it holds.
            reporter.Progress(0, 0, "Finding the build");

            var location = await sessions.CallAsync(
                job.AccountId,
                c => api.GetManifestLocationAsync(c, job.Namespace, job.CatalogItemId, job.AppName, cancellationToken: cancellationToken),
                cancellationToken);

            reporter.Progress(0, 0, "Reading the manifest");

            var build = await api.DownloadManifestAsync(location, cancellationToken);
            var version = build.Manifest.BuildVersion;

            reporter.Version(version);

            var game = await GameAsync(job, version, cancellationToken);
            var (runtimePack, links) = await RedistributablesAsync(options, reporter, cancellationToken);
            var previous = imports.Get(job.AppName);
            var baseGameId = game.IsDlc ? BaseGame(game, reporter) : null;

            var packageOptions = new PackageOptions
            {
                RuntimePackLinked = runtimePack,
                GameId = previous?.GameId,
                BaseGameId = baseGameId,
                Author = Author,
                Compression = options.Compression,
                Platform = options.Platform,
                ReportFileName = options.ReportLocation == EpicReportLocation.Notes ? null : PackageOptions.DefaultReportFileName,
                ReportInNotes = options.ReportLocation != EpicReportLocation.File,
                Notes = options.ReportLocation == EpicReportLocation.File ? await ExistingNotesAsync(previous?.GameId, cancellationToken) : null,
                Redistributables = links,
            };

            var plan = PackagePlanner.Plan(game, build.Manifest, packageOptions);
            var warnings = Warnings(game, plan).ToList();

            if (tested.Get(job.AppName) is { } mark)
                warnings.Insert(0, "You marked this game as not DRM-free after testing it" + (mark.Note is null ? "." : $": {mark.Note}"));

            foreach (var warning in warnings)
                reporter.Warning(warning);

            // Download what the package holds; files already in place are only checked.
            reporter.Stage(EpicImportStage.Downloading, $"{plan.Files.Count:N0} files");

            await downloader.DownloadAsync(
                build,
                plan.Files,
                files,
                new EpicDownloadOptions { Parallelism = options.DownloadParallelism, ChunkDirectory = chunks },
                new SynchronousProgress<EpicDownloadProgress>(progress =>
                    reporter.Progress(progress.BytesDone, progress.BytesTotal, $"{progress.FilesDone:N0} of {progress.FilesTotal:N0} files")),
                cancellationToken);

            DeleteDirectory(chunks);

            // Package
            reporter.Stage(EpicImportStage.Packaging, "Building package");

            var result = await EpicPackageBuilder.BuildAsync(
                game, build.Manifest, plan, files, package, packageOptions,
                new SynchronousProgress<PackagingProgress>(progress =>
                    reporter.Progress(progress.BytesDone, progress.BytesTotal, $"{progress.FilesDone:N0} of {progress.FilesTotal:N0} files")),
                cancellationToken);

            // The files are in the package now; free the space before the server copies it.
            if (!options.KeepWorkFiles)
                DeleteDirectory(files);

            // Import
            reporter.Stage(EpicImportStage.Importing, "Importing into LANCommander");

            var gameId = (await importer.ImportFileAsync(package, job.StorageLocationId, ManifestType.Game, cancellationToken)).RecordId;

            imports.Record(new EpicImportRecord
            {
                AppName = job.AppName,
                CatalogItemId = game.CatalogItemId,
                GameId = gameId,
                Title = result.Game.Title,
                Version = version,
                ImportedOn = DateTimeOffset.UtcNow,
            });

            succeeded = true;

            return new EpicImportOutcome(gameId, version, warnings);
        }
        finally
        {
            // A failed import keeps its downloaded files, so a retry resumes; a finished one tidies up.
            if (!options.KeepWorkFiles)
            {
                try
                {
                    if (succeeded)
                        DeleteDirectory(work);
                    else if (File.Exists(package))
                        File.Delete(package);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("Could not clean up {Directory}: {Message}", work, exception.Message);
                }
            }
        }
    }

    /// <summary>The game as the library read it; from the catalog when the library isn't kept any more.</summary>
    private async Task<EpicGame> GameAsync(EpicImportJobSnapshot job, string version, CancellationToken cancellationToken)
    {
        if (library.Find(job.AppName)?.Game is { } known)
            return known;

        var asset = new EpicAsset(job.AppName, job.Namespace, job.CatalogItemId, version);
        var catalog = await sessions.CallAsync(
            job.AccountId,
            c => api.GetCatalogItemAsync(c, job.Namespace, job.CatalogItemId, cancellationToken: cancellationToken),
            cancellationToken);

        return catalog is null
            ? new EpicGame { AppName = job.AppName, Title = job.Title, Namespace = job.Namespace, CatalogItemId = job.CatalogItemId, BuildVersion = version }
            : EpicGame.FromCatalog(catalog, asset, job.AppName);
    }

    /// <summary>The LANCommander game a DLC belongs to, if that game was imported from Epic.</summary>
    private Guid? BaseGame(EpicGame dlc, IEpicImportReporter reporter)
    {
        var record = imports.GetAll().Values.FirstOrDefault(record => record.CatalogItemId == dlc.MainGameItemId);

        if (record is not null)
            return record.GameId;

        var title = library.FindByCatalogItem(dlc.MainGameItemId)?.Title;

        reporter.Warning(title is null
            ? "The game this DLC belongs to has not been imported from Epic, so it was imported on its own. Import the game and then the DLC again to link them."
            : $"{title} has not been imported yet, so the DLC was imported on its own. Import {title} and then the DLC again to link them.");

        return null;
    }

    /// <summary>What may stop the game working once imported.</summary>
    private static IEnumerable<string> Warnings(EpicGame game, PackagePlan plan)
    {
        foreach (var flag in plan.Flags)
            yield return "May need the Epic launcher: " + PackagePlanner.Describe(flag, game);

        if (plan.Prerequisite == PrerequisiteKind.ThirdPartyLauncher)
            yield return "The prerequisite is another store's launcher; it was not set to run.";
    }

    /// <summary>
    /// The Runtime Pack and the other redistributables the settings ask for, dropping any removed
    /// from the server since they were chosen.
    /// </summary>
    private async Task<(bool RuntimePack, IReadOnlyList<RedistributableLink> Links)> RedistributablesAsync(
        EpicPluginSettings options, IEpicImportReporter reporter, CancellationToken cancellationToken)
    {
        var wanted = options.Redistributables.ToList();

        if (options.RuntimePackId is { } pack)
            wanted.Insert(0, pack);

        if (wanted.Count == 0)
            return (false, []);

        var available = await redistributables.GetAsync(cancellationToken);
        var links = available
            .Where(redistributable => wanted.Contains(redistributable.Id))
            .Select(redistributable => new RedistributableLink(redistributable.Id, redistributable.Name))
            .ToList();

        var runtimePack = options.RuntimePackId is { } id && links.Any(link => link.Id == id);

        if (options.RuntimePackId is not null && !runtimePack)
            reporter.Warning("The Runtime Pack chosen in the settings is no longer on the server, so the game's own runtime installers were kept.");

        var missing = wanted.Count - links.Count - (options.RuntimePackId is not null && !runtimePack ? 1 : 0);

        if (missing > 0)
            reporter.Warning(missing == 1
                ? "1 redistributable chosen in the settings is no longer on the server and was not linked."
                : $"{missing} redistributables chosen in the settings are no longer on the server and were not linked.");

        return (runtimePack, links);
    }

    /// <summary>
    /// The notes of the game an update replaces. Importing writes every field of the game, so
    /// without them an update would empty the notes when the report goes to a file instead.
    /// </summary>
    private async Task<string?> ExistingNotesAsync(Guid? gameId, CancellationToken cancellationToken)
    {
        if (gameId is not { } id || id == Guid.Empty)
            return null;

        try
        {
            return (await games.GetAsync(id, cancellationToken))?.Notes;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not read the notes of game {GameId}; the update leaves them empty", id);
            return null;
        }
    }

    private static string SafeName(string appName) =>
        string.Concat(appName.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ':' ? '_' : c));

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
}

/// <summary>Reports on the calling thread, in order.</summary>
internal sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
