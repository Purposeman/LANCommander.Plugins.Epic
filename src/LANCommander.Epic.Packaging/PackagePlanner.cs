using System.IO.Compression;
using System.Text;
using LANCommander.Epic.Library;
using LANCommander.Epic.Manifests;
using LANCommander.SDK.Enums;

namespace LANCommander.Epic.Packaging;

/// <summary>A script for the package.</summary>
public sealed record PlannedScript(ScriptType Type, RuntimePlatform Platforms, bool RequiresAdmin, string Contents);

/// <summary>A redistributable on the server for the game to be linked to.</summary>
public sealed record RedistributableLink(Guid Id, string Name);

/// <summary>What the build's prerequisite installer is.</summary>
public enum PrerequisiteKind
{
    /// <summary>There is none.</summary>
    None,

    /// <summary>DirectX, Visual C++, .NET or Unreal's bundle of them: what a Runtime Pack installs.</summary>
    Runtime,

    /// <summary>Another store's launcher (Ubisoft Connect); not run.</summary>
    ThirdPartyLauncher,

    /// <summary>Something else, run by the game's scripts.</summary>
    Unknown,
}

/// <summary>How to package.</summary>
public sealed class PackageOptions
{
    /// <summary>A Runtime Pack is linked: runtime installers are left out of the archive and not run.</summary>
    public bool RuntimePackLinked { get; init; }

    /// <summary>The game to replace on the server, when updating.</summary>
    public Guid? GameId { get; init; }

    /// <summary>How hard the archive is compressed.</summary>
    public CompressionLevel Compression { get; init; } = CompressionLevel.Fastest;

    /// <summary>Recorded as the author of the package's records.</summary>
    public string Author { get; init; } = "LANCommander.Plugins.Epic";

    /// <summary>The server platform, matched by name.</summary>
    public string Platform { get; init; } = "Windows";

    /// <summary>The name the import report gets as a file at the root of the game's folder.</summary>
    public const string DefaultReportFileName = "Epic-import.txt";

    /// <summary>The import report as a file at the root of the game's folder; null leaves it out.</summary>
    public string? ReportFileName { get; init; } = DefaultReportFileName;

    /// <summary>The import report goes into the game's notes. When false, the notes are <see cref="Notes"/>.</summary>
    public bool ReportInNotes { get; init; }

    /// <summary>The game's notes when the report does not go there, such as the ones an update keeps.</summary>
    public string? Notes { get; init; }

    /// <summary>For a DLC: the LANCommander game it belongs to. It then installs into that game's folder.</summary>
    public Guid? BaseGameId { get; init; }

    /// <summary>Redistributables to link.</summary>
    public IReadOnlyList<RedistributableLink> Redistributables { get; init; } = [];
}

/// <summary>What goes into the package.</summary>
/// <param name="Files">The build's files to archive.</param>
/// <param name="Excluded">Files left out, with the reason.</param>
/// <param name="Prerequisite">What the build's prerequisite installer is.</param>
/// <param name="Scripts">Scripts to add.</param>
/// <param name="Flags">Why the game may not work once imported, from the catalog and its files.</param>
/// <param name="Report">A plain-text account of the import.</param>
public sealed record PackagePlan(
    IReadOnlyList<ManifestFile> Files,
    IReadOnlyList<(ManifestFile File, string Reason)> Excluded,
    PrerequisiteKind Prerequisite,
    IReadOnlyList<PlannedScript> Scripts,
    IReadOnlyList<EpicGameFlag> Flags,
    string Report);

/// <summary>Decides what of a build goes into the package and which scripts it gets.</summary>
public static class PackagePlanner
{
    private static readonly string[] RuntimeMarkers =
        ["directx", "dxsetup", "vcredist", "vc_redist", "vc++", "visual c++", "vcrun", "prereqbundle", "prereqsetup", "installprereq",
         "prerequisiteinstaller", "ue4prereq", "ueprereq", "dotnet", "ndp4", ".net"];

    /// <summary>Plans the package for <paramref name="game"/> at <paramref name="manifest"/>'s build.</summary>
    public static PackagePlan Plan(EpicGame game, EpicManifest manifest, PackageOptions? options = null)
    {
        options ??= new PackageOptions();

        var prerequisite = Classify(manifest);
        var prereqPath = manifest.PrereqPath.Replace('\\', '/').TrimStart('/');
        var excluded = new List<(ManifestFile, string)>();
        var files = new List<ManifestFile>();

        foreach (var file in manifest.Files)
        {
            if (file.SymlinkTarget.Length > 0)
                excluded.Add((file, "a symbolic link"));
            else if (prerequisite == PrerequisiteKind.Runtime && options.RuntimePackLinked
                     && string.Equals(file.Path, prereqPath, StringComparison.OrdinalIgnoreCase))
                excluded.Add((file, "runtime installer, covered by the Runtime Pack"));
            else
                files.Add(file);
        }

        var scripts = new List<PlannedScript>();

        if (prerequisite == PrerequisiteKind.Unknown
            || prerequisite == PrerequisiteKind.Runtime && !options.RuntimePackLinked)
            scripts.Add(new PlannedScript(ScriptType.Install, RuntimePlatform.Windows, true, InstallScript(game, manifest)));

        var flags = game.Flags.Union(EpicManifestFlags.Scan(manifest)).Order().ToList();

        return new PackagePlan(files, excluded, prerequisite, scripts, flags, Report(game, manifest, files, excluded, prerequisite, scripts, flags, options));
    }

