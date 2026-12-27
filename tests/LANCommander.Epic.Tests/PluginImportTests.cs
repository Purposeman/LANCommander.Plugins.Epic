using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LANCommander.Epic.Api;
using LANCommander.Epic.Auth;
using LANCommander.Epic.Download;
using LANCommander.Epic.Library;
using LANCommander.Epic.Manifests;
using LANCommander.Plugins.Epic.Api;
using LANCommander.Plugins.Epic.Jobs;
using LANCommander.Plugins.Epic.Storage;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using LANCommander.Server.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using Sdk = LANCommander.SDK.Models.Manifest;

namespace LANCommander.Epic.Tests;

/// <summary>The plugin's import, end to end, against made-up builds on a fake Epic.</summary>
public class PluginImportTests : IDisposable
{
    private const string GameApp = "TestGameApp";
    private const string GameItem = "item-game";
    private const string DlcApp = "TestDlcApp";
    private const string DlcItem = "item-dlc";
    private const string Ns = "testns";

    private static readonly Guid RuntimePack = Guid.NewGuid();

    private readonly string _root = Directory.CreateTempSubdirectory("epic-plugin-").FullName;
    private readonly Dictionary<string, Build> _builds = new();
    private readonly Dictionary<string, byte[]> _chunks = new(StringComparer.OrdinalIgnoreCase);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>A build as the fake serves it: its manifest and version.</summary>
    private sealed record Build(string Version, byte[] Manifest);

    public PluginImportTests()
    {
        AddBuild(GameApp, "1.0", "Binaries/Win64/Game.exe", ("Binaries/Win64/Game.exe", "MZ game"), ("Content/level.pak", new string('x', 50_000)));
        AddBuild(DlcApp, "1.0", "", ("Content/dlc.pak", "dlc content"));
    }

    // The JSON manifest writes numbers and bytes as three decimal digits per byte, least significant first.
    private static string Blob(byte[] bytes) => string.Concat(bytes.Select(b => b.ToString("D3")));
    private static string Blob(ulong value, int length = 8) => Blob(BitConverter.GetBytes(value)[..length]);

    /// <summary>One chunk per file, as small builds come out.</summary>
    private void AddBuild(string app, string version, string launchExe, params (string Path, string Text)[] files)
    {
        var fileList = new JsonArray();
        var sizes = new JsonObject();
        var hashes = new JsonObject();
        var shas = new JsonObject();
        var groups = new JsonObject();

        foreach (var (path, text) in files)
        {
            var data = Encoding.UTF8.GetBytes(text + version);
            var guid = new EpicGuid((uint)RandomNumberGenerator.GetInt32(int.MaxValue), 2, 3, (uint)_chunks.Count);
            var hex = guid.ToHex();

            _chunks[hex] = ChunkWriter.Write(guid, data);
            sizes[hex] = Blob((ulong)_chunks[hex].Length);
            hashes[hex] = Blob(0);
            shas[hex] = Convert.ToHexString(ChunkWriter.WindowSha1(data));
            groups[hex] = Blob(7, 1);

            fileList.Add(new JsonObject
            {
                ["Filename"] = path,
                ["FileHash"] = Blob(SHA1.HashData(data)),
                ["FileChunkParts"] = new JsonArray(new JsonObject { ["Guid"] = hex, ["Offset"] = Blob(0, 4), ["Size"] = Blob((ulong)data.Length, 4) }),
            });
        }

        var manifest = new JsonObject
        {
            ["ManifestFileVersion"] = Blob(13, 4),
            ["AppNameString"] = app,
            ["BuildVersionString"] = version,
            ["LaunchExeString"] = launchExe,
            ["LaunchCommand"] = "-epicportal",
            ["FileManifestList"] = fileList,
            ["ChunkFilesizeList"] = sizes,
            ["ChunkHashList"] = hashes,
            ["ChunkShaList"] = shas,
            ["DataGroupList"] = groups,
        };

        _builds[app] = new Build(version, Encoding.UTF8.GetBytes(manifest.ToJsonString()));
    }

    private HttpResponseMessage Epic(HttpRequestMessage request)
    {
        var url = request.RequestUri!.ToString();

        if (url.Contains("/launcher/api/public/assets/v2/"))
        {
            var app = url.Split("/app/")[1].Split('/')[0];
            var build = _builds[app];

            return FakeHttpHandler.Json(new JsonObject
            {
                ["elements"] = new JsonArray(new JsonObject
                {
                    ["appName"] = app,
                    ["labelName"] = "Live",
                    ["buildVersion"] = build.Version,
                    ["hash"] = Convert.ToHexStringLower(SHA1.HashData(build.Manifest)),
                    ["manifests"] = new JsonArray(new JsonObject { ["uri"] = $"https://cdn.example/Builds/{app}/default/{app}.manifest" }),
                }),
            }.ToJsonString());
        }

        if (url.EndsWith(".manifest") && _builds.TryGetValue(url.Split('/')[^1].Replace(".manifest", ""), out var served))
            return FakeHttpHandler.Bytes(served.Manifest);

        if (url.EndsWith(".chunk") && _chunks.TryGetValue(url.Split('_')[^1].Replace(".chunk", ""), out var chunk))
            return FakeHttpHandler.Bytes(chunk);

        return FakeHttpHandler.NotFound();
    }

