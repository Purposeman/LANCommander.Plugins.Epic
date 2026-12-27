using LANCommander.Epic.Auth;
using Microsoft.AspNetCore.DataProtection;

namespace LANCommander.Plugins.Epic.Storage;

/// <summary>A linked Epic account, as the UI sees it. Carries no tokens. <c>UserId</c> is Epic's account id.</summary>
public sealed record EpicAccount(
    Guid Id,
    string UserId,
    string Name,
    DateTimeOffset LinkedOn,
    bool NeedsReauthentication,
    string? LastError);

/// <summary>An account as it is written to disk, with its tokens encrypted.</summary>
public sealed record StoredEpicAccount
{
    public Guid Id { get; init; }
    public string UserId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public DateTimeOffset LinkedOn { get; init; }
    public bool NeedsReauthentication { get; init; }
    public string? LastError { get; init; }

    public string ProtectedAccessToken { get; init; } = string.Empty;
    public string ProtectedRefreshToken { get; init; } = string.Empty;
    public DateTimeOffset AccessTokenExpiresOn { get; init; }
    public DateTimeOffset RefreshTokenExpiresOn { get; init; }
}

/// <summary>
/// Keeps the linked Epic accounts and their tokens. As in the GOG plugin, tokens are encrypted
/// with a key ring of the plugin's own beside its state, so they survive restarts and container
/// rebuilds for as long as the data directory does.
/// </summary>
public sealed class EpicAccountStore
{
    private const string Purpose = "LANCommander.Plugins.Epic.Tokens";

    private readonly EpicPluginPaths _paths;
    private readonly IDataProtector _protector;
    private readonly Lock _lock = new();
    private List<StoredEpicAccount>? _accounts;

    public EpicAccountStore(EpicPluginPaths paths)
        : this(paths, DataProtectionProvider.Create(new DirectoryInfo(paths.Keys)))
    {
    }

    public EpicAccountStore(EpicPluginPaths paths, IDataProtectionProvider protection)
    {
        _paths = paths;
        _protector = protection.CreateProtector(Purpose);
    }

    /// <summary>Raised after any account is added, changed or removed.</summary>
    public event Action? Changed;

    public IReadOnlyList<EpicAccount> GetAll()
    {
        lock (_lock)
            return Accounts.Select(ToAccount).OrderBy(account => account.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public EpicAccount? Get(Guid id)
    {
        lock (_lock)
            return Accounts.FirstOrDefault(account => account.Id == id) is { } stored ? ToAccount(stored) : null;
    }

    /// <summary>Links an account, or replaces the credentials of one already linked.</summary>
    /// <returns>The account, and the credentials it had before (to end that session), if any.</returns>
    public (EpicAccount Account, EpicCredentials? Replaced) Link(EpicCredentials credentials)
    {
        EpicAccount linked;
        EpicCredentials? replaced;

        lock (_lock)
        {
            var existing = Accounts.FirstOrDefault(account => account.UserId == credentials.AccountId);
            replaced = existing is null ? null : Unprotect(existing);

            var stored = Protect(new StoredEpicAccount
            {
                Id = existing?.Id ?? Guid.NewGuid(),
                UserId = credentials.AccountId,
                Name = string.IsNullOrWhiteSpace(credentials.DisplayName) ? credentials.AccountId : credentials.DisplayName,
                LinkedOn = existing?.LinkedOn ?? DateTimeOffset.UtcNow,
            }, credentials);

            Replace(existing, stored);
            linked = ToAccount(stored);
        }

        Changed?.Invoke();

        return (linked, replaced);
    }

    /// <summary>An account's credentials, or null when it is not linked or they can't be read.</summary>
    public EpicCredentials? GetCredentials(Guid id)
    {
        lock (_lock)
            return Accounts.FirstOrDefault(account => account.Id == id) is { } stored ? Unprotect(stored) : null;
    }

    /// <summary>Stores a refreshed access token, clearing any earlier failure.</summary>
    public void UpdateCredentials(Guid id, EpicCredentials credentials)
    {
        lock (_lock)
        {
            var existing = Accounts.FirstOrDefault(account => account.Id == id);

            if (existing is null)
                return;

            Replace(existing, Protect(existing with { NeedsReauthentication = false, LastError = null }, credentials));
        }

        Changed?.Invoke();
    }

    /// <summary>Records that Epic no longer accepts an account's sign-in.</summary>
    public void MarkNeedsReauthentication(Guid id, string reason)
    {
        lock (_lock)
        {
            var existing = Accounts.FirstOrDefault(account => account.Id == id);

            if (existing is null)
                return;

            Replace(existing, existing with { NeedsReauthentication = true, LastError = reason });
        }

        Changed?.Invoke();
    }

    public bool Remove(Guid id)
    {
        lock (_lock)
        {
            if (Accounts.RemoveAll(account => account.Id == id) == 0)
                return false;

            Save();
        }

        Changed?.Invoke();

        return true;
    }

    private List<StoredEpicAccount> Accounts
        => _accounts ??= JsonFile.Read(_paths.Accounts, EpicJsonContext.Default.ListStoredEpicAccount) ?? [];

    private StoredEpicAccount Protect(StoredEpicAccount account, EpicCredentials credentials) => account with
    {
        ProtectedAccessToken = _protector.Protect(credentials.AccessToken),
        ProtectedRefreshToken = _protector.Protect(credentials.RefreshToken),
        AccessTokenExpiresOn = credentials.ExpiresOn,
        RefreshTokenExpiresOn = credentials.RefreshExpiresOn,
    };

    private EpicCredentials? Unprotect(StoredEpicAccount stored)
    {
        if (stored.ProtectedRefreshToken.Length == 0)
            return null;

        try
        {
            return new EpicCredentials(
                stored.UserId,
                stored.Name,
                stored.ProtectedAccessToken.Length == 0 ? "" : _protector.Unprotect(stored.ProtectedAccessToken),
                stored.AccessTokenExpiresOn,
                _protector.Unprotect(stored.ProtectedRefreshToken),
                stored.RefreshTokenExpiresOn);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // The key ring was lost or replaced; the account has to be linked again.
            return null;
        }
    }

    /// <remarks>Called with the lock held.</remarks>
    private void Replace(StoredEpicAccount? existing, StoredEpicAccount replacement)
    {
        if (existing is not null)
            Accounts[Accounts.IndexOf(existing)] = replacement;
        else
            Accounts.Add(replacement);

        Save();
    }

    private void Save() => JsonFile.Write(_paths.Accounts, Accounts, EpicJsonContext.Default.ListStoredEpicAccount);

    private static EpicAccount ToAccount(StoredEpicAccount stored) => new(
        stored.Id,
        stored.UserId,
        stored.Name,
        stored.LinkedOn,
        stored.NeedsReauthentication,
        stored.LastError);
}
