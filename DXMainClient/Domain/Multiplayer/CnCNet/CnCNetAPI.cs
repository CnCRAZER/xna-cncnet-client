using ClientCore;
using ClientCore.Extensions;
using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Rampastring.Tools;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;

#nullable enable

namespace DTAClient.Domain.Multiplayer.CnCNet
{
    public class CnCNetAPI
    {
        public event EventHandler? AccountUpdated;
        // Registration URL is separate (web)
        public const string API_REGISTER_URL = "https://ladder.cncnet.org/auth/register";

        // The server's limits for new nicknames
        public const int MIN_NICKNAME_LENGTH = 3;
        public const int MAX_NICKNAME_LENGTH = 11;

        private const string API_AUTH_LOGIN = "auth/login";
        // Official API: GET /api/v1/auth/refresh (auth: Bearer <JWT>)
        private const string API_AUTH_REFRESH = "auth/refresh";
        // Official API: POST /api/v1/player/usernames (auth: Bearer <JWT>)
        private const string API_PLAYER_USERNAMES = "player/usernames";
        // Official API: POST /api/v1/player/create (auth: Bearer <JWT>)
        private const string API_PLAYER_CREATE = "player/create";
        // Official API: POST /api/v1/player/status (auth: Bearer <JWT>)
        private const string API_PLAYER_STATUS = "player/status";

        private static string ApiBaseUrl
        {
            get
            {
                string url = ClientConfiguration.Instance.CnCNetApiUrl;
                if (!url.EndsWith("/"))
                    url += "/";
                return url;
            }
        }

        public string? Nickname { get; set; }
        public string? AuthToken { get; private set; }
        public bool IsAuthed { get; private set; }

        public List<AuthPlayer> Accounts { get; private set; } = new List<AuthPlayer>();
        public string? ErrorMessage { get; private set; }

        private const int REQUEST_TIMEOUT = 10000; // In milliseconds

        // The server's logins last 24 hours
        private static readonly TimeSpan TokenRenewalAge = TimeSpan.FromHours(12);

        private readonly object tokenLocker = new object();
        private DateTime tokenReceivedAt;

        // Not the Quick Match client's key: renewing or logging out here would end that client's login too
        private const string tokenPath = "SOFTWARE\\CnCNet\\XNAClient";
        private static string TokenFilePath => SafePath.CombineFilePath(ProgramConstants.ClientUserFilesPath, "access.token");

        private static readonly HttpClient httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMilliseconds(REQUEST_TIMEOUT)
        };

        public CnCNetAPI() { }

        private static CnCNetAPI? _instance;
        public static CnCNetAPI Instance
        {
            get
            {
                if (_instance == null)
                {
                    _instance = new CnCNetAPI();
                }
                return _instance;
            }
        }

        /// <summary>
        /// Whether there is a saved login that <see cref="InitializeAccountAsync"/> can try to restore.
        /// </summary>
        public bool HasSavedLogin => !string.IsNullOrEmpty(ReadAuthToken());

        /// <summary>
        /// Restores and renews the saved login, if there is one, and retrieves the latest account data.
        /// This method is safe to call from a background thread, but not while another call is running.
        /// </summary>
        public async Task InitializeAccountAsync()
        {
            SetAuthToken(ReadAuthToken());
            if (string.IsNullOrEmpty(AuthToken))
                return;

            // The server only renews a login that hasn't expired yet, and it stops accepting the old token right away
            AuthTokenResponse? renewedToken = await RequestAsync<AuthTokenResponse>(HttpMethod.Get, API_AUTH_REFRESH);
            if (string.IsNullOrEmpty(renewedToken?.Token))
                return;

            SetAuthToken(renewedToken.Token);
            WriteAuthToken(renewedToken.Token);

            IsAuthed = await GetAccountsAsync();
        }