    private static EpicGame Game(params EpicGameFlag[] flags) => new()
    {
        AppName = GameApp, Title = "Test Game", Namespace = Ns, CatalogItemId = GameItem, BuildVersion = "1.0",
        FolderName = "TestGame", Developer = "Test Studio", Flags = flags,
    };

    private static EpicGame Dlc() => new()
    {
        AppName = DlcApp, Title = "Test Game: Extra", Namespace = Ns, CatalogItemId = DlcItem, BuildVersion = "1.0",
        MainGameItemId = GameItem, Flags = [EpicGameFlag.AntiCheat],
    };

    private sealed class FakeImporter(string copyTo) : IPackageImporter
    {
        public List<string> Packages { get; } = [];

        public Task<PackageImportResult> ImportFileAsync(string packagePath, Guid? storageLocationId = null, ManifestType? manifestType = null, CancellationToken cancellationToken = default)
        {
            var copy = Path.Combine(copyTo, $"imported-{Packages.Count}.lcx");
            File.Copy(packagePath, copy);
            Packages.Add(copy);

            return Task.FromResult(new PackageImportResult(Read(copy).Id, ManifestType.Game, 1));
        }

        public Task<PackageImportResult> ImportStreamAsync(Stream package, Guid? storageLocationId = null, ManifestType? manifestType = null, IProgress<long>? copyProgress = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private static Sdk.Game Read(string package)
    {
        using var zip = ZipFile.OpenRead(package);
        return ManifestHelper.Deserialize<Sdk.Game>(new StreamReader(zip.GetEntry(ManifestHelper.ManifestFilename)!.Open()).ReadToEnd());
    }

    private static IReadOnlyList<string> ArchiveEntries(string package)
    {
        using var zip = ZipFile.OpenRead(package);
        var game = ManifestHelper.Deserialize<Sdk.Game>(new StreamReader(zip.GetEntry(ManifestHelper.ManifestFilename)!.Open()).ReadToEnd());
        using var archive = new ZipArchive(zip.GetEntry($"Archives/{game.Archives.Single().Id}")!.Open());

        return archive.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal).ToList();
    }

    private sealed class FakeRedistributables : IRedistributableProvider
    {
        public Task<IReadOnlyList<RedistributableInfo>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RedistributableInfo>>([new RedistributableInfo { Id = RuntimePack, Name = "Runtime Pack" }]);

        public Task<RedistributableInfo?> GetAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RedistributableInfo?> FindAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RedistributableInfo> AddAsync(RedistributableInfo redistributable, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RedistributableInfo> UpdateAsync(RedistributableInfo redistributable, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>The server's games: only reading one is needed, for the notes an update keeps.</summary>
    public class FakeGames : System.Reflection.DispatchProxy
    {
        public static readonly Dictionary<Guid, string> Notes = new();

        public static IGameProvider Create() => Create<IGameProvider, FakeGames>();

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(IGameProvider.GetAsync) && args?.Length == 2 && args[0] is Guid id)
                return Task.FromResult<GameInfo?>(Notes.TryGetValue(id, out var notes) ? new GameInfo { Id = id, Notes = notes } : null);

            throw new NotSupportedException(method?.Name);
        }
    }

    private sealed class Reporter : IEpicImportReporter
    {
        public List<EpicImportStage> Stages { get; } = [];
        public List<string> Warnings { get; } = [];
        public string? Version { get; private set; }

        public void Stage(EpicImportStage stage, string? message = null) => Stages.Add(stage);
        public void Progress(long completed, long total, string? message = null) { }
        void IEpicImportReporter.Version(string versionId) => Version = versionId;
        public void Warning(string warning) => Warnings.Add(warning);
    }

    private (EpicImportExecutor Executor, EpicSettingsStore Settings, EpicImportMapStore Imports, FakeImporter Importer, EpicLibraryCache Library, Guid Account) Setup()
        => Setup(out _);