    /// <summary>What the build's prerequisite installer is.</summary>
    public static PrerequisiteKind Classify(EpicManifest manifest)
    {
        if (!manifest.HasPrerequisites)
            return PrerequisiteKind.None;

        var text = $"{manifest.PrereqName} {manifest.PrereqPath}".ToLowerInvariant();

        if (text.Contains("uplay") || text.Contains("ubisoft"))
            return PrerequisiteKind.ThirdPartyLauncher;

        return RuntimeMarkers.Any(text.Contains) ? PrerequisiteKind.Runtime : PrerequisiteKind.Unknown;
    }

    /// <summary>The Windows install script that runs the prerequisite installer, as the launcher does.</summary>
    private static string InstallScript(EpicGame game, EpicManifest manifest)
    {
        static string Literal(string value) => "'" + value.Replace("'", "''") + "'";

        var path = manifest.PrereqPath.Replace('/', '\\').TrimStart('\\');

        return $$"""
            # Requires Admin
            <#
                Install script generated by the LANCommander Epic plugin.

                Game:    {{game.Title}} ({{game.AppName}})
                Build:   {{manifest.BuildVersion}}

                Runs the prerequisite installer the Epic launcher runs: {{manifest.PrereqName}}.
                Linux: not run; Proton brings its own runtimes.
            #>

            if (-not $IsWindows) { return }

            $installer = Join-Path $InstallDirectory {{Literal(path)}}

            if (Test-Path -LiteralPath $installer) {
                $process = Start-Process -FilePath $installer -ArgumentList {{Literal(manifest.PrereqArgs)}} -Wait -PassThru
                # 0 done, 3010/1641 reboot needed, 1638/5100 a newer version is installed
                if ($process.ExitCode -notin 0, 3010, 1641, 1638, 5100) {
                    Write-Warning "{{manifest.PrereqName.Replace("\"", "'")}} ended with exit code $($process.ExitCode)"
                }
            }
            """;
    }

    private static string Report(
        EpicGame game,
        EpicManifest manifest,
        IReadOnlyList<ManifestFile> files,
        IReadOnlyList<(ManifestFile File, string Reason)> excluded,
        PrerequisiteKind prerequisite,
        IReadOnlyList<PlannedScript> scripts,
        IReadOnlyList<EpicGameFlag> flags,
        PackageOptions options)
    {
        var text = new StringBuilder();

        text.AppendLine($"Imported from the Epic Games Store by the LANCommander Epic plugin on {DateTime.UtcNow:yyyy-MM-dd}.")
            .AppendLine($"Game: {game.Title} (Epic id {game.AppName}, {game.Namespace}/{game.CatalogItemId}).")
            .AppendLine($"Build: {manifest.BuildVersion} (manifest version {manifest.Version}{(manifest.IsJson ? ", JSON" : "")}).")
            .AppendLine($"Files: {files.Count:N0} ({files.Sum(file => file.Size) / 1_000_000d:N0} MB), every one checked against the manifest's SHA-1 when downloaded.")
            .AppendLine($"Starts: {manifest.LaunchExe}{(manifest.LaunchCommand.Length > 0 ? " " + manifest.LaunchCommand : "")}, from its own folder.");

        if (game.AdditionalCommandLine is { Length: > 0 } extra)
            text.AppendLine($"The store also passes \"{extra}\" when it starts the game; not added.");

        text.AppendLine(prerequisite switch
        {
            PrerequisiteKind.None => "Prerequisites: none.",
            PrerequisiteKind.Runtime when options.RuntimePackLinked => $"Prerequisites: {manifest.PrereqName} ({manifest.PrereqPath}) left out; the Runtime Pack covers it.",
            PrerequisiteKind.Runtime => $"Prerequisites: {manifest.PrereqName} is run by the install script on Windows (no Runtime Pack linked).",
            PrerequisiteKind.ThirdPartyLauncher => $"Prerequisites: {manifest.PrereqName} installs another store's launcher; not run.",
            _ => $"Prerequisites: {manifest.PrereqName} ({manifest.PrereqPath} {manifest.PrereqArgs}) is run by the install script on Windows.",
        });

        foreach (var (file, reason) in excluded)
            text.AppendLine($"Left out: {file.Path} – {reason}.");

        if (flags.Count > 0)
        {
            text.AppendLine("May not work without the Epic launcher:");

            foreach (var flag in flags)
                text.AppendLine($"  {Describe(flag, game)}");
        }

        if (scripts.Count > 0)
            text.AppendLine($"Scripts: {string.Join(", ", scripts.Select(script => $"{script.Type} ({script.Platforms}{(script.RequiresAdmin ? ", administrator" : "")})"))}.");

        return text.ToString().TrimEnd();
    }

    /// <summary>A flag, explained.</summary>
    public static string Describe(EpicGameFlag flag, EpicGame? game = null) => flag switch
    {
        EpicGameFlag.OwnershipToken => "Epic's DRM: asks the launcher for an ownership token at every start.",
        EpicGameFlag.ThirdPartyLauncher => $"Run by another store's launcher{(game?.ThirdPartyStore is { } store ? $" ({store})" : "")}.",
        EpicGameFlag.NotOffline => "Epic has not approved it for playing offline.",
        EpicGameFlag.AccessControl => "Checks with Epic that the player may run it.",
        EpicGameFlag.AntiCheat => "Ships an anti-cheat (EasyAntiCheat or BattlEye).",
        EpicGameFlag.EpicOnlineServices => "Uses Epic Online Services; some such games want the launcher's sign-in.",
        EpicGameFlag.NotInstallable => "Has no Windows build to download.",
        _ => flag.ToString(),
    };
}
