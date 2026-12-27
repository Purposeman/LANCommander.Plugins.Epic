using System.Collections.Concurrent;
using LANCommander.Epic.Api;
using LANCommander.Epic.Auth;
using LANCommander.Plugins.Epic.Storage;
using Microsoft.Extensions.Logging;

namespace LANCommander.Plugins.Epic.Api;

/// <summary>An account can't be used until it is linked again.</summary>
public sealed class EpicSignInException(string message) : Exception(message);

/// <summary>
/// Hands out credentials whose access token is good to use, refreshing it when it is about to
/// expire, and notes an account whose sign-in Epic has stopped accepting.
/// </summary>
public sealed class EpicSessionManager(EpicAccountStore accounts, EpicAuthClient auth, ILogger<EpicSessionManager> logger)
{
    // Static, because the manager is created per use; refreshes for one account are serialized.
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Locks = new();

    /// <exception cref="EpicSignInException">The account has to be linked again.</exception>
    public async Task<EpicCredentials> GetCredentialsAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        var gate = Locks.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken);

        try
        {
            var account = accounts.Get(accountId)
                          ?? throw new EpicSignInException("That Epic account is no longer linked.");

            if (account.NeedsReauthentication)
                throw new EpicSignInException($"Epic account {account.Name} has to be linked again.");

            var credentials = accounts.GetCredentials(accountId);

            if (credentials is null)
            {
                accounts.MarkNeedsReauthentication(accountId, "The stored sign-in could not be read.");

                throw new EpicSignInException($"Epic account {account.Name} has to be linked again.");
            }

            if (credentials.AccessToken.Length > 0 && !credentials.IsExpired(DateTimeOffset.UtcNow))
                return credentials;

            if (!credentials.CanRefresh(DateTimeOffset.UtcNow))
            {
                accounts.MarkNeedsReauthentication(accountId, "The sign-in has expired.");

                throw new EpicSignInException($"The sign-in of Epic account {account.Name} has expired. Link it again on the Accounts page.");
            }

            try
            {
                var refreshed = await auth.RefreshAsync(credentials, cancellationToken);

                accounts.UpdateCredentials(accountId, refreshed);

                return refreshed;
            }
            catch (EpicApiException exception) when (exception.IsUnauthorized || exception.StatusCode is System.Net.HttpStatusCode.BadRequest)
            {
                logger.LogWarning("Epic refused to refresh the sign-in of {Name}: {Message}", account.Name, exception.Message);

                accounts.MarkNeedsReauthentication(accountId, exception.Message);

                throw new EpicSignInException($"Epic no longer accepts the sign-in of {account.Name}. Link it again on the Accounts page.");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Runs a call with fresh credentials. If Epic answers that it doesn't accept them, the account
    /// is marked to be linked again.
    /// </summary>
    public async Task<T> CallAsync<T>(Guid accountId, Func<EpicCredentials, Task<T>> call, CancellationToken cancellationToken = default)
    {
        var credentials = await GetCredentialsAsync(accountId, cancellationToken);

        try
        {
            return await call(credentials);
        }
        catch (EpicApiException exception) when (exception.IsUnauthorized)
        {
            accounts.MarkNeedsReauthentication(accountId, exception.Message);

            throw new EpicSignInException($"Epic no longer accepts the sign-in of {credentials.DisplayName ?? credentials.AccountId}. Link it again on the Accounts page.");
        }
    }
}
