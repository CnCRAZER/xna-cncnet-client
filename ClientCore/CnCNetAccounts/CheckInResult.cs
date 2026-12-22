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

/// <summary>
/// The server's answer when the client reports its lobby connection.
/// </summary>
public sealed class CheckInResult
{
    public CheckInResult(CheckInStatus status, string? message = null, TimeSpan? refreshAfter = null, TimeSpan? expiresIn = null)
    {
        Status = status;
        Message = message;
        RefreshAfter = refreshAfter;
        ExpiresIn = expiresIn;
    }

    public CheckInStatus Status { get; }

    /// <summary>The server's explanation for the player, if it sent one.</summary>
    public string? Message { get; }

    /// <summary>How long to wait before the next check-in, if the server says so.</summary>
    public TimeSpan? RefreshAfter { get; }

    /// <summary>How long the server lists the connection without another check-in, if it says so.</summary>
    public TimeSpan? ExpiresIn { get; }
}
