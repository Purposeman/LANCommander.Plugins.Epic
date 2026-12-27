using System.Diagnostics;
using System.Text.Json;
using LANCommander.Epic.Api;
using LANCommander.Epic.Auth;
using LANCommander.Epic.Download;
using LANCommander.Epic.Library;
using LANCommander.Epic.Manifests;
using LANCommander.Epic.Packaging;

// epic-probe: tries the LANCommander.Epic library against the real Epic services.

var configDir = Path.Combine(
    Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } xdg
        ? xdg
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
    "epic-probe");
var credentialsFile = Path.Combine(configDir, "credentials.json");
var libraryCache = Path.Combine(configDir, "library.json");
var json = new JsonSerializerOptions { WriteIndented = true };

using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
var auth = new EpicAuthClient(http);
var api = new EpicLauncherClient(http);

try
{
    return args switch
    {
        ["login"] => await Login(),
        ["status"] => await Status(),
        ["refresh"] => await Refresh(),
        ["library"] => await Library(flaggedOnly: false),
        ["flags"] => await Library(flaggedOnly: true),
        ["info", var game] => await Info(game),
        ["download", var game, var folder] => await DownloadGame(game, folder),
        ["verify", var manifestFile, var folder] => await Verify(manifestFile, folder),
        ["package", var game, var output, .. var rest] => await Package(game, output, rest),
        ["logout"] => await Logout(),
        _ => Usage(),
    };
}
catch (EpicApiException ex)
{
    Console.Error.WriteLine($"FEL: {ex.Message}");
    if (ex.Body is { Length: > 0 }) Console.Error.WriteLine(ex.Body);
    if (ex.IsUnauthorized) Console.Error.WriteLine("Inloggningen gäller inte längre – kör 'login' igen.");
    return 1;
}
catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or InvalidOperationException)
{
    Console.Error.WriteLine($"FEL: {ex.Message}");
    return 1;
}

int Usage()
{
    Console.WriteLine("""
        epic-probe – testar Epic-biblioteket mot riktiga Epic

          login                    logga in (klistra in svaret från Epics inloggningssida)
          status                   visa inloggningen
          refresh                  förnya inloggningen nu
          library                  lista biblioteket med flaggor och live-build
          flags                    lista bara spel med flaggor
          info <spel>              build, startfil, förutsättningar, storlek, flaggor (laddar bara ner manifestet)
          download <spel> <mapp>   ladda ner hela spelet (återupptas om den avbryts)
          verify <manifest> <mapp> kontrollera en installerad mapp mot ett manifest, t.ex. .egstore/*.manifest
          package <spel> <fil.lcx> [--from <mapp>] [--no-runtime-pack] [--best]
                                   bygg ett LCX-paket. Med --from används en redan nedladdad mapp
                                   (den kontrolleras mot manifestet och kompletteras vid behov).
          logout                   avsluta sessionen och glöm inloggningen

        <spel> = app-namn eller en del av titeln.
        """);
    return 2;
}

async Task<int> Login()
{
    Console.WriteLine("Öppna den här adressen och logga in med ditt Epic-konto:");
    Console.WriteLine();
    Console.WriteLine($"  {EpicLogin.LoginUrl}");
    Console.WriteLine();
    TryOpen(EpicLogin.LoginUrl);
    Console.WriteLine("Sidan visar till slut en text som börjar med {\"warning\"... Kopiera allt (eller bara authorizationCode) och klistra in här:");
    Console.Write("> ");

    var code = EpicLogin.ParseCode(Console.ReadLine());

    if (code is null)
    {
        Console.Error.WriteLine("FEL: hittade ingen authorizationCode i det du klistrade in.");
        return 1;
    }

    var credentials = await auth.ExchangeCodeAsync(code);
    Save(credentials);

    Console.WriteLine($"Inloggad som {credentials.DisplayName} ({credentials.AccountId}).");
    Console.WriteLine($"Förnyelsen gäller till {credentials.RefreshExpiresOn.LocalDateTime:yyyy-MM-dd HH:mm}.");
    return 0;
}

async Task<int> Status()
{
    var credentials = Load();
    Console.WriteLine($"Konto:      {credentials.DisplayName} ({credentials.AccountId})");
    Console.WriteLine($"Token till: {credentials.ExpiresOn.LocalDateTime:yyyy-MM-dd HH:mm}{(credentials.IsExpired(DateTimeOffset.UtcNow) ? " (utgången)" : "")}");
    Console.WriteLine($"Förnyelse:  {credentials.RefreshExpiresOn.LocalDateTime:yyyy-MM-dd HH:mm}");
    await Task.CompletedTask;
    return 0;
}

async Task<int> Refresh()
{
    var credentials = await auth.RefreshAsync(Load());
    Save(credentials);
    Console.WriteLine($"Ny token till {credentials.ExpiresOn.LocalDateTime:yyyy-MM-dd HH:mm}, förnyelse till {credentials.RefreshExpiresOn.LocalDateTime:yyyy-MM-dd HH:mm}.");
    return 0;
}