        /// <summary>
        /// Gets the token of the current login for a request in the background. Renews the login first
        /// if it would end soon, so that a client that stays open doesn't lose it.
        /// </summary>
        /// <returns>The token, or null if the user isn't logged in.</returns>
        /// <remarks>
        /// Unlike other requests, a failed renewal doesn't log out. The old login may still work.
        /// </remarks>
        public async Task<string?> GetFreshTokenAsync()
        {
            string? oldToken;

            lock (tokenLocker)
            {
                oldToken = AuthToken;

                if (string.IsNullOrEmpty(oldToken) || DateTime.UtcNow - tokenReceivedAt < TokenRenewalAge)
                    return oldToken;
            }

            string? newToken = await RenewTokenAsync(oldToken);

            lock (tokenLocker)
            {
                // The user can have logged out in the meantime
                if (AuthToken == oldToken && !string.IsNullOrEmpty(newToken))
                {
                    SetAuthToken(newToken);

                    if (ReadAuthToken() == oldToken)
                        WriteAuthToken(newToken);
                }

                return AuthToken;
            }
        }

        private static async Task<string?> RenewTokenAsync(string token)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, ApiBaseUrl + API_AUTH_REFRESH);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

                using HttpResponseMessage response = await httpClient.SendAsync(request);

                if (response.IsSuccessStatusCode)
                    return JsonConvert.DeserializeObject<AuthTokenResponse>(await response.Content.ReadAsStringAsync())?.Token;

                Logger.Log($"CnCNetAPI: Renewing the login failed with status code {(int)response.StatusCode}.");
            }
            catch (Exception ex)
            {
                Logger.Log("CnCNetAPI: Renewing the login failed: " + ex.Message);
            }

            return null;
        }

        private void SetAuthToken(string? token)
        {
            lock (tokenLocker)
            {
                AuthToken = token;
                tokenReceivedAt = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// Used to login and get Auth Token.
        /// </summary>
        public async Task<bool> LoginAsync(string email, string password, bool stayLoggedIn)
        {
            var form = new Dictionary<string, string>
            {
                ["email"] = email,
                ["password"] = password
            };

            AuthTokenResponse? authToken = await RequestAsync<AuthTokenResponse>(HttpMethod.Post, API_AUTH_LOGIN, form, authenticated: false);
            if (authToken == null)
                return false;

            SetAuthToken(authToken.Token);

            if (!await GetAccountsAsync())
                return false;

            IsAuthed = true;

            // Without a saved token the login lasts until the client closes
            if (stayLoggedIn)
                WriteAuthToken(AuthToken ?? string.Empty);
            else
                ClearAuthToken();

            return true;
        }

        public void Logout()
        {
            lock (tokenLocker)
            {
                ClearAuthToken();
                SetAuthToken(string.Empty);
            }

            IsAuthed = false;
            Accounts.Clear();
        }

        private string ReadAuthToken()
        {
            try
            {
#if NETFRAMEWORK
                RegistryKey key = Registry.CurrentUser.OpenSubKey(tokenPath);
                if (key != null)
                {
                    string token = key.GetValue("accessToken", "").ToString();
                    key.Close();
                    return token;
                }
                return string.Empty;
#else
                if (OperatingSystem.IsWindows())
                {
                    RegistryKey? key = Registry.CurrentUser.OpenSubKey(tokenPath);
                    if (key != null)
                    {
                        string token = key.GetValue("accessToken", "")?.ToString() ?? string.Empty;
                        key.Close();
                        return token;
                    }

                    return string.Empty;
                }
                // Non-Windows: read from file under Client user files
                var fi = SafePath.GetFile(TokenFilePath);
                if (fi.Exists)
                    return File.ReadAllText(fi.FullName).Trim();
                return string.Empty;
#endif
            }
            catch { return string.Empty; }
        }

        private void WriteAuthToken(string token)
        {
            try
            {
#if NETFRAMEWORK
                RegistryKey key = Registry.CurrentUser.CreateSubKey(tokenPath);
                key.SetValue("accessToken", token ?? string.Empty);
                key.Close();
#else
                if (OperatingSystem.IsWindows())
                {
                    RegistryKey key = Registry.CurrentUser.CreateSubKey(tokenPath);
                    key.SetValue("accessToken", token ?? string.Empty);
                    key.Close();
                }
                else
                {
                    // Ensure directory exists
                    DirectoryInfo dir = SafePath.GetDirectory(ProgramConstants.ClientUserFilesPath);
                    if (!dir.Exists) dir.Create();
                    File.WriteAllText(TokenFilePath, token ?? string.Empty);
                }
#endif
            }
            catch { }
        }

        private void ClearAuthToken()
        {
            try
            {
#if NETFRAMEWORK
                RegistryKey key = Registry.CurrentUser.CreateSubKey(tokenPath);
                key.SetValue("accessToken", "");
                key.Close();
#else
                if (OperatingSystem.IsWindows())
                {
                    RegistryKey key = Registry.CurrentUser.CreateSubKey(tokenPath);
                    key.SetValue("accessToken", "");
                    key.Close();
                }
                else
                {
                    var fi = SafePath.GetFile(TokenFilePath);
                    if (fi.Exists) fi.Delete();
                }
#endif
            }
            catch { }
        }

        /// <summary>
        /// Creates a new player nickname on the CnCNet ladder.
        /// Uses the ladder abbreviation from ClientConfiguration (defaults to "custom").
        /// </summary>
        public async Task<bool> CreatePlayerAsync(string username)
        {
            if (await SendRequestAsync(HttpMethod.Post, API_PLAYER_CREATE, GetPlayerForm(username)) == null)
                return false;

            return await GetAccountsAsync();
        }

        /// <summary>
        /// Makes sure the nickname is active on the ladder this month. Nicknames start every month inactive.
        /// </summary>
        /// <returns>False if the server refused, for example because the user already has the maximum number of active nicknames.</returns>
        public async Task<bool> ActivatePlayerAsync(string username)
        {
            // The status endpoint is a toggle that deactivates an active nickname,
            // so check the current status right before using it.
            if (!await GetAccountsAsync())
                return false;

            if (Accounts.Any(player => player.Active && player.Username == username))
                return true;

            return await SendRequestAsync(HttpMethod.Post, API_PLAYER_STATUS, GetPlayerForm(username)) != null;
        }

        /// <summary>
        /// Gets all nicknames of the account on the ladder, active ones first.
        /// </summary>
        public async Task<bool> GetAccountsAsync()
        {
            var form = new Dictionary<string, string>
            {
                ["ladderAbbrev"] = ClientConfiguration.Instance.CnCNetLadderAbbrev
            };

            List<AuthPlayer>? players = await RequestAsync<List<AuthPlayer>>(HttpMethod.Post, API_PLAYER_USERNAMES, form);
            if (players == null)
                return false;

            // The server can hold the same nickname more than once for an account
            Accounts = players
                .Where(player => !string.IsNullOrEmpty(player.Username))
                .OrderByDescending(player => player.Active)
                .GroupBy(player => player.Username, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();

            AccountUpdated?.Invoke(this, EventArgs.Empty);

            return true;
        }

        private static Dictionary<string, string> GetPlayerForm(string username) => new Dictionary<string, string>
        {
            ["username"] = username,
            ["ladderAbbrev"] = ClientConfiguration.Instance.CnCNetLadderAbbrev
        };

        /// <summary>
        /// Sends a request to the API and parses the JSON response.
        /// </summary>
        /// <returns>The parsed response, or null if the request failed. <see cref="ErrorMessage"/> then says why.</returns>
        private async Task<T?> RequestAsync<T>(HttpMethod method, string endpoint,
            Dictionary<string, string>? form = null, bool authenticated = true) where T : class
        {
            string? body = await SendRequestAsync(method, endpoint, form, authenticated);
            if (body == null)
                return null;

            T? response = null;

            try
            {
                response = JsonConvert.DeserializeObject<T>(body);
            }
            catch (JsonException ex)
            {
                Logger.Log($"CnCNetAPI: Failed to parse the response from {endpoint}: {ex.Message}");
            }

            if (response == null)
                ErrorMessage = "The CnCNet server sent an unexpected response. Please try again later.".L10N("Client:CnCNet:ApiUnexpectedResponse");

            return response;
        }

        /// <summary>
        /// Sends a request to the API. If the server no longer accepts the login, this also logs out.
        /// </summary>
        /// <returns>The response body, or null if the request failed. <see cref="ErrorMessage"/> then says why.</returns>
        private async Task<string?> SendRequestAsync(HttpMethod method, string endpoint,
            Dictionary<string, string>? form = null, bool authenticated = true)
        {
            try
            {
                using var request = new HttpRequestMessage(method, ApiBaseUrl + endpoint);

                // Without this the server answers an expired login with a redirect to its web login page
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                if (authenticated)
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AuthToken);

                if (form != null)
                    request.Content = new FormUrlEncodedContent(form);

                using HttpResponseMessage response = await httpClient.SendAsync(request);
                string body = await response.Content.ReadAsStringAsync();

                if (response.IsSuccessStatusCode)
                    return body;

                Logger.Log($"CnCNetAPI: {endpoint} failed with status code {(int)response.StatusCode}.");

                if (response.StatusCode == HttpStatusCode.Unauthorized && authenticated)
                {
                    Logout();
                    ErrorMessage = "Your session has expired. Please log in again.".L10N("Client:CnCNet:CreatePlayerUnauthorized");
                }
                else
                {
                    ErrorMessage = GetErrorMessage(response.StatusCode, body);
                }
            }
            catch (TaskCanceledException)
            {
                Logger.Log($"CnCNetAPI: {endpoint} timed out.");
                ErrorMessage = "The CnCNet server did not respond in time. Please try again later.".L10N("Client:CnCNet:ApiTimeout");
            }
            catch (Exception ex)
            {
                Logger.Log($"CnCNetAPI: {endpoint} failed: {ex}");
                ErrorMessage = string.Format("Connection failed: {0}".L10N("Client:CnCNet:ApiConnectionFailed"), ex.Message);
            }

            return null;
        }

        private static string GetErrorMessage(HttpStatusCode statusCode, string body) => statusCode switch
        {
            HttpStatusCode.Unauthorized => "You have entered an incorrect email or password.".L10N("Client:CnCNet:LoginInvalidCredentials"),
            HttpStatusCode.NotFound => "Login service endpoint not found. Please verify CnCNetApiUrl points to the API base (e.g. https://ladder.cncnet.org/api/v1/).".L10N("Client:CnCNet:LoginEndpointNotFound"),
            _ => GetServerMessage(body) ?? string.Format("An error occurred, status code: {0}".L10N("Client:CnCNet:ApiErrorStatusCode"), (int)statusCode)
        };

        /// <summary>
        /// Gets the text the server wants to show to the user from an error response.
        /// </summary>
        private static string? GetServerMessage(string body)
        {
            try
            {
                if (JToken.Parse(body) is not JObject error)
                    return null;

                // Most endpoints send {"message": "..."}, login validation sends {"email": ["..."]}
                JToken? message = error["message"] ?? error.PropertyValues().OfType<JArray>().FirstOrDefault()?.FirstOrDefault();

                return message?.Type == JTokenType.String ? message.Value<string>() : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    public class AuthTokenResponse
    {
        [JsonProperty("token")]
        public string? Token { get; set; }
    }

    public class AuthPlayer
    {
        [JsonProperty("username")]
        public string? Username { get; set; }

        /// <summary>Whether the nickname is active on the ladder this month.</summary>
        [JsonProperty("active")]
        public bool Active { get; set; }
    }
}
