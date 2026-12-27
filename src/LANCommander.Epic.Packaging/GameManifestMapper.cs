using LANCommander.Epic.Library;
using LANCommander.Epic.Manifests;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Helpers;
using Sdk = LANCommander.SDK.Models.Manifest;

namespace LANCommander.Epic.Packaging;

/// <summary>Builds the LANCommander game manifest from an Epic game and its build.</summary>
public static class GameManifestMapper
{
    /// <summary>
    /// Provider name recorded against the game's Epic id: its app name, the id the launcher,
    /// Legendary and Heroic know it by (<c>fe6c485736bc4ed48c835290ce48099b</c> for Delores).
    /// </summary>
    public const string ExternalIdProvider = "Epic";

    /// <summary>Maps <paramref name="game"/> at the build in <paramref name="manifest"/>.</summary>
    /// <param name="platform">The server platform, matched by name; "Windows" when not given.</param>
    public static Sdk.Game Map(EpicGame game, EpicManifest manifest, string? platform = null)
    {
        var title = (string.IsNullOrWhiteSpace(game.Title) ? game.AppName : game.Title).Trim();

        var result = new Sdk.Game
        {
            Id = Guid.NewGuid(),
            ManifestVersion = VersionHelper.GetCurrentVersion().ToString(),
            Title = title,
            SortTitle = ToSortTitle(title),
            Version = manifest.BuildVersion,
            DirectoryName = DirectoryName(game.FolderName is { Length: > 0 } folder ? folder : title),
            Description = game.Description?.Trim() ?? "",
            Type = game.IsDlc ? GameType.Expansion : GameType.MainGame,
        };

        result.Platforms.Add(new Sdk.Platform { Name = string.IsNullOrWhiteSpace(platform) ? "Windows" : platform.Trim() });
        result.ExternalIds.Add(new Sdk.GameExternalId { Provider = ExternalIdProvider, ExternalId = game.AppName });

        if (!string.IsNullOrWhiteSpace(game.Developer))
            result.Developers.Add(new Sdk.Company { Name = game.Developer.Trim() });

        if (!game.IsDlc && manifest.LaunchExe.Length > 0)
        {
            var exe = manifest.LaunchExe.Replace('\\', '/').TrimStart('/');
            var folderOfExe = exe.Contains('/') ? exe[..exe.LastIndexOf('/')] : "";

            result.Actions.Add(new Sdk.Action
            {
                Name = title,
                // Forward slashes: the Linux launcher only translates those.
                Path = "{InstallDir}/" + exe,
                Arguments = manifest.LaunchCommand.Trim(),
                // As the Epic launcher and Legendary start it: from the program's own folder
                WorkingDirectory = folderOfExe.Length > 0 ? "{InstallDir}/" + folderOfExe : "{InstallDir}",
                Type = ActionType.Primary,
                SortOrder = 0,
                Platforms = RuntimePlatform.Windows,
            });
        }

        return result;
    }

    /// <summary>Moves a leading article to the end so titles sort as a reader expects.</summary>
    public static string ToSortTitle(string title)
    {
        foreach (var article in (string[])["The ", "A ", "An "])
            if (title.StartsWith(article, StringComparison.OrdinalIgnoreCase) && title.Length > article.Length)
                return $"{title[article.Length..]}, {title[..(article.Length - 1)]}";

        return title;
    }

    /// <summary>A folder name the game can be installed under on any platform.</summary>
    public static string DirectoryName(string title)
    {
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*', '™', '®']));
        var name = new string(title.Where(c => !invalid.Contains(c) && !char.IsControl(c)).ToArray()).Trim().TrimEnd('.');

        return name.Length > 0 ? name : "Game";
    }
}
