using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LANCommander.Epic.Api;

/// <summary>Something Epic's services answered that could not be used.</summary>
public sealed class EpicApiException(string message, HttpStatusCode? statusCode = null, string? body = null, Exception? inner = null)
    : Exception(message, inner)
{
    /// <summary>The HTTP status, when there was an answer.</summary>
    public HttpStatusCode? StatusCode { get; } = statusCode;

    /// <summary>The start of the answer, for the log.</summary>
    public string? Body { get; } = body is { Length: > 2000 } ? body[..2000] : body;

    /// <summary>Epic's error code (<c>errors.com.epicgames…</c>), when it gave one.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>True when the sign-in is no longer accepted.</summary>
    public bool IsUnauthorized => StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                                  || ErrorCode is "errors.com.epicgames.account.auth_token.invalid_refresh_token"
                                      or "errors.com.epicgames.common.oauth.invalid_token";
}

/// <summary>
/// The hosts, client and headers the Epic Games Launcher uses, as Legendary
/// (<c>legendary/api/egs.py</c>) has them.
/// </summary>
public static class EpicHttp
{
    /// <summary>The launcher's user agent.</summary>
    public const string UserAgent = "UELauncher/11.0.1-14907503+++Portal+Release-Live Windows/10.0.19041.1.256.64bit";

    /// <summary>The launcher's OAuth client (launcherAppClient2).</summary>
    public const string ClientId = "34a02cf8f4414e29b15921876da36f9a";

    /// <summary>Its secret, which is the same in every copy of the launcher.</summary>
    public const string ClientSecret = "daafbccc737745039dffe53d94fc76cf";

    public const string OAuthHost = "account-public-service-prod03.ol.epicgames.com";
    public const string LauncherHost = "launcher-public-service-prod06.ol.epicgames.com";
    public const string CatalogHost = "catalog-public-service-prod06.ol.epicgames.com";
    public const string LibraryHost = "library-service.live.use1a.on.epicgames.com";

    internal static HttpRequestMessage Get(string url, string? accessToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

        if (accessToken is not null)
            request.Headers.TryAddWithoutValidation("Authorization", $"bearer {accessToken}");

        return request;
    }

    internal static async Task<JsonNode> SendAsync(HttpClient http, HttpRequestMessage request, string what, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;

        try
        {
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new EpicApiException($"{what}: could not reach Epic ({ex.Message}).", inner: ex);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            JsonNode? json = null;

            try
            {
                json = text.Length > 0 ? JsonNode.Parse(text) : null;
            }
            catch (JsonException)
            {
            }

            var errorCode = json is JsonObject error ? (string?)error["errorCode"] : null;

            if (!response.IsSuccessStatusCode || errorCode is not null)
            {
                var message = json is JsonObject withMessage && (string?)withMessage["errorMessage"] is { Length: > 0 } reason
                    ? reason
                    : $"{(int)response.StatusCode} {response.ReasonPhrase}";

                throw new EpicApiException($"{what}: Epic answered {message}.", response.StatusCode, text) { ErrorCode = errorCode };
            }

            return json ?? throw new EpicApiException($"{what}: the answer could not be read.", response.StatusCode, text);
        }
    }

    internal static string RequiredString(JsonNode? node, string what, string name) =>
        node?[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0
            ? text
            : throw new EpicApiException($"{what}: the answer has no {name}.", body: node?.ToJsonString());
}