    private (EpicImportExecutor Executor, EpicSettingsStore Settings, EpicImportMapStore Imports, FakeImporter Importer, EpicLibraryCache Library, Guid Account) Setup(out EpicTestMarkStore tested)
    {
        var paths = new EpicPluginPaths(Path.Combine(_root, "plugin"));
        var settings = new EpicSettingsStore(paths);
        settings.Save(new EpicPluginSettings { RuntimePackId = RuntimePack });

        var accounts = new EpicAccountStore(paths);
        var (account, _) = accounts.Link(new EpicCredentials(
            "account-1", "Kaktus", "eg1~access", DateTimeOffset.UtcNow.AddHours(2), "eg1~refresh", DateTimeOffset.UtcNow.AddDays(30)));

        var http = new HttpClient(new FakeHttpHandler(Epic));
        var imports = new EpicImportMapStore(paths);
        var importer = new FakeImporter(_root);
        var library = new EpicLibraryCache();
        tested = new EpicTestMarkStore(paths);

        var executor = new EpicImportExecutor(
            new EpicLauncherClient(http),
            new EpicDownloader(http),
            new EpicSessionManager(accounts, new EpicAuthClient(http), NullLogger<EpicSessionManager>.Instance),
            library,
            settings,
            imports,
            tested,
            importer,
            new FakeRedistributables(),
            FakeGames.Create(),
            NullLogger<EpicImportExecutor>.Instance);

        return (executor, settings, imports, importer, library, account.Id);
    }

    private static EpicImportJobSnapshot Job(Guid account, EpicGame game) => new()
    {
        Id = Guid.NewGuid(), AccountId = account, AppName = game.AppName, Namespace = game.Namespace,
        CatalogItemId = game.CatalogItemId, Title = game.Title,
    };

    [Fact]
    public async Task Imports_a_game_and_updates_it_in_place()
    {
        var (executor, settings, imports, importer, library, account) = Setup();
        library.Set(account, [new EpicOwnedGame(account, Game(EpicGameFlag.OwnershipToken))]);

        var reporter = new Reporter();
        var outcome = await executor.ExecuteAsync(Job(account, Game()), reporter, CancellationToken.None);

        Assert.Equal([EpicImportStage.Downloading, EpicImportStage.Packaging, EpicImportStage.Importing], reporter.Stages);
        Assert.Equal("1.0", reporter.Version);
        Assert.Equal("1.0", imports.Get(GameApp)?.Version);
        Assert.Equal(GameItem, imports.Get(GameApp)?.CatalogItemId);

        // Flagged, not refused: the import goes ahead and says why it may not work.
        Assert.Contains(reporter.Warnings, warning => warning.Contains("ownership token"));

        var game = Read(importer.Packages[0]);
        Assert.Equal(outcome.GameId, game.Id);
        Assert.Equal("Test Game", game.Title);
        Assert.Equal("TestGame", game.DirectoryName);
        Assert.Equal("{InstallDir}/Binaries/Win64/Game.exe", game.Actions.Single().Path);
        Assert.Equal("{InstallDir}/Binaries/Win64", game.Actions.Single().WorkingDirectory);
        Assert.Equal("-epicportal", game.Actions.Single().Arguments);
        Assert.Contains(game.ExternalIds, id => id is { Provider: "Epic", ExternalId: GameApp });
        Assert.Equal("Runtime Pack", Assert.Single(game.Redistributables).Name);
        Assert.Equal("PC (Microsoft Windows)", Assert.Single(game.Platforms).Name);
        Assert.Null(game.Notes);
        Assert.Equal(["Binaries/Win64/Game.exe", "Content/level.pak", "Epic-import.txt"], ArchiveEntries(importer.Packages[0]));

        // Work files are gone after a successful import.
        Assert.False(Directory.Exists(Path.Combine(settings.WorkDirectory, GameApp)));

        // A newer build on Epic: importing again writes into the same game and keeps its notes.
        AddBuild(GameApp, "1.1", "Binaries/Win64/Game.exe", ("Binaries/Win64/Game.exe", "MZ game"), ("Content/level.pak", "smaller"));
        library.Set(account, [new EpicOwnedGame(account, Game() with { BuildVersion = "1.1" })]);
        FakeGames.Notes[outcome.GameId] = "My own notes";

        var update = await executor.ExecuteAsync(Job(account, Game()), new Reporter(), CancellationToken.None);

        Assert.Equal(outcome.GameId, update.GameId);
        Assert.Equal("1.1", imports.Get(GameApp)?.Version);
        Assert.Equal("1.1", Read(importer.Packages[1]).Version);
        Assert.Equal("My own notes", Read(importer.Packages[1]).Notes);
    }

