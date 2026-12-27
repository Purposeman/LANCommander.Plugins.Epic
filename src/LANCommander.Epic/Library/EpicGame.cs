using System.Text.Json.Nodes;
using LANCommander.Epic.Manifests;

namespace LANCommander.Epic.Library;

/// <summary>What the launcher's asset list says about an installable app: its live build.</summary>
/// <param name="AppName">The app's name, which the store uses as its id.</param>
/// <param name="Namespace">The catalog namespace it belongs to.</param>
/// <param name="CatalogItemId">Its catalog item.</param>
/// <param name="BuildVersion">The live build; an imported game with another one has an update.</param>
public sealed record EpicAsset(string AppName, string Namespace, string CatalogItemId, string BuildVersion)
{
    /// <summary>Reads an entry of <c>/launcher/api/public/assets/{platform}</c>.</summary>
    public static EpicAsset? FromJson(JsonNode? node) =>
        (string?)node?["appName"] is { Length: > 0 } appName
        && (string?)node["namespace"] is { Length: > 0 } ns
        && (string?)node["catalogItemId"] is { Length: > 0 } item
            ? new EpicAsset(appName, ns, item, (string?)node["buildVersion"] ?? "")
            : null;
}

/// <summary>Why a game may not work once imported. Flags inform; nothing is left out of the library for them.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<EpicGameFlag>))]
public enum EpicGameFlag
{
    /// <summary>Epic's DRM: the game wants an ownership token from the launcher at every start.</summary>
    OwnershipToken,

    /// <summary>The game is run by another store's launcher, such as Ubisoft Connect or the EA app.</summary>
    ThirdPartyLauncher,

    /// <summary>Epic has not approved the game for playing offline.</summary>
    NotOffline,

    /// <summary>The game checks with Epic that the player may run it.</summary>
    AccessControl,

    /// <summary>The game ships an anti-cheat (EasyAntiCheat, BattlEye), which may need its own service or refuse Proton.</summary>
    AntiCheat,

    /// <summary>The game uses Epic Online Services; some such games want the launcher's sign-in to start.</summary>
    EpicOnlineServices,

    /// <summary>The game has no build for Windows to download.</summary>
    NotInstallable,
}

/// <summary>A game or DLC in an Epic library: the catalog's description of it and its live build.</summary>
public sealed record EpicGame
{
    /// <summary>The app name, the store's id for it.</summary>
    public required string AppName { get; init; }

    /// <summary>Its title.</summary>
    public required string Title { get; init; }

    /// <summary>The catalog namespace.</summary>
    public required string Namespace { get; init; }

    /// <summary>The catalog item.</summary>
    public required string CatalogItemId { get; init; }

    /// <summary>The live build, or null when there is none to download.</summary>
    public string? BuildVersion { get; init; }

    /// <summary>The catalog item of the game it extends, when this is a DLC.</summary>
    public string? MainGameItemId { get; init; }

    /// <summary>True for a DLC.</summary>
    public bool IsDlc => MainGameItemId is not null;

    public string? Developer { get; init; }
    public string? Description { get; init; }

    /// <summary>The folder the launcher would install it in.</summary>
    public string? FolderName { get; init; }

    /// <summary>The store a third-party launcher belongs to, such as <c>UbisoftConnect</c> or <c>Origin</c>.</summary>
    public string? ThirdPartyStore { get; init; }

    /// <summary>Extra arguments the store adds to the build's own.</summary>
    public string? AdditionalCommandLine { get; init; }

    /// <summary>Images by type (<c>DieselGameBox</c>, <c>DieselGameBoxTall</c>, <c>Thumbnail</c>…).</summary>
    public IReadOnlyDictionary<string, string> Images { get; init; } = new Dictionary<string, string>();

    /// <summary>The catalog's custom attributes, as given.</summary>
    public IReadOnlyDictionary<string, string> Attributes { get; init; } = new Dictionary<string, string>();

    /// <summary>The DLC listed for it in the catalog, by catalog item id.</summary>
    public IReadOnlyList<string> DlcItemIds { get; init; } = [];

