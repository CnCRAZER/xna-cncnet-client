#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClientCore.CnCNetAccounts;

/// <summary>
/// The server's list of lobby connections that are logged in to a CnCNet account right now.
/// See Docs/AccountSessions.md for the format.
/// </summary>
public sealed class AccountSessionList
{
    /// <summary>The number of characters of the hexadecimal SHA-256 hash that the server sends.</summary>
    private const int HASH_LENGTH = 32;

    private const int MAX_ACCOUNT_NAME_LENGTH = 30;

    public static AccountSessionList Empty { get; } = new AccountSessionList(new SessionListJson());

    private readonly Dictionary<string, List<SessionJson>> sessionsByNickname
        = new Dictionary<string, List<SessionJson>>(StringComparer.OrdinalIgnoreCase);

    // The player list asks for every visible player in every frame, so each answer is only worked out once.
    private readonly Dictionary<LobbyIdentity, string?> accountsByIdentity = new Dictionary<LobbyIdentity, string?>();

    private AccountSessionList(SessionListJson json)
    {
        if (json.RefreshAfter > 0)
            RefreshAfter = TimeSpan.FromSeconds(json.RefreshAfter);

        foreach (SessionJson session in json.Sessions ?? [])
        {
            if (session == null || !IsValid(session))
                continue;

            if (!sessionsByNickname.TryGetValue(session.Nickname!, out List<SessionJson>? sessions))
                sessionsByNickname.Add(session.Nickname!, sessions = []);

            sessions.Add(session);
        }
    }

    /// <summary>How long the server wants clients to wait before they ask for the list again, if it says so.</summary>
    public TimeSpan? RefreshAfter { get; }

    /// <summary>
    /// Reads the list from the server's response.
    /// </summary>
    /// <exception cref="JsonException">The response isn't a list.</exception>
    public static AccountSessionList Parse(string json)
    {
        SessionListJson? list = JsonSerializer.Deserialize<SessionListJson>(json);

        if (list?.Sessions == null)
            throw new JsonException("The response contains no session list.");

        return new AccountSessionList(list);
    }

    /// <summary>
    /// Finds the account that a player in the lobby is logged in to.
    /// </summary>
    /// <returns>
    /// The nickname of the account, or null if the server didn't confirm this connection. The nickname alone
    /// proves nothing, because a guest can use it too.
    /// </returns>
    public string? FindAccount(LobbyIdentity player)
    {
        if (!sessionsByNickname.TryGetValue(player.Nickname, out List<SessionJson>? sessions))
            return null;

        if (!accountsByIdentity.TryGetValue(player, out string? account))
        {
            account = sessions.FirstOrDefault(session => session.Hash == ComputeHash(session.Salt!, player))?.Account;
            accountsByIdentity.Add(player, account);
        }

        return account;
    }

    /// <summary>
    /// Computes the value that identifies a lobby connection in the list. The server doesn't publish
    /// the ident and hostname themselves.
    /// </summary>
    public static string ComputeHash(string salt, LobbyIdentity player)
    {
        // None of these can contain a space on IRC
        string text = string.Join(" ", salt, ToLowerAscii(player.Nickname), player.Ident, ToLowerAscii(player.Hostname));

        using SHA256 sha256 = SHA256.Create();
        byte[] hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(text));

        return string.Concat(hash.Take(HASH_LENGTH / 2).Select(b => b.ToString("x2")));
    }

    /// <summary>
    /// Changes A-Z to lower case and nothing else, so that the server gets the same result in any language.
    /// </summary>
    private static string ToLowerAscii(string text)
        => new string(text.Select(c => c is >= 'A' and <= 'Z' ? (char)(c + ('a' - 'A')) : c).ToArray());

    private static bool IsValid(SessionJson session)
        => !string.IsNullOrEmpty(session.Nickname)
            && !string.IsNullOrEmpty(session.Salt)
            && session.Hash?.Length == HASH_LENGTH
            && session.Account?.Length is > 0 and <= MAX_ACCOUNT_NAME_LENGTH
            && session.Account.All(c => c is > ' ' and <= '~');

    private sealed class SessionListJson
    {
        [JsonPropertyName("refresh_after")]
        public int RefreshAfter { get; set; }

        [JsonPropertyName("sessions")]
        public List<SessionJson>? Sessions { get; set; }
    }

    private sealed class SessionJson
    {
        [JsonPropertyName("nick")]
        public string? Nickname { get; set; }

        [JsonPropertyName("account")]
        public string? Account { get; set; }

        [JsonPropertyName("salt")]
        public string? Salt { get; set; }

        [JsonPropertyName("hash")]
        public string? Hash { get; set; }
    }
}
