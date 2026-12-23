#nullable enable

using System;

namespace ClientCore.CnCNetAccounts;

public enum CheckInStatus
{
    /// <summary>The server lists this connection as logged in.</summary>
    Accepted,

    /// <summary>The server doesn't let this account use the nickname. Asking again won't help.</summary>
    Refused,

    /// <summary>The server doesn't accept the account login anymore.</summary>
    LoginExpired,

    /// <summary>The server couldn't be reached or had a problem. Asking again later can help.</summary>
    Unavailable
}

/// <summary>The server's answer when the client reports its lobby connection.</summary>
/// <param name="Message">The server's explanation for the player, if it sent one.</param>
/// <param name="RefreshAfter">How long to wait before the next check-in, if the server says so.</param>
/// <param name="ExpiresIn">How long the server lists the connection without another check-in, if it says so.</param>
public sealed record CheckInResult(CheckInStatus Status, string? Message = null, TimeSpan? RefreshAfter = null, TimeSpan? ExpiresIn = null);
