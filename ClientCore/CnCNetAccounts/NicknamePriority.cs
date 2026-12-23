#nullable enable

using System;
using System.Linq;

namespace ClientCore.CnCNetAccounts;

/// <summary>
/// Decides who gets a nickname that both a guest and a logged-in player want: the player whose account it belongs to.
/// Only the IRC server's operators can rename another user, so each client follows these rules for its own user.
/// </summary>
public static class NicknamePriority
{
    /// <summary>Gets the nickname that the local player has to change to, or null if they keep the one they have.</summary>
    /// <param name="nickname">The local player's nickname right now.</param>
    /// <param name="ownAccount">The account nickname that the local player is logged in with, or null for a guest.</param>
    /// <param name="belongsToOtherPlayer">Whether another player in the lobby is logged in to the account with the given nickname.</param>
    /// <param name="isTaken">Whether another user has the given nickname.</param>
    /// <param name="maxLength">The maximum length of a nickname.</param>
    public static string? GetNewNickname(string nickname, string? ownAccount, Func<string, bool> belongsToOtherPlayer,
        Func<string, bool> isTaken, int maxLength)
    {
        if (ownAccount != null && IsSameNickname(nickname, ownAccount))
            return null;

        if (ownAccount != null && !isTaken(ownAccount))
            return ownAccount;

        if (!belongsToOtherPlayer(nickname))
            return null;

        string? newNickname = AddUnderscore(nickname, maxLength);

        while (newNickname != null && (isTaken(newNickname) || belongsToOtherPlayer(newNickname)))
            newNickname = AddUnderscore(newNickname, maxLength);

        return newNickname;
    }

    /// <summary>
    /// Gets the next nickname to try when a nickname is taken. Adds an underscore, or replaces the last other character
    /// with one if the nickname can't get longer. Returns null if there is nothing left to replace.
    /// </summary>
    public static string? AddUnderscore(string nickname, int maxLength)
    {
        if (nickname.Length < maxLength)
            return nickname + '_';

        int length = nickname.TrimEnd('_').Length;

        return length == 0 ? null : nickname.Substring(0, length - 1) + new string('_', nickname.Length - length + 1);
    }

    /// <summary>Whether a client that wanted a nickname could have ended up with this one because that was taken.</summary>
    public static bool IsAlternativeOf(string nickname, string wantedNickname, int maxLength)
    {
        for (string? name = AddUnderscore(wantedNickname, maxLength); name?.Length <= nickname.Length; name = AddUnderscore(name, maxLength))
        {
            if (IsSameNickname(name, nickname))
                return true;
        }

        return false;
    }

    /// <summary>Compares two nicknames like the IRC server does.</summary>
    public static bool IsSameNickname(string nickname1, string nickname2)
        => nickname1.Length == nickname2.Length && nickname1.Select(ToLower).SequenceEqual(nickname2.Select(ToLower));

    /// <summary>The IRC protocol counts {|}^ as the lower case of [\]~, which are the characters that follow Z and z in ASCII.</summary>
    private static char ToLower(char c) => c is >= 'A' and <= '^' ? (char)(c + ('a' - 'A')) : c;
}
