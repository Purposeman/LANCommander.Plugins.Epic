using System.Collections.Concurrent;
using LANCommander.Epic.Api;
using LANCommander.Epic.Auth;
using LANCommander.Epic.Library;
using LANCommander.Plugins.Epic.Storage;
using Microsoft.Extensions.Logging;

namespace LANCommander.Plugins.Epic.Api;

/// <summary>A game an account owns, with the build Epic currently serves.</summary>
public sealed record EpicOwnedGame(Guid AccountId, EpicGame Game)
{
    public string AppName => Game.AppName;
    public string Namespace => Game.Namespace;
    public string CatalogItemId => Game.CatalogItemId;
    public string Title => Game.Title;

    /// <summary>Wide artwork for the list, else the tall box or the thumbnail.</summary>
    public string? ImageUrl => Image("DieselGameBox") ?? Image("DieselGameBoxWide") ?? Image("Thumbnail") ?? Image("DieselGameBoxTall");

    public string? Developer => Game.Developer;

    /// <summary>The build version Epic serves now, for telling an update; null when there is none.</summary>
    public string? LiveVersionId => Game.BuildVersion;

    public bool IsDlc => Game.IsDlc;
    public IReadOnlyList<EpicGameFlag> Flags => Game.Flags;

    /// <summary>True when Epic has a build of it to download.</summary>
    public bool Installable => !Game.Flags.Contains(EpicGameFlag.NotInstallable);

    private string? Image(string type) => Game.Images.TryGetValue(type, out var url) && url.Length > 0 ? url : null;
}

/// <summary>Keeps each account's library for a few minutes.</summary>
public sealed class EpicLibraryCache(TimeProvider? time = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, (DateTimeOffset ReadOn, IReadOnlyList<EpicOwnedGame> Games)> _libraries = new();

    /// <summary>Raised after an account's library is read or forgotten. May be raised on any thread.</summary>
    public event Action? Changed;

    public bool TryGet(Guid accountId, out IReadOnlyList<EpicOwnedGame> games)
    {
        if (_libraries.TryGetValue(accountId, out var cached) && _time.GetUtcNow() - cached.ReadOn < Lifetime)
        {
            games = cached.Games;
            return true;
        }

        games = [];
        return false;
    }

    public void Set(Guid accountId, IReadOnlyList<EpicOwnedGame> games)
    {
        _libraries[accountId] = (_time.GetUtcNow(), games);
        Changed?.Invoke();
    }

    public DateTimeOffset? ReadOn(Guid accountId)
        => _libraries.TryGetValue(accountId, out var cached) && _time.GetUtcNow() - cached.ReadOn < Lifetime ? cached.ReadOn : null;

    public int? Count(Guid accountId) => TryGet(accountId, out var games) ? games.Count : null;

    public int? DistinctCount()
    {
        var now = _time.GetUtcNow();
        var current = _libraries.Values.Where(cached => now - cached.ReadOn < Lifetime).ToList();

        return current.Count == 0 ? null : current.SelectMany(cached => cached.Games).Select(game => game.AppName).Distinct().Count();
    }

    /// <summary>A game from any kept library, e.g. for its artwork.</summary>
    public EpicOwnedGame? Find(string appName)
        => string.IsNullOrEmpty(appName)
            ? null
            : _libraries.Values.SelectMany(cached => cached.Games).FirstOrDefault(game => game.AppName == appName);

    /// <summary>A game from any kept library by its catalog item, e.g. a DLC's game.</summary>
    public EpicOwnedGame? FindByCatalogItem(string? catalogItemId)
        => string.IsNullOrEmpty(catalogItemId)
            ? null
            : _libraries.Values.SelectMany(cached => cached.Games).FirstOrDefault(game => game.CatalogItemId == catalogItemId);

    public void Invalidate(Guid accountId)
    {
        if (_libraries.TryRemove(accountId, out _))
            Changed?.Invoke();
    }
}

/// <summary>Reads the games linked accounts own, with their current versions.</summary>
public sealed class EpicLibraryService(
    EpicLauncherClient api,
    EpicSessionManager sessions,
    EpicAccountStore accounts,
    EpicLibraryCache cache)
{
    /// <summary>
    /// One account's games, or every linked account's when <paramref name="accountId"/> is null. A
    /// game owned on more than one account is listed once.
    /// </summary>
    public async Task<(IReadOnlyList<EpicOwnedGame> Games, IReadOnlyList<string> Problems)> GetOwnedGamesAsync(
        Guid? accountId, bool refresh, CancellationToken cancellationToken = default)
    {
        var games = new List<EpicOwnedGame>();
        var seen = new HashSet<string>();
        var problems = new List<string>();

        foreach (var account in accounts.GetAll().Where(account => accountId is null || account.Id == accountId))
        {
            if (account.NeedsReauthentication)
            {
                problems.Add($"{account.Name} has to be linked again.");
                continue;
            }

            if (refresh)
                cache.Invalidate(account.Id);

            if (!cache.TryGet(account.Id, out var owned))
            {
                try
                {
                    owned = await sessions.CallAsync(account.Id, async credentials =>
                    {
                        var library = await api.GetGamesAsync(credentials, cancellationToken: cancellationToken);

                        return (IReadOnlyList<EpicOwnedGame>)library.Select(game => new EpicOwnedGame(account.Id, game)).ToList();
                    }, cancellationToken);

                    cache.Set(account.Id, owned);
                }
                catch (Exception exception) when (exception is EpicSignInException or EpicApiException or HttpRequestException)
                {
                    problems.Add($"Could not read the library of {account.Name}: {exception.Message}");
                    continue;
                }
            }

            games.AddRange(owned.Where(game => seen.Add(game.AppName)));
        }

        return (games.OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase).ToList(), problems);
    }
}

/// <summary>Links an account from what an administrator pastes back after signing in.</summary>
public sealed class EpicAccountLinker(
    EpicAuthClient auth,
    EpicAccountStore accounts,
    ILogger<EpicAccountLinker> logger)
{
    /// <exception cref="ArgumentException">Nothing that looks like a code was pasted.</exception>
    /// <exception cref="EpicApiException">Epic refused the code.</exception>
    public async Task<EpicAccount> LinkAsync(string pasted, CancellationToken cancellationToken = default)
    {
        var code = EpicLogin.ParseCode(pasted)
                   ?? throw new ArgumentException(
                       "Paste what Epic's page shows after you sign in. It contains \"authorizationCode\".");

        var credentials = await auth.ExchangeCodeAsync(code, cancellationToken);
        var (account, replaced) = accounts.Link(credentials);

        // Linking the same account again starts a new session; end the old one.
        if (replaced is not null && replaced.RefreshToken != credentials.RefreshToken)
            await LogoutQuietlyAsync(replaced, cancellationToken);

        return account;
    }

    /// <summary>Unlinks an account and ends its session at Epic.</summary>
    public async Task UnlinkAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var credentials = accounts.GetCredentials(accountId);

        accounts.Remove(accountId);

        if (credentials is not null)
            await LogoutQuietlyAsync(credentials, cancellationToken);
    }

    private async Task LogoutQuietlyAsync(EpicCredentials credentials, CancellationToken cancellationToken)
    {
        try
        {
            await auth.LogoutAsync(credentials, cancellationToken);
        }
        catch (Exception exception) when (exception is EpicApiException or HttpRequestException)
        {
            // An unused session runs out by itself.
            logger.LogWarning("Could not end the Epic session of {Name}: {Message}", credentials.DisplayName ?? credentials.AccountId, exception.Message);
        }
    }
}
