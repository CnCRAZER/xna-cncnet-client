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
using System.Runtime.InteropServices;
using System.Threading.Tasks;

#nullable enable

namespace DTAClient.Domain.Multiplayer.CnCNet
{
    public class CnCNetAPI
    {
        public event EventHandler? AccountUpdated;

        // Registration URL is separate (web). The user can open it if the client can't send the website's forms.
        public static string RegisterUrl => GetUri(WEB_REGISTER).AbsoluteUri;

        // The server's limits for new nicknames
        public const int MIN_NICKNAME_LENGTH = 3;
        public const int MAX_NICKNAME_LENGTH = 11;

        // Endpoints of the official API /api/v1/. All but the login need a Bearer <JWT>.
        private const string API_AUTH_LOGIN = "auth/login";
        private const string API_AUTH_REFRESH = "auth/refresh"; // GET
        private const string API_PLAYER_USERNAMES = "player/usernames"; // POST
        private const string API_PLAYER_CREATE = "player/create"; // POST
        private const string API_PLAYER_STATUS = "player/status"; // POST

        // Forms of the website that runs the API, for what the API can't do
        private const string WEB_REGISTER = "/auth/register";
        private const string WEB_VERIFY_EMAIL = "/account/verify";

        public static CnCNetAPI Instance { get; } = new CnCNetAPI();

        public string? AuthToken { get; private set; }
        public bool IsAuthed { get; private set; }
        public List<AuthPlayer> Accounts { get; private set; } = new List<AuthPlayer>();
        public string? ErrorMessage { get; private set; }

        // The server's logins last 24 hours
        private static readonly TimeSpan TokenRenewalAge = TimeSpan.FromHours(12);

        private readonly object tokenLocker = new object();
        private DateTime tokenReceivedAt;

        // Not the Quick Match client's key: renewing or logging out here would end that client's login too
        private const string tokenPath = "SOFTWARE\\CnCNet\\XNAClient";
        private static string TokenFilePath => SafePath.CombineFilePath(ProgramConstants.ClientUserFilesPath, "access.token");

        private static readonly HttpClient httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        /// <summary>Whether there is a saved login that <see cref="RestoreLogin"/> can try to restore.</summary>
        public bool HasSavedLogin => !string.IsNullOrEmpty(ReadAuthToken());

        /// <summary>
        /// Restores and renews the saved login in the background, if there is one, and retrieves the latest account data.
        /// Don't call this again while it's running.
        /// </summary>
        /// <param name="onFinished">Called in the background when this is done, whether or not the server accepted the login.</param>
        public void RestoreLogin(Action onFinished) => Task.Run(async () =>
        {
            try
            {
                SetAuthToken(ReadAuthToken());

                // The server only renews a login that hasn't expired yet, and it stops accepting the old token right away
                AuthTokenResponse? renewedToken = string.IsNullOrEmpty(AuthToken) ? null
                    : await RequestAsync<AuthTokenResponse>(HttpMethod.Get, API_AUTH_REFRESH);

                if (!string.IsNullOrEmpty(renewedToken?.Token))
                {
                    SetAuthToken(renewedToken!.Token);
                    WriteAuthToken(renewedToken.Token!);
                    IsAuthed = await GetAccountsAsync();
                }
            }
            catch (Exception ex)
            {
                Logger.Log("CnCNet API initialization failed: " + ex.Message);
            }

            onFinished();
        });

        /// <summary>
        /// Gets the token of the current login for a request in the background, or null if the user isn't logged in.
        /// Renews the login first if it would end soon, so that a client that stays open doesn't lose it.
        /// Unlike other requests, a failed renewal doesn't log out. The old login may still work.
        /// </summary>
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
                using HttpRequestMessage request = CreateRequest(HttpMethod.Get, API_AUTH_REFRESH, token);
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

        /// <summary>Used to login and get Auth Token.</summary>
        public async Task<bool> LoginAsync(string email, string password, bool stayLoggedIn)
        {
            var form = new Dictionary<string, string> { ["email"] = email, ["password"] = password };
            AuthTokenResponse? authToken = await RequestAsync<AuthTokenResponse>(HttpMethod.Post, API_AUTH_LOGIN, form, authenticated: false);

            if (authToken == null)
                return false;

            SetAuthToken(authToken.Token);

            if (!await GetAccountsAsync())
                return false;

            IsAuthed = true;

            // Without a saved token the login lasts until the client closes
            WriteAuthToken(stayLoggedIn ? AuthToken : null);

            return true;
        }

        /// <summary>Creates an account like the website's registration form does, and logs in to it.</summary>
        public async Task<bool> RegisterAsync(string name, string email, string password)
        {
            using var handler = new HttpClientHandler();
            using var website = new HttpClient(handler) { Timeout = httpClient.Timeout };

            // The website only accepts a form with the cookies of an earlier visit, and with the token in them as a header
            if (await SendRequestAsync(HttpMethod.Get, WEB_REGISTER, authenticated: false, client: website) == null)
                return false;

            string token = handler.CookieContainer.GetCookies(GetUri(WEB_REGISTER))["XSRF-TOKEN"]?.Value ?? string.Empty;
            website.DefaultRequestHeaders.Add("X-XSRF-TOKEN", Uri.UnescapeDataString(token));

            var form = new Dictionary<string, string>
            {
                ["name"] = name,
                ["email"] = email,
                ["password"] = password,
                ["password_confirmation"] = password
            };

            if (await SendRequestAsync(HttpMethod.Post, WEB_REGISTER, form, authenticated: false, website) == null)
                return false;

            // Asks for the email with the confirmation link. If this fails, the server sends it before the first ranked match.
            await SendRequestAsync(HttpMethod.Post, WEB_VERIFY_EMAIL, authenticated: false, client: website);

            if (await LoginAsync(email, password, stayLoggedIn: true))
                return true;

            ErrorMessage = "Your account was created, but the login failed. Press Cancel and log in.".L10N("Client:CnCNet:RegisteredLoginFailed");

            return false;
        }

