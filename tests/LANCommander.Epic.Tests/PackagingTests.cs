using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LANCommander.Epic.Library;
using LANCommander.Epic.Manifests;
using LANCommander.Epic.Packaging;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using Sdk = LANCommander.SDK.Models.Manifest;

namespace LANCommander.Epic.Tests;

public class PackagingTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("epic-package-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static readonly JsonArray Library = (JsonArray)JsonNode.Parse(File.ReadAllText(ManifestTests.Fixture("library.json")))!;

    private static EpicGame Delores()
    {
        var entry = Library.Single(game => (string?)game!["app_name"] == "fe6c485736bc4ed48c835290ce48099b")!;
        return EpicGame.FromCatalog(entry["metadata"]!, new EpicAsset("fe6c485736bc4ed48c835290ce48099b", "tulip", "6a398fcd7a464ea1a69fea1f0b0281cc", "1.0.89185-win"));
    }

    /// <summary>A small build with files on disk, and a prerequisite when asked for.</summary>
    private (EpicManifest Manifest, string Folder) Build(string prereqName = "", string prereqPath = "")
    {
        var folder = Path.Combine(_directory, "game");
        var files = new List<ManifestFile>();

        foreach (var (path, text) in new[] { ("Game.exe", "MZ game"), ("Data/level.pak", "level"), ("Redist/dxsetup.exe", "MZ dx") })
        {
            var full = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
            files.Add(new ManifestFile(path, "", SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(text)), 0, [],
                [new ChunkPart(new EpicGuid(1, 1, 1, 1), 0, (uint)text.Length, 0)]));
        }

        var manifest = new EpicManifest
        {
            Version = 17, FeatureLevel = 17, AppName = "x", BuildVersion = "1.0.89185-win",
            LaunchExe = "Game.exe", LaunchCommand = "-EpicPortal",
            PrereqName = prereqName, PrereqPath = prereqPath, PrereqArgs = "/silent",
            Chunks = new Dictionary<EpicGuid, ManifestChunk>(), Files = files,
        };

        return (manifest, folder);
    }

    [Fact]
    public void Delores_needs_no_scripts_and_leaves_nothing_out()
    {
        var manifest = EpicManifestReader.ReadFile(ManifestTests.Fixture("manifests/fe6c485736bc4ed48c835290ce48099b.manifest"));
        var plan = PackagePlanner.Plan(Delores(), manifest, new PackageOptions { RuntimePackLinked = true });

        Assert.Equal(14, plan.Files.Count);
        Assert.Empty(plan.Excluded);
        Assert.Empty(plan.Scripts);
        Assert.Empty(plan.Flags);
        Assert.Equal(PrerequisiteKind.None, plan.Prerequisite);
        Assert.Contains("Epic id fe6c485736bc4ed48c835290ce48099b", plan.Report);
    }

    [Theory]
    // Every prerequisite in Kaktus's library
    [InlineData("DirectX June 2010 Redistributable", "directx_Jun2010_redist/DXSETUP.exe", PrerequisiteKind.Runtime)]
    [InlineData("Microsoft Visual C++ Redistributable", "Redistributables/VC_redist.x64.exe", PrerequisiteKind.Runtime)]
    [InlineData("VC++ Redistributable", "binaries/windows/installprereq.bat", PrerequisiteKind.Runtime)]
    [InlineData("MS.NET4.5", "Dependencies/DotNet45Install.cmd", PrerequisiteKind.Runtime)]
    [InlineData("PrereqBundle", "Binaries/Redist/BorderlandsInstaller.exe", PrerequisiteKind.Runtime)]
    [InlineData("CorkPrereqBundle", "Binaries/Redist/BorderlandsInstaller.exe", PrerequisiteKind.Runtime)]
    [InlineData("PrereqBundle", "Build/FinalEpic/Prerequisites/PrerequisiteInstaller.exe", PrerequisiteKind.Runtime)]
    [InlineData("Uplay", "Uplay/UplayInstaller.exe", PrerequisiteKind.ThirdPartyLauncher)]
    [InlineData("Map Editor Setup", "Tools/EditorSetup.exe", PrerequisiteKind.Unknown)]
    public void Classifies_the_prerequisite(string name, string path, PrerequisiteKind kind)
    {
        var (manifest, _) = Build(name, path);
        Assert.Equal(kind, PackagePlanner.Classify(manifest));
    }

    [Fact]
    public void A_runtime_installer_is_left_out_with_a_runtime_pack_and_run_without_one()
    {
        var (manifest, _) = Build("DirectX June 2010 Redistributable", "Redist\\dxsetup.exe");

        var linked = PackagePlanner.Plan(Delores(), manifest, new PackageOptions { RuntimePackLinked = true });
        Assert.Equal("Redist/dxsetup.exe", Assert.Single(linked.Excluded).File.Path);
        Assert.Empty(linked.Scripts);

        var alone = PackagePlanner.Plan(Delores(), manifest, new PackageOptions { RuntimePackLinked = false });
        Assert.Empty(alone.Excluded);
        var script = Assert.Single(alone.Scripts);
        Assert.Equal(ScriptType.Install, script.Type);
        Assert.Equal(RuntimePlatform.Windows, script.Platforms);
        Assert.True(script.RequiresAdmin);
        Assert.Contains("Join-Path $InstallDirectory 'Redist\\dxsetup.exe'", script.Contents);
        Assert.Contains("-ArgumentList '/silent' -Wait", script.Contents);
    }

    [Fact]
    public async Task Writes_a_package_the_server_can_read()
    {
        var (manifest, folder) = Build("DirectX June 2010 Redistributable", "Redist/dxsetup.exe");
        var options = new PackageOptions { RuntimePackLinked = true, Platform = "PC (Microsoft Windows)", Redistributables = [new(Guid.NewGuid(), "Runtime Pack")] };
        var plan = PackagePlanner.Plan(Delores(), manifest, options);
        var output = Path.Combine(_directory, "delores.lcx");

        await EpicPackageBuilder.BuildAsync(Delores(), manifest, plan, folder, output, options);

        using var zip = ZipFile.OpenRead(output);
        var game = ManifestHelper.Deserialize<Sdk.Game>(new StreamReader(zip.GetEntry(ManifestHelper.ManifestFilename)!.Open()).ReadToEnd());

        Assert.Equal("Delores: A Thimbleweed Park mini-adventure", game.Title);
        Assert.Equal("1.0.89185-win", game.Version);
        Assert.Equal(("Epic", "fe6c485736bc4ed48c835290ce48099b"), (game.ExternalIds.Single().Provider, game.ExternalIds.Single().ExternalId));
        Assert.Equal("PC (Microsoft Windows)", game.Platforms.Single().Name);
        Assert.Equal("Runtime Pack", game.Redistributables.Single().Name);
        Assert.Equal("{InstallDir}/Game.exe", game.Actions.Single().Path);
        Assert.Equal("-EpicPortal", game.Actions.Single().Arguments);
        Assert.Null(game.Notes);
        Assert.Empty(game.Scripts);

        using var archive = new ZipArchive(zip.GetEntry($"Archives/{game.Archives.Single().Id}")!.Open());
        Assert.Equal(["Data/level.pak", "Epic-import.txt", "Game.exe"], archive.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_dlc_installs_into_its_game()
    {
        var (manifest, folder) = Build();
        var dlc = Delores() with { MainGameItemId = "base-item" };
        var baseGame = Guid.NewGuid();
        var options = new PackageOptions { BaseGameId = baseGame };
        var output = Path.Combine(_directory, "dlc.lcx");

        await EpicPackageBuilder.BuildAsync(dlc, manifest, PackagePlanner.Plan(dlc, manifest, options), folder, output, options);

        using var zip = ZipFile.OpenRead(output);
        var game = ManifestHelper.Deserialize<Sdk.Game>(new StreamReader(zip.GetEntry(ManifestHelper.ManifestFilename)!.Open()).ReadToEnd());

        Assert.Equal(GameType.Expansion, game.Type);
        Assert.Equal(baseGame, game.BaseGameId);
        Assert.Equal(GameInstallLocation.BaseGameDirectory, game.InstallTo);
        Assert.Empty(game.Actions);
    }
}
