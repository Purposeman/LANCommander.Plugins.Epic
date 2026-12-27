using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LANCommander.Epic.Auth;
using LANCommander.Epic.Library;
using LANCommander.Epic.Manifests;

namespace LANCommander.Epic.Api;

/// <summary>Where a build's manifest is, and what is needed to read it and its chunks.</summary>
/// <param name="ManifestUrls">The manifest's addresses, one per CDN, each with its query.</param>
/// <param name="BaseUrls">The addresses chunks are downloaded from, one per CDN.</param>
/// <param name="Sha1">SHA-1 of the manifest file.</param>
/// <param name="Secrets">Keys for an encrypted manifest and its chunks, by key id.</param>
/// <param name="Preloaded">True for a build released ahead of its date, which may not be playable yet.</param>
public sealed record ManifestLocation(
    IReadOnlyList<string> ManifestUrls,
    IReadOnlyList<string> BaseUrls,
    string Sha1,
    IReadOnlyDictionary<string, string> Secrets,
    bool Preloaded);

/// <summary>A downloaded manifest and where its chunks come from.</summary>
public sealed record GameBuild(EpicManifest Manifest, byte[] ManifestData, ManifestLocation Location);

/// <summary>
/// The launcher's services: the account's library, the catalog, and a build's manifest.
/// Calls are made as the launcher makes them (<c>legendary/api/egs.py</c>).
/// </summary>
public sealed class EpicLauncherClient(HttpClient http)
{
    /// <summary>The live builds of every app the account can install on <paramref name="platform"/>.</summary>
    public async Task<IReadOnlyList<EpicAsset>> GetAssetsAsync(EpicCredentials credentials, string platform = "Windows", CancellationToken cancellationToken = default)
    {
        using var request = EpicHttp.Get(
            $"https://{EpicHttp.LauncherHost}/launcher/api/public/assets/{Uri.EscapeDataString(platform)}?label=Live",
            credentials.AccessToken);

        var answer = await EpicHttp.SendAsync(http, request, "Reading the library", cancellationToken);

        return (answer as JsonArray ?? []).Select(EpicAsset.FromJson).OfType<EpicAsset>().ToList();
    }

    /// <summary>Everything the account owns, installable or not: namespace, catalog item and app name.</summary>
    public async Task<IReadOnlyList<JsonNode>> GetLibraryItemsAsync(EpicCredentials credentials, CancellationToken cancellationToken = default)
    {
        var records = new List<JsonNode>();
        string? cursor = null;

        do
        {
            var url = $"https://{EpicHttp.LibraryHost}/library/api/public/items?includeMetadata=true" +
                      (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");

            using var request = EpicHttp.Get(url, credentials.AccessToken);
            var answer = await EpicHttp.SendAsync(http, request, "Reading the library", cancellationToken);

            if (answer["records"] is JsonArray page)
                records.AddRange(page.OfType<JsonNode>().Select(record => record.DeepClone()));

            cursor = (string?)answer["responseMetadata"]?["nextCursor"];
        }
        while (cursor is { Length: > 0 });

        return records;
    }

    /// <summary>A catalog item: title, description, images, DLC, and the attributes the flags come from.</summary>
    public async Task<JsonNode?> GetCatalogItemAsync(
        EpicCredentials credentials,
        string ns,
        string catalogItemId,
        string country = "US",
        string locale = "en",
        CancellationToken cancellationToken = default)
    {
        using var request = EpicHttp.Get(
            $"https://{EpicHttp.CatalogHost}/catalog/api/shared/namespace/{Uri.EscapeDataString(ns)}/bulk/items" +
            $"?id={Uri.EscapeDataString(catalogItemId)}&includeDLCDetails=true&includeMainGameDetails=true" +
            $"&country={Uri.EscapeDataString(country)}&locale={Uri.EscapeDataString(locale)}",
            credentials.AccessToken);

        var answer = await EpicHttp.SendAsync(http, request, "Reading the catalog", cancellationToken);

        return answer[catalogItemId]?.DeepClone();
    }

    /// <summary>
    /// The account's library as games: every installable app with its catalog item, then what
    /// the account owns without a build to download, flagged so.
    /// </summary>
    public async Task<IReadOnlyList<EpicGame>> GetGamesAsync(
        EpicCredentials credentials,
        int parallelism = 8,
        CancellationToken cancellationToken = default)
    {
        var assets = await GetAssetsAsync(credentials, cancellationToken: cancellationToken);
        var records = await GetLibraryItemsAsync(credentials, cancellationToken);

        var installable = assets.Select(asset => asset.AppName).ToHashSet(StringComparer.Ordinal);

        // Owned without a Windows build; Unreal Engine content (namespace "ue") is not a game.
        var others = records
            .Select(record => ((string?)record["appName"], (string?)record["namespace"], (string?)record["catalogItemId"]))
            .Where(item => item is ({ Length: > 0 }, { Length: > 0 }, { Length: > 0 }) && item.Item2 != "ue" && !installable.Contains(item.Item1!))
            .DistinctBy(item => item.Item1)
            .ToList();

        var games = new System.Collections.Concurrent.ConcurrentBag<EpicGame>();

        var work = assets.Where(asset => asset.Namespace != "ue")
            .Select(asset => (asset.AppName, asset.Namespace, asset.CatalogItemId, Asset: (EpicAsset?)asset))
            .Concat(others.Select(item => (item.Item1!, item.Item2!, item.Item3!, Asset: (EpicAsset?)null)));

        await Parallel.ForEachAsync(
            work,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallelism), CancellationToken = cancellationToken },
            async (item, token) =>
            {
                var catalog = await GetCatalogItemAsync(credentials, item.Item2, item.Item3, cancellationToken: token);

                games.Add(catalog is null
                    ? new EpicGame
                    {
                        AppName = item.Item1,
                        Title = item.Item1,
                        Namespace = item.Item2,
                        CatalogItemId = item.Item3,
                        BuildVersion = item.Asset?.BuildVersion,
                        Flags = item.Asset is null ? [EpicGameFlag.NotInstallable] : [],
                    }
                    : EpicGame.FromCatalog(catalog, item.Asset, item.Item1));
            });

