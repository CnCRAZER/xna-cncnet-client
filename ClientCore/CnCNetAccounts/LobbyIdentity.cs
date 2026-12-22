#nullable enable

using System;

namespace ClientCore.CnCNetAccounts;

/// <summary>
/// Who a connection to the lobby's IRC server is, as everybody in the lobby sees it.
/// </summary>
public readonly struct LobbyIdentity : IEquatable<LobbyIdentity>
{
    public LobbyIdentity(string nickname, string ident, string hostname)
    {
        Nickname = nickname;
        Ident = ident;
        Hostname = hostname;
    }

    /// <summary>The nickname. Anybody can take it while it's free.</summary>
    public string Nickname { get; }

    /// <summary>The ident, including the "~" the server puts in front. The client chooses it, so it can be copied.</summary>
    public string Ident { get; }

    /// <summary>The hostname, or the server's mask for it. This is the only part that the client can't choose.</summary>
    public string Hostname { get; }

    public bool Equals(LobbyIdentity other)
        => Nickname == other.Nickname && Ident == other.Ident && Hostname == other.Hostname;

    public override bool Equals(object? obj) => obj is LobbyIdentity other && Equals(other);

    public override int GetHashCode() => (Nickname, Ident, Hostname).GetHashCode();
}
