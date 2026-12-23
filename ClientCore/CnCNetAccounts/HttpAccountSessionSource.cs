#nullable enable

using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Rampastring.Tools;

namespace ClientCore.CnCNetAccounts;

/// <summary>
/// Talks to the lobby API, the server that knows which lobby connections are logged in to a CnCNet account.
/// See Docs/AccountSessions.md for what it has to provide.
/// Failures are reported through the return value. The methods only throw when the request is canceled.
/// </summary>
/// <param name="baseUrl">The address of the lobby API. Must be valid according to <see cref="IsValidUrl"/>.</param>
/// <param name="getToken">Gets the token of the account login, or null without a login.</param>
/// <param name="getFreshTokenAsync">Like <paramref name="getToken"/>, but renews the login first if that's due.</param>
public sealed class HttpAccountSessionSource(string baseUrl, Func<string?> getToken, Func<Task<string?>> getFreshTokenAsync)
{
    private const string LIST_ENDPOINT = "sessions";
    private const string CHECK_IN_ENDPOINT = "session";

    // Not in .NET Framework's HttpStatusCode
    private const HttpStatusCode UNPROCESSABLE_ENTITY = (HttpStatusCode)422;

    private readonly HttpClient httpClient = new HttpClient(new HttpClientHandler
    {
        // A redirect could send the login to another server
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 2 * 1024 * 1024
    };

    private bool isUnavailable;

    /// <summary>
    /// Whether the address can be used. The connection must be encrypted, because it carries the account login
    /// and because the client trusts the list. A server on the same computer is fine for testing.
    /// </summary>
    public static bool IsValidUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    /// <summary>Gets the list of connections that are logged in right now, or null if that fails. This needs no login.</summary>
    public async Task<AccountSessionList?> GetSessionsAsync(CancellationToken cancellationToken)
    {
        (HttpStatusCode? statusCode, string body) = await SendAsync(HttpMethod.Get, LIST_ENDPOINT, null, null, cancellationToken).ConfigureAwait(false);

        try
        {
            if (statusCode == HttpStatusCode.OK)
            {
                AccountSessionList list = AccountSessionList.Parse(body);
                isUnavailable = false;

                return list;
            }

            LogUnavailable($"status code {statusCode:D}");
        }
        catch (JsonException ex)
        {
            LogUnavailable(ex.Message);
        }

        return null;
    }

    /// <summary>Reports that the local player uses this lobby connection.</summary>
    /// <param name="player">The local player's connection, as others in the lobby see it.</param>
    /// <param name="account">The account nickname that the player chose. The nickname in the lobby can have added underscores.</param>
    public async Task<CheckInResult> CheckInAsync(LobbyIdentity player, string account, CancellationToken cancellationToken)
    {
        string? token = await getFreshTokenAsync().ConfigureAwait(false);

        if (string.IsNullOrEmpty(token))
            return new CheckInResult(CheckInStatus.LoginExpired);

        string json = JsonSerializer.Serialize(new { nick = player.Nickname, account, ident = player.Ident, host = player.Hostname });

        (HttpStatusCode? statusCode, string body) = await SendAsync(HttpMethod.Post, CHECK_IN_ENDPOINT, json, token, cancellationToken).ConfigureAwait(false);
        CheckInResponseJson? response = ParseCheckInResponse(body);

        switch (statusCode)
        {
            case HttpStatusCode.OK:
                return new CheckInResult(CheckInStatus.Accepted, null, ToTimeSpan(response?.RefreshAfter), ToTimeSpan(response?.ExpiresIn));

            case HttpStatusCode.Unauthorized:
                Logger.Log("Account sessions: the server doesn't accept the login anymore.");

                // The login can have been renewed while this request was on its way
                return new CheckInResult(token == getToken() ? CheckInStatus.LoginExpired : CheckInStatus.Unavailable);

            case HttpStatusCode.Forbidden:
            case HttpStatusCode.Conflict:
            case UNPROCESSABLE_ENTITY:
                Logger.Log($"Account sessions: the server refused the check-in: {response?.Message}");
                return new CheckInResult(CheckInStatus.Refused, response?.Message);

            default:
                return new CheckInResult(CheckInStatus.Unavailable);
        }
    }

    /// <summary>
    /// Takes the local player off the list. The login that is active when this is called is used, so it's safe to log out right afterwards.
    /// </summary>
    public async Task EndSessionAsync(LobbyIdentity player)
    {
        // Read before the first await, because the caller can log out right after this call
        string? token = getToken();

        if (string.IsNullOrEmpty(token))
            return;

        string json = JsonSerializer.Serialize(new { nick = player.Nickname, ident = player.Ident, host = player.Hostname });

        // If this fails, the server drops the connection from the list when it expires
        await Task.Run(() => SendAsync(HttpMethod.Delete, CHECK_IN_ENDPOINT, json, token, CancellationToken.None)).ConfigureAwait(false);
    }

    /// <summary>Sends a request. Returns the response, or no status code if the server couldn't be reached.</summary>
    private async Task<(HttpStatusCode? StatusCode, string Body)> SendAsync(HttpMethod method, string endpoint, string? json, string? token,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(method, baseUrl.TrimEnd('/') + '/' + endpoint);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (token != null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            if (json != null)
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

            return (response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogUnavailable(ex.Message);
            return (null, string.Empty);
        }
    }

    /// <summary>Logs the first problem only. The client keeps trying, which would fill the log.</summary>
    private void LogUnavailable(string reason)
    {
        if (!isUnavailable)
            Logger.Log($"Account sessions: the list of logged-in players is unavailable: {reason}");

        isUnavailable = true;
    }

    private static CheckInResponseJson? ParseCheckInResponse(string body)
    {
        try
        {
            return JsonSerializer.Deserialize<CheckInResponseJson>(body, AccountSessionList.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static TimeSpan? ToTimeSpan(int? seconds) => seconds > 0 ? TimeSpan.FromSeconds(seconds.Value) : null;

    private sealed record CheckInResponseJson(int RefreshAfter, int ExpiresIn, string? Message);
}
