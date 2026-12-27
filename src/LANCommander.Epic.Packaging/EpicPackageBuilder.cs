using LANCommander.Epic.Library;
using LANCommander.Epic.Manifests;
using Sdk = LANCommander.SDK.Models.Manifest;

namespace LANCommander.Epic.Packaging;

/// <summary>A package written.</summary>
public sealed record PackageResult(string OutputPath, Sdk.Game Game, PackagePlan Plan);

/// <summary>Turns a downloaded Epic build into a LANCommander .lcx package.</summary>
public static class EpicPackageBuilder
{
    /// <summary>Writes the package for the files of <paramref name="plan"/>, found in <paramref name="filesDirectory"/>.</summary>
    public static async Task<PackageResult> BuildAsync(
        EpicGame game,
        EpicManifest manifest,
        PackagePlan plan,
        string filesDirectory,
        string outputPath,
        PackageOptions? options = null,
        IProgress<PackagingProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new PackageOptions();

        var root = Path.GetFullPath(filesDirectory);
        var files = new List<(string, string)>();

        foreach (var file in plan.Files)
        {
            var path = Path.Combine(root, file.Path);

            if (!File.Exists(path))
                throw new FileNotFoundException($"{file.Path} is missing from {root}.", path);

            files.Add((path, file.Path));
        }

        var result = GameManifestMapper.Map(game, manifest, options.Platform);

        if (options.GameId is { } id && id != Guid.Empty)
            result.Id = id;

        result.Notes = options.ReportInNotes ? plan.Report : options.Notes!;

        // A DLC goes into its game's folder, and the game starts it.
        if (game.IsDlc && options.BaseGameId is { } baseGameId && baseGameId != Guid.Empty)
        {
            result.BaseGameId = baseGameId;
            result.InstallTo = LANCommander.SDK.Enums.GameInstallLocation.BaseGameDirectory;
            result.Actions.Clear();
        }

        foreach (var redistributable in options.Redistributables)
            result.Redistributables.Add(new Sdk.Redistributable { Id = redistributable.Id, Name = redistributable.Name });

        var textFiles = new List<(string, string)>();

        if (!string.IsNullOrWhiteSpace(options.ReportFileName))
            textFiles.Add((ReportEntryName(options.ReportFileName, plan), plan.Report.ReplaceLineEndings("\r\n")));

        await LcxWriter.WriteAsync(outputPath, result, files, plan.Scripts, options.Author, progress, cancellationToken, options.Compression, textFiles);

        return new PackageResult(outputPath, result, plan);
    }

    /// <summary>The report's name in the archive; one the game itself uses gets a suffix.</summary>
    internal static string ReportEntryName(string name, PackagePlan plan)
    {
        var taken = plan.Files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!taken.Contains(name))
            return name;

        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);

        for (var n = 2; ; n++)
            if (!taken.Contains($"{stem} ({n}){extension}"))
                return $"{stem} ({n}){extension}";
    }
}
