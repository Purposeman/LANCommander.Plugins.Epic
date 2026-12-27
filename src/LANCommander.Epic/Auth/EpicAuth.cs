using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LANCommander.Epic.Api;

namespace LANCommander.Epic.Auth;

/// <summary>A signed-in Epic account.</summary>
/// <param name="AccountId">Epic's id for the account.</param>
/// <param name="DisplayName">The name it shows.</param>
/// <param name="AccessToken">The token requests are signed with.</param>
/// <param name="ExpiresOn">When the access token stops working.</param>
/// <param name="RefreshToken">The token a new access token is got with.</param>
/// <param name="RefreshExpiresOn">When the refresh token stops working; then the account must sign in again.</param>
public sealed record EpicCredentials(
    string AccountId,
    string? DisplayName,
    string AccessToken,
    DateTimeOffset ExpiresOn,
    string RefreshToken,
    DateTimeOffset RefreshExpiresOn)
{
    /// <summary>True when the access token has run out, or soon will.</summary>
    public bool IsExpired(DateTimeOffset now, TimeSpan? margin = null) =>
        now >= ExpiresOn - (margin ?? TimeSpan.FromMinutes(5));

    /// <summary>True when the refresh token has run out too.</summary>
    public bool CanRefresh(DateTimeOffset now) => now < RefreshExpiresOn;
}

/// <summary>
/// Signing in as the Epic Games Launcher does in a browser: Epic's login page ends on a small
/// JSON answer holding an authorization code, which is pasted back.
/// </summary>
public static partial class EpicLogin
{
    /// <summary>The page to sign in on.</summary>
    public static string LoginUrl { get; } =
        "https://www.epicgames.com/id/login?redirectUrl=" +
        Uri.EscapeDataString($"https://www.epicgames.com/id/api/redirect?clientId={EpicHttp.ClientId}&responseType=code");

    /// <summary>
    /// The authorization code in what was pasted: the JSON answer the page shows, the address
    /// it ended on, or the code itself.
    /// </summary>
    public static string? ParseCode(string? pasted)
    {
        if (string.IsNullOrWhiteSpace(pasted))
            return null;

        var text = pasted.Trim();

        if (text.StartsWith('{'))
        {
            try
            {
                if (JsonNode.Parse(text)?["authorizationCode"] is JsonValue value && value.TryGetValue<string>(out var code) && code.Length > 0)
                    return code;

                return null;
            }
            catch (JsonException)
            {
            }
        }

        if (CodeField().Match(text) is { Success: true } field)
            return field.Groups[1].Value;

        if (CodeParameter().Match(text) is { Success: true } parameter)
            return parameter.Groups[1].Value;

        return BareCode().IsMatch(text) ? text : null;
    }

    [GeneratedRegex("\"authorizationCode\"\\s*:\\s*\"([0-9a-fA-F]+)\"")]
    private static partial Regex CodeField();

    [GeneratedRegex("[?&]code=([0-9a-fA-F]+)")]
    private static partial Regex CodeParameter();

    [GeneratedRegex("^[0-9a-fA-F]{16,64}$")]
    private static partial Regex BareCode();
}

/// <summary>Exchanges, refreshes and ends Epic sign-ins.</summary>
public sealed class EpicAuthClient(HttpClient http, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Signs in with the authorization code from the login page.</summary>
    public Task<EpicCredentials> ExchangeCodeAsync(string authorizationCode, CancellationToken cancellationToken = default) =>
        TokenAsync(
            [new("grant_type", "authorization_code"), new("code", authorizationCode), new("token_type", "eg1")],
            "Signing in",
            cancellationToken);

    /// <summary>Gets a new access token.</summary>
    public Task<EpicCredentials> RefreshAsync(EpicCredentials credentials, CancellationToken cancellationToken = default) =>
        TokenAsync(
            [new("grant_type", "refresh_token"), new("refresh_token", credentials.RefreshToken), new("token_type", "eg1")],
            "Renewing the sign-in",
            cancellationToken);

    /// <summary>The credentials as they are, or renewed when the access token is running out.</summary>
    public async Task<EpicCredentials> EnsureFreshAsync(EpicCredentials credentials, CancellationToken cancellationToken = default) =>
        credentials.IsExpired(_time.GetUtcNow()) ? await RefreshAsync(credentials, cancellationToken) : credentials;

    /// <summary>Ends the session on Epic's side.</summary>
    public async Task LogoutAsync(EpicCredentials credentials, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            $"https://{EpicHttp.OAuthHost}/account/api/oauth/sessions/kill/{Uri.EscapeDataString(credentials.AccessToken)}");

        request.Headers.TryAddWithoutValidation("User-Agent", EpicHttp.UserAgent);
        request.Headers.TryAddWithoutValidation("Authorization", $"bearer {credentials.AccessToken}");

        using var response = await http.SendAsync(request, cancellationToken);
        // An expired session is ended already.
    }

    private async Task<EpicCredentials> TokenAsync(IEnumerable<KeyValuePair<string, string>> form, string what, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{EpicHttp.OAuthHost}/account/api/oauth/token")
        {
            Content = new FormUrlEncodedContent(form),
        };

        request.Headers.TryAddWithoutValidation("User-Agent", EpicHttp.UserAgent);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($"{EpicHttp.ClientId}:{EpicHttp.ClientSecret}")));

        var answer = await EpicHttp.SendAsync(http, request, what, cancellationToken);
        var now = _time.GetUtcNow();

        return new EpicCredentials(
            EpicHttp.RequiredString(answer, what, "account_id"),
            (string?)answer["displayName"],
            EpicHttp.RequiredString(answer, what, "access_token"),
            When(answer["expires_at"]) ?? now.AddSeconds((double?)answer["expires_in"] ?? 7200),
            EpicHttp.RequiredString(answer, what, "refresh_token"),
            When(answer["refresh_expires_at"]) ?? now.AddSeconds((double?)answer["refresh_expires"] ?? 28800));
    }

    private static DateTimeOffset? When(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && DateTimeOffset.TryParse(text, out var when) ? when : null;
}