async Task<int> Library(bool flaggedOnly)
{
    var games = await Games(refresh: true);
    var shown = 0;

    foreach (var game in games.Where(game => !flaggedOnly || game.Flags.Count > 0))
    {
        var flags = game.Flags.Count > 0 ? "  [" + string.Join(", ", game.Flags.Order()) + "]" : "";
        var dlc = game.IsDlc ? " (DLC)" : "";
        Console.WriteLine($"{game.AppName,-34} {game.BuildVersion ?? "-",-28} {game.Title}{dlc}{flags}");
        shown++;
    }

    Console.WriteLine();
    Console.WriteLine($"{shown} av {games.Count} spel/DLC; {games.Count(game => game.Flags.Count > 0)} med flaggor.");
    return 0;
}

async Task<int> Info(string query)
{
    var game = await Find(query);
    var build = await Build(game);
    var manifest = build.Manifest;
    var flags = game.Flags.Union(EpicManifestFlags.Scan(manifest)).Order().ToList();

    Console.WriteLine($"{game.Title}{(game.IsDlc ? " (DLC)" : "")}");
    Console.WriteLine($"  App:            {game.AppName}  ({game.Namespace}/{game.CatalogItemId})");
    Console.WriteLine($"  Build:          {manifest.BuildVersion}  (manifest v{manifest.Version}{(manifest.IsJson ? ", JSON" : "")})");
    Console.WriteLine($"  Startfil:       {manifest.LaunchExe} {manifest.LaunchCommand}{(game.AdditionalCommandLine is { Length: > 0 } extra ? $"  (+ butiken: {extra})" : "")}");
    Console.WriteLine($"  Förutsättning:  {(manifest.HasPrerequisites ? $"{manifest.PrereqName}: {manifest.PrereqPath} {manifest.PrereqArgs}" : "inga")}");
    Console.WriteLine($"  Filer:          {manifest.Files.Count:N0}, {manifest.Size / 1_000_000d:N0} MB, {manifest.Chunks.Count:N0} chunkar ({manifest.Chunks.Values.Sum(c => c.FileSize) / 1_000_000d:N0} MB att ladda ner)");
    Console.WriteLine($"  Flaggor:        {(flags.Count > 0 ? string.Join(", ", flags) : "inga")}");
    Console.WriteLine($"  CDN:            {string.Join(", ", build.Location.BaseUrls.Select(url => new Uri(url).Host))}");

    var tags = manifest.Files.SelectMany(file => file.InstallTags).Where(tag => tag.Length > 0).Distinct().ToList();
    if (tags.Count > 0)
        Console.WriteLine($"  Valfria delar:  {string.Join(", ", tags)}");

    return 0;
}

async Task<int> DownloadGame(string query, string folder)
{
    var game = await Find(query);
    var build = await Build(game);
    var manifest = build.Manifest;

    Console.WriteLine($"Laddar ner {game.Title} {manifest.BuildVersion}: {manifest.Files.Count:N0} filer, {manifest.Size / 1_000_000d:N0} MB");

    var watch = Stopwatch.StartNew();
    var last = TimeSpan.Zero;

    var progress = new Progress<EpicDownloadProgress>(p =>
    {
        if (watch.Elapsed - last < TimeSpan.FromSeconds(1) && p.FilesDone < p.FilesTotal)
            return;

        last = watch.Elapsed;
        var speed = p.BytesDone / Math.Max(1, watch.Elapsed.TotalSeconds) / 1_000_000;
        Console.Write($"\r  {p.FilesDone}/{p.FilesTotal} filer, {p.BytesDone / 1_000_000d:N0}/{p.BytesTotal / 1_000_000d:N0} MB, {speed:N1} MB/s     ");
    });

    await new EpicDownloader(http).DownloadAsync(build, manifest.Files, folder, new EpicDownloadOptions(), progress);
    await File.WriteAllBytesAsync(Path.Combine(folder, ".epic-manifest"), build.ManifestData);

    Console.WriteLine();
    Console.WriteLine($"Klart på {watch.Elapsed:hh\\:mm\\:ss}. Alla filer kontrollerade mot SHA-1. Manifestet sparat som .epic-manifest.");
    return 0;
}

