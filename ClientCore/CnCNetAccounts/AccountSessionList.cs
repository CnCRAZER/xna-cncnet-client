#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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

    internal static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static AccountSessionList Empty { get; } = new AccountSessionList(new SessionListJson(0, []));

    private readonly ILookup<string, SessionJson> sessionsByNickname;

    // The player list asks for every visible player in every frame, so each answer is only worked out once
    private readonly Dictionary<LobbyIdentity, string?> accountsByIdentity = new Dictionary<LobbyIdentity, string?>();

    private AccountSessionList(SessionListJson json)
    {
        RefreshAfter = json.RefreshAfter > 0 ? TimeSpan.FromSeconds(json.RefreshAfter) : null;
        sessionsByNickname = json.Sessions!.Where(IsValid).ToLookup(session => session!.Nick!, session => session!, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>How long the server wants clients to wait before they ask for the list again, if it says so.</summary>
    public TimeSpan? RefreshAfter { get; }

    /// <summary>Reads the list from the server's response.</summary>
    /// <exception cref="JsonException">The response isn't a list.</exception>
    public static AccountSessionList Parse(string json)
    {
        SessionListJson? list = JsonSerializer.Deserialize<SessionListJson>(json, JsonOptions);

        return list?.Sessions == null ? throw new JsonException("The response contains no session list.") : new AccountSessionList(list);
    }

    /// <summary>
    /// Finds the nickname of the account that a player in the lobby is logged in to. Returns null if the server didn't
    /// confirm this connection. The nickname alone proves nothing, because a guest can use it too.
    /// </summary>
    public string? FindAccount(LobbyIdentity player)
    {
        if (!sessionsByNickname.Contains(player.Nickname))
            return null;

        if (!accountsByIdentity.TryGetValue(player, out string? account))
        {
            account = sessionsByNickname[player.Nickname].FirstOrDefault(session => session.Hash == ComputeHash(session.Salt!, player))?.Account;
            accountsByIdentity.Add(player, account);
        }

        return account;
    }

    /// <summary>
    /// Computes the value that identifies a lobby connection in the list. The server doesn't publish the ident and hostname themselves.
    /// </summary>
    private static string ComputeHash(string salt, LobbyIdentity player)
    {
        // None of these can contain a space on IRC
        string text = string.Join(" ", salt, ToLowerAscii(player.Nickname), player.Ident, ToLowerAscii(player.Hostname));

        using SHA256 sha256 = SHA256.Create();
        byte[] hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(text));

        return string.Concat(hash.Take(HASH_LENGTH / 2).Select(b => b.ToString("x2")));
    }

    /// <summary>Changes A-Z to lower case and nothing else, so that the server gets the same result in any language.</summary>
    private static string ToLowerAscii(string text)
        => new string(text.Select(c => c is >= 'A' and <= 'Z' ? (char)(c + ('a' - 'A')) : c).ToArray());

    private static bool IsValid(SessionJson? session)
        => !string.IsNullOrEmpty(session?.Nick)
            && !string.IsNullOrEmpty(session!.Salt)
            && session.Hash?.Length == HASH_LENGTH
            && session.Account?.Length is > 0 and <= MAX_ACCOUNT_NAME_LENGTH
            && session.Account.All(c => c is > ' ' and <= '~');

    private sealed record SessionListJson(int RefreshAfter, List<SessionJson?>? Sessions);

    private sealed record SessionJson(string? Nick, string? Account, string? Salt, string? Hash);
}