        return games.OrderBy(game => game.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Where the live build's manifest is.</summary>
    public async Task<ManifestLocation> GetManifestLocationAsync(
        EpicCredentials credentials,
        string ns,
        string catalogItemId,
        string appName,
        string platform = "Windows",
        CancellationToken cancellationToken = default)
    {
        using var request = EpicHttp.Get(
            $"https://{EpicHttp.LauncherHost}/launcher/api/public/assets/v2/platform/{Uri.EscapeDataString(platform)}" +
            $"/namespace/{Uri.EscapeDataString(ns)}/catalogItem/{Uri.EscapeDataString(catalogItemId)}" +
            $"/app/{Uri.EscapeDataString(appName)}/label/Live",
            credentials.AccessToken);

        var answer = await EpicHttp.SendAsync(http, request, "Finding the build", cancellationToken);
        return ParseManifestLocation(answer);
    }

    /// <summary>Reads the manifest API's answer.</summary>
    public static ManifestLocation ParseManifestLocation(JsonNode answer)
    {
        if (answer["elements"] is not JsonArray { Count: > 0 } elements || elements[0] is not JsonObject element)
            throw new EpicApiException("Finding the build: Epic gave no build.", body: answer.ToJsonString());

        var urls = new List<string>();
        var bases = new List<string>();

        foreach (var manifest in element["manifests"] as JsonArray ?? [])
        {
            if ((string?)manifest?["uri"] is not { Length: > 0 } uri)
                continue;

            var baseUrl = uri[..uri.LastIndexOf('/')];

            if (!bases.Contains(baseUrl))
                bases.Add(baseUrl);

            var query = manifest["queryParams"] is JsonArray parameters && parameters.Count > 0
                ? "?" + string.Join('&', parameters.Select(p => $"{(string?)p?["name"]}={(string?)p?["value"]}"))
                : "";

            urls.Add(uri + query);
        }

        if (urls.Count == 0)
            throw new EpicApiException("Finding the build: Epic gave no manifest address.", body: answer.ToJsonString());

        var secrets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (element["secrets"] is JsonObject keys)
            foreach (var (id, key) in keys)
                if ((string?)key is { Length: > 0 } value)
                    secrets[id] = value;

        return new ManifestLocation(
            urls,
            bases,
            (string?)element["hash"] ?? "",
            secrets,
            (bool?)element["isPreloaded"] ?? false);
    }

    /// <summary>Downloads and reads the manifest, trying each CDN in turn.</summary>
    public async Task<GameBuild> DownloadManifestAsync(ManifestLocation location, CancellationToken cancellationToken = default)
    {
        var failures = new List<string>();

        foreach (var url in location.ManifestUrls)
        {
            try
            {
                using var request = EpicHttp.Get(url, accessToken: null);
                using var response = await http.SendAsync(request, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    failures.Add($"{new Uri(url).Host}: {(int)response.StatusCode}");
                    continue;
                }

                var data = await response.Content.ReadAsByteArrayAsync(cancellationToken);

                if (location.Sha1.Length > 0 && !Convert.ToHexStringLower(SHA1.HashData(data)).Equals(location.Sha1, StringComparison.OrdinalIgnoreCase))
                {
                    failures.Add($"{new Uri(url).Host}: damaged");
                    continue;
                }

                return new GameBuild(EpicManifestReader.Read(data, location.Secrets), data, location);
            }
            catch (HttpRequestException ex)
            {
                failures.Add($"{new Uri(url).Host}: {ex.Message}");
            }
        }

        throw new EpicApiException($"Downloading the manifest failed on every CDN ({string.Join("; ", failures)}).");
    }
}