    [Fact]
    public async Task A_dlc_is_linked_to_its_game_once_the_game_is_imported()
    {
        var (executor, _, _, importer, library, account) = Setup();
        library.Set(account, [new EpicOwnedGame(account, Game()), new EpicOwnedGame(account, Dlc())]);

        // Before the game: imported on its own, with a warning naming the game.
        var early = new Reporter();
        await executor.ExecuteAsync(Job(account, Dlc()), early, CancellationToken.None);

        Assert.Equal(Guid.Empty, Read(importer.Packages[0]).BaseGameId);
        Assert.Contains(early.Warnings, warning => warning.Contains("Test Game has not been imported yet"));
        Assert.Contains(early.Warnings, warning => warning.Contains("anti-cheat"));

        var game = await executor.ExecuteAsync(Job(account, Game()), new Reporter(), CancellationToken.None);
        var dlc = await executor.ExecuteAsync(Job(account, Dlc()), new Reporter(), CancellationToken.None);

        var expansion = Read(importer.Packages[2]);
        Assert.Equal(dlc.GameId, expansion.Id);
        Assert.Equal(GameType.Expansion, expansion.Type);
        Assert.Equal(game.GameId, expansion.BaseGameId);
        Assert.Equal(GameInstallLocation.BaseGameDirectory, expansion.InstallTo);
        Assert.Empty(expansion.Actions);
        Assert.Contains(expansion.ExternalIds, id => id is { Provider: "Epic", ExternalId: DlcApp });
    }

    [Fact]
    public async Task A_game_marked_as_not_drm_free_still_imports_and_says_so()
    {
        var (executor, _, _, importer, library, account) = Setup(out var tested);
        library.Set(account, [new EpicOwnedGame(account, Game())]);

        tested.Mark(GameApp, "Test Game", "  Asks for the Epic launcher at start ");

        var reporter = new Reporter();
        await executor.ExecuteAsync(Job(account, Game()), reporter, CancellationToken.None);

        Assert.Single(importer.Packages);
        Assert.Equal("You marked this game as not DRM-free after testing it: Asks for the Epic launcher at start", reporter.Warnings[0]);

        // Kept on disk, by app name.
        var reopened = new EpicTestMarkStore(new EpicPluginPaths(Path.Combine(_root, "plugin")));
        Assert.Equal("Asks for the Epic launcher at start", reopened.Get(GameApp)?.Note);

        tested.Unmark(GameApp);
        tested.Mark(DlcApp, "Extra", "   ");

        Assert.Null(new EpicTestMarkStore(new EpicPluginPaths(Path.Combine(_root, "plugin"))).Get(GameApp));
        Assert.Null(tested.Get(DlcApp)?.Note);
    }

    [Fact]
    public async Task An_expired_sign_in_asks_for_the_account_to_be_linked_again()
    {
        var paths = new EpicPluginPaths(Path.Combine(_root, "expired"));
        var accounts = new EpicAccountStore(paths);
        var (account, _) = accounts.Link(new EpicCredentials(
            "account-2", "Kaktus", "", DateTimeOffset.UtcNow.AddHours(-1), "eg1~refresh", DateTimeOffset.UtcNow.AddMinutes(-1)));

        var sessions = new EpicSessionManager(accounts, new EpicAuthClient(new HttpClient(new FakeHttpHandler(_ => FakeHttpHandler.NotFound()))), NullLogger<EpicSessionManager>.Instance);

        await Assert.ThrowsAsync<EpicSignInException>(() => sessions.GetCredentialsAsync(account.Id));
        Assert.True(accounts.Get(account.Id)!.NeedsReauthentication);
    }

    [Fact]
    public void Worker_explains_failures()
    {
        Assert.Contains("link it again", EpicImportWorker.Describe(new EpicApiException("x", HttpStatusCode.Unauthorized)), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("could not be used", EpicImportWorker.Describe(new InvalidDataException("bad chunk")));
    }
}

public class PluginServicesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("epic-di-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Every_service_the_pages_and_worker_use_resolves()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(services);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IPackageImporter>(services, new ThrowingImporter());

        LANCommander.Plugins.Epic.EpicPlugin.AddEpicServices(services, _ => new EpicPluginPaths(_root));

        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services, validateScopes: true);
        using var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateScope(provider);

        foreach (var type in new[]
        {
            typeof(EpicSettingsStore), typeof(EpicAccountStore), typeof(EpicImportMapStore), typeof(EpicTestMarkStore), typeof(EpicImportJobService),
            typeof(EpicLibraryCache), typeof(EpicSessionManager), typeof(EpicLibraryService), typeof(EpicAccountLinker),
            typeof(EpicAuthClient), typeof(EpicLauncherClient), typeof(EpicDownloader),
        })
        {
            Assert.NotNull(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService(scope.ServiceProvider, type));
        }

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IEpicImportExecutor));
    }

    private sealed class ThrowingImporter : IPackageImporter
    {
        public Task<PackageImportResult> ImportFileAsync(string packagePath, Guid? storageLocationId = null, ManifestType? manifestType = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PackageImportResult> ImportStreamAsync(Stream package, Guid? storageLocationId = null, ManifestType? manifestType = null, IProgress<long>? copyProgress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