    /// <summary>Why it may not work once imported, from the catalog alone.</summary>
    public IReadOnlyList<EpicGameFlag> Flags { get; init; } = [];

    /// <summary>Builds a game from its asset and its catalog item (<c>…/bulk/items</c>).</summary>
    public static EpicGame FromCatalog(JsonNode catalogItem, EpicAsset? asset, string? appName = null)
    {
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (catalogItem["customAttributes"] is JsonObject custom)
            foreach (var (key, value) in custom)
                if ((string?)value?["value"] is { } text)
                    attributes[key] = text;

        var images = new Dictionary<string, string>();

        if (catalogItem["keyImages"] is JsonArray keyImages)
            foreach (var image in keyImages)
                if ((string?)image?["type"] is { Length: > 0 } type && (string?)image["url"] is { Length: > 0 } url)
                    images.TryAdd(type, url);

        var dlc = catalogItem["dlcItemList"] is JsonArray dlcList
            ? dlcList.Select(item => (string?)item?["id"]).OfType<string>().ToList()
            : [];

        var thirdParty = attributes.GetValueOrDefault("ThirdPartyManagedApp") is { Length: > 0 } app
            ? app
            : attributes.GetValueOrDefault("ThirdPartyManagedProvider") is { Length: > 0 } provider ? provider : null;

        var flags = new HashSet<EpicGameFlag>();

        if (Is(attributes, "OwnershipToken", "true"))
            flags.Add(EpicGameFlag.OwnershipToken);
        if (thirdParty is not null)
            flags.Add(EpicGameFlag.ThirdPartyLauncher);
        if (Is(attributes, "CanRunOffline", "false"))
            flags.Add(EpicGameFlag.NotOffline);
        if (Is(attributes, "UseAccessControl", "true"))
            flags.Add(EpicGameFlag.AccessControl);
        if (asset is null)
            flags.Add(EpicGameFlag.NotInstallable);

        return new EpicGame
        {
            AppName = asset?.AppName ?? appName ?? (string?)catalogItem["id"] ?? "",
            Title = (string?)catalogItem["title"] ?? asset?.AppName ?? appName ?? "",
            Namespace = asset?.Namespace ?? (string?)catalogItem["namespace"] ?? "",
            CatalogItemId = asset?.CatalogItemId ?? (string?)catalogItem["id"] ?? "",
            BuildVersion = asset?.BuildVersion,
            MainGameItemId = (string?)catalogItem["mainGameItem"]?["id"],
            Developer = (string?)catalogItem["developer"],
            Description = (string?)catalogItem["description"],
            FolderName = attributes.GetValueOrDefault("FolderName"),
            ThirdPartyStore = thirdParty,
            AdditionalCommandLine = attributes.GetValueOrDefault("AdditionalCommandline"),
            Images = images,
            Attributes = attributes,
            DlcItemIds = dlc,
            Flags = [.. flags.Order()],
        };
    }

    private static bool Is(Dictionary<string, string> attributes, string key, string value) =>
        attributes.TryGetValue(key, out var actual) && string.Equals(actual.Trim(), value, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Flags only a game's files can tell.</summary>
public static class EpicManifestFlags
{
    private static readonly string[] AntiCheat = ["easyanticheat", "battleye", "beservice", "beclient"];

    /// <summary>The flags a build's files raise: an anti-cheat, Epic Online Services, a third-party launcher's files.</summary>
    public static IReadOnlySet<EpicGameFlag> Scan(EpicManifest manifest)
    {
        var flags = new HashSet<EpicGameFlag>();

        foreach (var file in manifest.Files)
        {
            var name = Path.GetFileName(file.Path).ToLowerInvariant();

            if (AntiCheat.Any(name.StartsWith))
                flags.Add(EpicGameFlag.AntiCheat);

            if (name.StartsWith("eossdk-") || name == "libeossdk-linux-shipping.so")
                flags.Add(EpicGameFlag.EpicOnlineServices);

            if (name is "uplayinstaller.exe" or "uplaylaunch.exe")
                flags.Add(EpicGameFlag.ThirdPartyLauncher);
        }

        return flags;
    }
}
