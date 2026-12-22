#nullable enable

using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

using Rampastring.Tools;

namespace ClientCore.CnCNetAccounts;

/// <summary>
/// Talks to the lobby API. See Docs/AccountSessions.md for what the server has to provide.
/// </summary>
public sealed class HttpAccountSessionSource : IAccountSessionSource
{
    private const string LIST_ENDPOINT = "sessions";
    private const string CHECK_IN_ENDPOINT = "session";
    private const long MAX_RESPONSE_SIZE = 2 * 1024 * 1024;

    // Not in .NET Framework's HttpStatusCode
    private const HttpStatusCode UNPROCESSABLE_ENTITY = (HttpStatusCode)422;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient httpClient;
    private readonly string baseUrl;
    private readonly Func<string?> getToken;
    private readonly Func<Task<string?>> getFreshTokenAsync;

    private bool isUnavailable;

    /// <param name="baseUrl">The address of the lobby API. Must be valid according to <see cref="IsValidUrl"/>.</param>
    /// <param name="getToken">Gets the token of the account login, or null without a login.</param>
    /// <param name="getFreshTokenAsync">Like <paramref name="getToken"/>, but renews the login first if that's due.</param>
    /// <param name="handler">Replaces the network in tests.</param>
    public HttpAccountSessionSource(string baseUrl, Func<string?> getToken, Func<Task<string?>> getFreshTokenAsync, HttpMessageHandler? handler = null)
    {
        if (!IsValidUrl(baseUrl))
            throw new ArgumentException("The address of the lobby API must start with https://", nameof(baseUrl));

        this.baseUrl = baseUrl.TrimEnd('/') + '/';
        this.getToken = getToken;
        this.getFreshTokenAsync = getFreshTokenAsync;

        handler ??= new HttpClientHandler
        {
            // A redirect could send the login to another server
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        httpClient = new HttpClient(handler)
        {
            Timeout = RequestTimeout,
            MaxResponseContentBufferSize = MAX_RESPONSE_SIZE
        };
    }

    /// <summary>
    /// Whether the address can be used. The connection must be encrypted, because it carries the account login
    /// and because the client trusts the list. A server on the same computer is fine for testing.
    /// </summary>
    public static bool IsValidUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    public async Task<AccountSessionList?> GetSessionsAsync(CancellationToken cancellationToken)
    {
        (HttpStatusCode? statusCode, string body) = await SendAsync(HttpMethod.Get, LIST_ENDPOINT, null, null, cancellationToken)
            .ConfigureAwait(false);

        if (statusCode != HttpStatusCode.OK)
        {
            LogUnavailable($"status code {statusCode?.ToString("D") ?? "none"}");
            return null;
        }

        try
        {
            AccountSessionList list = AccountSessionList.Parse(body);
            isUnavailable = false;

            return list;
        }
        catch (JsonException ex)
        {
            LogUnavailable(ex.Message);
            return null;
        }
    }

    public async Task<CheckInResult> CheckInAsync(LobbyIdentity player, string account, CancellationToken cancellationToken)
    {
        string? token = await getFreshTokenAsync().ConfigureAwait(false);

        if (string.IsNullOrEmpty(token))
            return new CheckInResult(CheckInStatus.LoginExpired);

        string json = JsonSerializer.Serialize(new CheckInRequestJson
        {
            Nickname = player.Nickname,
            Account = account,
            Ident = player.Ident,
            Hostname = player.Hostname
        });

        (HttpStatusCode? statusCode, string body) = await SendAsync(HttpMethod.Post, CHECK_IN_ENDPOINT, json, token, cancellationToken)
            .ConfigureAwait(false);

        CheckInResponseJson response = ParseCheckInResponse(body);

        switch (statusCode)
        {
            case HttpStatusCode.OK:
                return new CheckInResult(CheckInStatus.Accepted, null, ToTimeSpan(response.RefreshAfter), ToTimeSpan(response.ExpiresIn));

            case HttpStatusCode.Unauthorized:
                Logger.Log("Account sessions: the server doesn't accept the login anymore.");

                // The login can have been renewed while this request was on its way
                return new CheckInResult(token == getToken() ? CheckInStatus.LoginExpired : CheckInStatus.Unavailable);

            case HttpStatusCode.Forbidden:
            case HttpStatusCode.Conflict:
            case UNPROCESSABLE_ENTITY:
                Logger.Log($"Account sessions: the server refused the check-in: {response.Message}");
                return new CheckInResult(CheckInStatus.Refused, response.Message);

            default:
                return new CheckInResult(CheckInStatus.Unavailable);
        }
    }

    public async Task EndSessionAsync(LobbyIdentity player)
    {
        // Read before the first await, because the caller can log out right after this call
        string? token = getToken();

        if (string.IsNullOrEmpty(token))
            return;

        string json = JsonSerializer.Serialize(new CheckInRequestJson
        {
            Nickname = player.Nickname,
            Ident = player.Ident,
            Hostname = player.Hostname
        });

        // If this fails, the server drops the connection from the list when it expires
        await Task.Run(() => SendAsync(HttpMethod.Delete, CHECK_IN_ENDPOINT, json, token, CancellationToken.None)).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a request.
    /// </summary>
    /// <returns>The response, or no status code if the server couldn't be reached.</returns>
    private async Task<(HttpStatusCode? StatusCode, string Body)> SendAsync(HttpMethod method, string endpoint, string? json, string? token,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(method, baseUrl + endpoint);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (token != null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            if (json != null)
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            return (response.StatusCode, body);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogUnavailable(ex.Message);
            return (null, string.Empty);
        }
    }

    /// <summary>
    /// Logs the first problem only. The client keeps trying, which would fill the log.
    /// </summary>
    private void LogUnavailable(string reason)
    {
        if (isUnavailable)
            return;

        isUnavailable = true;
        Logger.Log($"Account sessions: the list of logged-in players is unavailable: {reason}");
    }

    private static CheckInResponseJson ParseCheckInResponse(string body)
    {
        try
        {
            return JsonSerializer.Deserialize<CheckInResponseJson>(body) ?? new CheckInResponseJson();
        }
        catch (JsonException)
        {
            return new CheckInResponseJson();
        }
    }

    private static TimeSpan? ToTimeSpan(int seconds) => seconds > 0 ? TimeSpan.FromSeconds(seconds) : null;

    private sealed class CheckInRequestJson
    {
        [JsonPropertyName("nick")]
        public string? Nickname { get; set; }

        [JsonPropertyName("account")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Account { get; set; }

        [JsonPropertyName("ident")]
        public string? Ident { get; set; }

        [JsonPropertyName("host")]
        public string? Hostname { get; set; }
    }

    private sealed class CheckInResponseJson
    {
        [JsonPropertyName("refresh_after")]
        public int RefreshAfter { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }
    }
}