async Task<int> Package(string query, string output, string[] rest)
{
    string? from = null;
    var runtimePack = true;
    var compression = System.IO.Compression.CompressionLevel.Fastest;

    for (var i = 0; i < rest.Length; i++)
    {
        switch (rest[i])
        {
            case "--from" when i + 1 < rest.Length: from = rest[++i]; break;
            case "--no-runtime-pack": runtimePack = false; break;
            case "--best": compression = System.IO.Compression.CompressionLevel.Optimal; break;
            default: return Usage();
        }
    }

    var game = await Find(query);
    var build = await Build(game);
    var options = new PackageOptions { RuntimePackLinked = runtimePack, Compression = compression, Platform = "PC (Microsoft Windows)" };
    var plan = PackagePlanner.Plan(game, build.Manifest, options);

    var folder = from ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, Path.GetFileNameWithoutExtension(output) + ".files");

    // Downloads what is missing or wrong; files already in place are only checked.
    Console.WriteLine($"Kontrollerar/laddar ner {plan.Files.Count} filer till {folder} …");
    await new EpicDownloader(http).DownloadAsync(build, plan.Files, folder);

    Console.WriteLine($"Packar {output} …");
    var result = await EpicPackageBuilder.BuildAsync(game, build.Manifest, plan, folder, output, options);

    Console.WriteLine();
    Console.WriteLine(plan.Report);
    Console.WriteLine();
    Console.WriteLine($"Klart: {new FileInfo(output).Length / 1_000_000d:N0} MB, {result.Game.Scripts.Count} skript, External ID Epic = {game.AppName}.");
    if (runtimePack)
        Console.WriteLine("Koppla Runtime Pack till spelet i servern efter importen (det här verktyget känner inte till serverns redistributables).");
    return 0;
}

async Task<int> Verify(string manifestFile, string folder)
{
    var manifest = EpicManifestReader.ReadFile(manifestFile);
    var bad = new List<string>();

    foreach (var file in manifest.Files)
        if (!await EpicDownloader.IsInPlaceAsync(Path.Combine(folder, file.Path), file))
            bad.Add(file.Path);

    Console.WriteLine($"{manifest.BuildVersion}: {manifest.Files.Count - bad.Count} av {manifest.Files.Count} filer stämmer.");

    foreach (var path in bad.Take(20))
        Console.WriteLine($"  saknas eller skiljer sig: {path}");

    return bad.Count == 0 ? 0 : 1;
}

async Task<int> Logout()
{
    if (File.Exists(credentialsFile))
    {
        try { await auth.LogoutAsync(Load()); } catch (EpicApiException) { }
        File.Delete(credentialsFile);
    }

    Console.WriteLine("Utloggad.");
    return 0;
}

async Task<EpicCredentials> Fresh()
{
    var credentials = Load();

    if (credentials.IsExpired(DateTimeOffset.UtcNow))
    {
        credentials = await auth.RefreshAsync(credentials);
        Save(credentials);
    }

    return credentials;
}

async Task<IReadOnlyList<EpicGame>> Games(bool refresh)
{
    if (!refresh && File.Exists(libraryCache))
        return JsonSerializer.Deserialize<List<EpicGame>>(await File.ReadAllTextAsync(libraryCache)) ?? [];

    Console.Error.WriteLine("Läser biblioteket och katalogen …");
    var games = await api.GetGamesAsync(await Fresh());

    Directory.CreateDirectory(configDir);
    await File.WriteAllTextAsync(libraryCache, JsonSerializer.Serialize(games, json));

    return games;
}

async Task<EpicGame> Find(string query)
{
    var games = await Games(refresh: false);

    if (games.Count == 0)
        games = await Games(refresh: true);

    var matches = games.Where(game => game.AppName.Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();

    if (matches.Count == 0)
        matches = games.Where(game => game.Title.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

    return matches.Count switch
    {
        1 => matches[0],
        0 => throw new InvalidOperationException($"Hittade inget spel som '{query}'."),
        _ => throw new InvalidOperationException($"'{query}' passar {matches.Count} spel: {string.Join(", ", matches.Take(6).Select(game => $"{game.Title} ({game.AppName})"))}"),
    };
}

async Task<GameBuild> Build(EpicGame game)
{
    if (game.BuildVersion is null)
        throw new InvalidOperationException($"{game.Title} har ingen Windows-build att ladda ner.");

    var credentials = await Fresh();
    var location = await api.GetManifestLocationAsync(credentials, game.Namespace, game.CatalogItemId, game.AppName);
    return await api.DownloadManifestAsync(location);
}

EpicCredentials Load()
{
    if (!File.Exists(credentialsFile))
        throw new InvalidOperationException("Inte inloggad – kör 'login' först.");

    return JsonSerializer.Deserialize<EpicCredentials>(File.ReadAllText(credentialsFile))
           ?? throw new InvalidDataException("Inloggningsfilen går inte att läsa – kör 'login' igen.");
}

void Save(EpicCredentials credentials)
{
    Directory.CreateDirectory(configDir);
    File.WriteAllText(credentialsFile, JsonSerializer.Serialize(credentials, json));

    if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(credentialsFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
}

static void TryOpen(string url)
{
    try
    {
        Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? url : "xdg-open", OperatingSystem.IsWindows() ? "" : url)
        {
            UseShellExecute = OperatingSystem.IsWindows(),
            RedirectStandardError = !OperatingSystem.IsWindows(),
            RedirectStandardOutput = !OperatingSystem.IsWindows(),
        });
    }
    catch (Exception)
    {
        // No browser to open; the address is printed above.
    }
}