        public void Logout()
        {
            lock (tokenLocker)
            {
                WriteAuthToken(null);
                SetAuthToken(string.Empty);
            }

            IsAuthed = false;
            Accounts.Clear();
        }

        private static string ReadAuthToken()
        {
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    using RegistryKey? key = Registry.CurrentUser.OpenSubKey(tokenPath);
                    return key?.GetValue("accessToken")?.ToString() ?? string.Empty;
                }

                // Non-Windows: read from file under Client user files
                return File.Exists(TokenFilePath) ? File.ReadAllText(TokenFilePath).Trim() : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void WriteAuthToken(string? token)
        {
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    using RegistryKey key = Registry.CurrentUser.CreateSubKey(tokenPath);
                    key.SetValue("accessToken", token ?? string.Empty);
                    return;
                }

                if (token == null)
                {
                    File.Delete(TokenFilePath);
                    return;
                }

                // Ensure directory exists
                Directory.CreateDirectory(ProgramConstants.ClientUserFilesPath);
                File.WriteAllText(TokenFilePath, token);
            }
            catch { }
        }

        /// <summary>
        /// Creates a new player nickname on the CnCNet ladder.
        /// Uses the ladder abbreviation from ClientConfiguration (defaults to "custom").
        /// </summary>
        public async Task<bool> CreatePlayerAsync(string username)
            => await SendRequestAsync(HttpMethod.Post, API_PLAYER_CREATE, GetForm(username)) != null && await GetAccountsAsync();

        /// <summary>
        /// Makes sure the nickname is active on the ladder this month. Nicknames start every month inactive.
        /// Returns false if the server refused, for example because the user already has the maximum number of active nicknames
        /// and has played ranked matches with them.
        /// </summary>
        public async Task<bool> ActivatePlayerAsync(string username)
        {
            // The status endpoint is a toggle that deactivates an active nickname, so check the current status right before using it.
            if (!await GetAccountsAsync())
                return false;

            if (Accounts.Any(player => player.Active && player.Username == username) || await TogglePlayerAsync(username))
                return true;

            // Make room for the nickname. The server doesn't deactivate one that has played ranked matches this month.
            string? activeNickname = Accounts.FirstOrDefault(player => player.Active)?.Username;

            return activeNickname != null && await TogglePlayerAsync(activeNickname) && await TogglePlayerAsync(username);
        }

        private async Task<bool> TogglePlayerAsync(string username)
            => await SendRequestAsync(HttpMethod.Post, API_PLAYER_STATUS, GetForm(username)) != null;

        /// <summary>Gets all nicknames of the account on the ladder, active ones first.</summary>
        public async Task<bool> GetAccountsAsync()
        {
            List<AuthPlayer>? players = await RequestAsync<List<AuthPlayer>>(HttpMethod.Post, API_PLAYER_USERNAMES, GetForm());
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

        private static Dictionary<string, string> GetForm(string? username = null)
        {
            var form = new Dictionary<string, string> { ["ladderAbbrev"] = ClientConfiguration.Instance.CnCNetLadderAbbrev };

            if (username != null)
                form.Add("username", username);

            return form;
        }

        /// <summary>Gets the address of an API endpoint, or of a page of the website if the endpoint starts with a slash.</summary>
        private static Uri GetUri(string endpoint) => new Uri(new Uri(ClientConfiguration.Instance.CnCNetApiUrl.TrimEnd('/') + '/'), endpoint);

        private static HttpRequestMessage CreateRequest(HttpMethod method, string endpoint, string? token)
        {
            var request = new HttpRequestMessage(method, GetUri(endpoint));

            // Without this the server answers an expired login with a redirect to its web login page
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (token != null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            return request;
        }

        /// <summary>
        /// Sends a request to the API and parses the JSON response. Returns null if that failed. <see cref="ErrorMessage"/> then says why.
        /// </summary>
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
        /// Sends a request to the API or the website and returns the response body. If the server no longer accepts the login, this also logs out.
        /// Returns null if the request failed. <see cref="ErrorMessage"/> then says why.
        /// </summary>
        private async Task<string?> SendRequestAsync(HttpMethod method, string endpoint,
            Dictionary<string, string>? form = null, bool authenticated = true, HttpClient? client = null)
        {
            try
            {
                using HttpRequestMessage request = CreateRequest(method, endpoint, authenticated ? AuthToken : null);

                if (form != null)
                    request.Content = new FormUrlEncodedContent(form);

                using HttpResponseMessage response = await (client ?? httpClient).SendAsync(request);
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

        /// <summary>Gets the text the server wants to show to the user from an error response.</summary>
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
