#nullable enable

using System.Threading;
using System.Threading.Tasks;

namespace ClientCore.CnCNetAccounts;

/// <summary>
/// The server that knows which lobby connections are logged in to a CnCNet account.
/// </summary>
/// <remarks>
/// Implementations report failures through their return value. They only throw when the request is canceled.
/// </remarks>
public interface IAccountSessionSource
{
    /// <summary>
    /// Gets the list of connections that are logged in right now. This needs no login.
    /// </summary>
    /// <returns>The list, or null if it couldn't be retrieved.</returns>
    Task<AccountSessionList?> GetSessionsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reports that the local player uses this lobby connection.
    /// </summary>
    /// <param name="player">The local player's connection, as others in the lobby see it.</param>
    /// <param name="account">The account nickname that the player chose. The nickname in the lobby can have added underscores.</param>
    Task<CheckInResult> CheckInAsync(LobbyIdentity player, string account, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the local player off the list. The login that is active when this is called is used,
    /// so it's safe to log out right afterwards.
    /// </summary>
    Task EndSessionAsync(LobbyIdentity player);
}
