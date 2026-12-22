#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ClientCore.CnCNetAccounts;

/// <summary>
/// Knows which players in the lobby are logged in to a CnCNet account, and tells the server about the local player.
/// </summary>
/// <remarks>
/// Call the public members from the UI thread only. Requests run in the background, and their results
/// are applied on the UI thread.
/// </remarks>
public sealed class AccountSessionService
{
    /// <summary>
    /// How long a list stays usable when the server can't be reached. The server drops connections
    /// that don't check in for this long, so an older list could show players that left long ago.
    /// </summary>
    public static readonly TimeSpan ListLifetime = TimeSpan.FromMinutes(12);

    private static readonly TimeSpan DefaultListInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DefaultCheckInInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DefaultCheckInLifetime = TimeSpan.FromMinutes(12);
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan EarlyRefreshDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MinEarlyRefreshInterval = TimeSpan.FromSeconds(30);

    private const int MAX_FOLLOWED_NICKNAME_CHANGES = 3;

    private const double MAX_RANDOM_DELAY_SECONDS = 10.0;

    private readonly IAccountSessionSource source;
    private readonly Action<Action> runOnUiThread;
    private readonly Func<DateTime> getUtcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly Random random = new Random();

    // The new connection details of logged-in players who changed their nickname, with the ones they had before
    private readonly Dictionary<LobbyIdentity, LobbyIdentity> nicknameChanges = new Dictionary<LobbyIdentity, LobbyIdentity>();

    private CancellationTokenSource? connectionCancellation;
    private CancellationTokenSource? checkInCancellation;

    private volatile TaskCompletionSource<bool> earlyRefreshRequest = CreateEarlyRefreshRequest();

    private AccountSessionList list = AccountSessionList.Empty;
    private DateTime listReceivedAt;
    private DateTime earlyRefreshAt;

    private LobbyIdentity? localPlayer;
    private string? localAccount;
    private DateTime localSessionExpiresAt;

    /// <param name="source">The server to ask.</param>
    /// <param name="runOnUiThread">Runs an action on the UI thread.</param>
    /// <param name="getUtcNow">Replaces the clock in tests.</param>
    /// <param name="delay">Replaces waiting in tests.</param>
    public AccountSessionService(IAccountSessionSource source, Action<Action> runOnUiThread,
        Func<DateTime>? getUtcNow = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        this.source = source;
        this.runOnUiThread = runOnUiThread;
        this.getUtcNow = getUtcNow ?? (() => DateTime.UtcNow);
        this.delay = delay ?? Task.Delay;
    }

    /// <summary>
    /// Raised on the UI thread when <see cref="FindAccount"/> can return something else than before.
    /// </summary>
    public event Action? SessionsChanged;

    /// <summary>
    /// Raised on the UI thread when the server doesn't confirm the local player.
    /// The status is <see cref="CheckInStatus.Refused"/> or <see cref="CheckInStatus.LoginExpired"/>.
    /// </summary>
    public event Action<CheckInResult>? CheckInFailed;

    /// <summary>
    /// Starts reading the list. Call this when the client is connected to the lobby.
    /// </summary>
    public void Start()
    {
        if (connectionCancellation != null)
            return;

        connectionCancellation = new CancellationTokenSource();
        CancellationToken cancellationToken = connectionCancellation.Token;

        _ = Task.Run(() => ReadListUntilCanceledAsync(cancellationToken));
    }

    /// <summary>
    /// Stops all requests, takes the local player off the server's list and forgets who is logged in.
    /// Call this when the client leaves the lobby, and before it logs out of the account.
    /// </summary>
    public void Stop()
    {
        connectionCancellation?.Cancel();
        connectionCancellation = null;
        checkInCancellation?.Cancel();
        checkInCancellation = null;

        if (localPlayer != null)
            _ = source.EndSessionAsync(localPlayer.Value);

        nicknameChanges.Clear();
        list = AccountSessionList.Empty;
        earlyRefreshAt = default;
        localPlayer = null;
        localAccount = null;
        localSessionExpiresAt = default;
    }

    /// <summary>
    /// Tells the server that the local player uses this connection, and keeps telling it until <see cref="Stop"/>.
    /// Calling this again with the same values does nothing.
    /// </summary>
    /// <param name="player">The local player's connection, as others in the lobby see it.</param>
    /// <param name="account">The account nickname that the player connected with.</param>
    public void CheckIn(LobbyIdentity player, string account)
    {
        if (connectionCancellation == null || (localPlayer?.Equals(player) == true && localAccount == account))
            return;

        checkInCancellation?.Cancel();
        checkInCancellation = new CancellationTokenSource();
        CancellationToken cancellationToken = checkInCancellation.Token;

        // A new nickname on the same connection doesn't change who the player is
        bool isSameConnection = localPlayer?.Ident == player.Ident && localPlayer?.Hostname == player.Hostname && localAccount == account;

        if (!isSameConnection)
            localSessionExpiresAt = default;

        localPlayer = player;
        localAccount = account;

        _ = Task.Run(() => CheckInUntilCanceledAsync(player, account, cancellationToken));
    }

    /// <summary>
    /// Reads the list again in a few seconds instead of waiting for the next regular time.
    /// Does nothing if this was called shortly before.
    /// </summary>
    public void RefreshSoon()
    {
        DateTime now = getUtcNow();

        if (connectionCancellation == null || now - earlyRefreshAt < MinEarlyRefreshInterval)
            return;

        earlyRefreshAt = now;
        earlyRefreshRequest.TrySetResult(true);
    }

    /// <summary>
    /// Keeps the account of a player who changed their nickname until the server's list has the new nickname.
    /// Everything else about the connection must be the same as before.
    /// </summary>
    /// <param name="maxNicknameLength">The maximum length of a nickname.</param>
    public void ChangeNickname(string oldNickname, string newNickname, string? ident, string? hostname, int maxNicknameLength)
    {
        if (string.IsNullOrEmpty(ident) || string.IsNullOrEmpty(hostname) || FindAccount(oldNickname, ident, hostname) is not string account)
            return;

        // The server only confirms the account's nickname and its versions with underscores.
        // Otherwise, players could take their check to somebody else's nickname.
        if (!NicknamePriority.IsSameNickname(newNickname, account) && !NicknamePriority.IsAlternativeOf(newNickname, account, maxNicknameLength))
            return;

        nicknameChanges[new LobbyIdentity(newNickname, ident!, hostname!)] = new LobbyIdentity(oldNickname, ident!, hostname!);
    }

    /// <summary>
    /// Finds the account that a player in the lobby is logged in to.
    /// </summary>
    /// <returns>The nickname of the account, or null if the player is a guest or the server didn't confirm them.</returns>
    public string? FindAccount(string nickname, string? ident, string? hostname)
    {
        // Users who were in the lobby before us have no ident and hostname until the server sends them
        if (string.IsNullOrEmpty(ident) || string.IsNullOrEmpty(hostname))
            return null;

        var player = new LobbyIdentity(nickname, ident!, hostname!);
        DateTime now = getUtcNow();

        // Our own entry takes a while to arrive in the list
        if (localPlayer?.Equals(player) == true && now < localSessionExpiresAt)
            return localAccount;

        if (now - listReceivedAt >= ListLifetime)
            return null;

        string? account = list.FindAccount(player);

        for (int i = 0; account == null && i < MAX_FOLLOWED_NICKNAME_CHANGES && nicknameChanges.TryGetValue(player, out player); i++)
            account = list.FindAccount(player);

        return account;
    }

    private async Task ReadListUntilCanceledAsync(CancellationToken cancellationToken)
    {
        int failureCount = 0;

        try
        {
            while (true)
            {
                // Created before the request, so that a call to RefreshSoon during it isn't lost
                TaskCompletionSource<bool> refreshRequest = CreateEarlyRefreshRequest();
                earlyRefreshRequest = refreshRequest;

                AccountSessionList? newList = await source.GetSessionsAsync(cancellationToken).ConfigureAwait(false);

                if (newList != null)
                {
                    failureCount = 0;
                    Apply(cancellationToken, () =>
                    {
                        list = newList;
                        listReceivedAt = getUtcNow();
                        SessionsChanged?.Invoke();
                    });
                }
                else
                {
                    failureCount++;
                }

                TimeSpan interval = newList != null
                    ? Clamp(newList.RefreshAfter ?? DefaultListInterval)
                    : GetRetryDelay(failureCount);

                // The random part keeps clients from asking all at once after the server was down
                interval += TimeSpan.FromSeconds(random.NextDouble() * MAX_RANDOM_DELAY_SECONDS);

                await Task.WhenAny(delay(interval, cancellationToken), refreshRequest.Task).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                if (refreshRequest.Task.IsCompleted)
                    await delay(EarlyRefreshDelay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task CheckInUntilCanceledAsync(LobbyIdentity player, string account, CancellationToken cancellationToken)
    {
        int failureCount = 0;

        try
        {
            while (true)
            {
                CheckInResult result = await source.CheckInAsync(player, account, cancellationToken).ConfigureAwait(false);

                switch (result.Status)
                {
                    case CheckInStatus.Accepted:
                        failureCount = 0;
                        Apply(cancellationToken, () =>
                        {
                            localSessionExpiresAt = getUtcNow() + (result.ExpiresIn ?? DefaultCheckInLifetime);
                            SessionsChanged?.Invoke();
                        });
                        await delay(Clamp(result.RefreshAfter ?? DefaultCheckInInterval), cancellationToken).ConfigureAwait(false);
                        break;

                    case CheckInStatus.Unavailable:
                        failureCount++;
                        await delay(GetRetryDelay(failureCount), cancellationToken).ConfigureAwait(false);
                        break;

                    default:
                        Apply(cancellationToken, () =>
                        {
                            localSessionExpiresAt = default;
                            CheckInFailed?.Invoke(result);
                            SessionsChanged?.Invoke();
                        });
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Runs an action on the UI thread, unless the connection it belongs to has ended by then.
    /// </summary>
    private void Apply(CancellationToken cancellationToken, Action action)
        => runOnUiThread(() =>
        {
            if (!cancellationToken.IsCancellationRequested)
                action();
        });

    private static TaskCompletionSource<bool> CreateEarlyRefreshRequest()
        => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TimeSpan GetRetryDelay(int failureCount)
    {
        double seconds = FirstRetryDelay.TotalSeconds * Math.Pow(2, Math.Min(failureCount - 1, 10));

        return TimeSpan.FromSeconds(Math.Min(seconds, MaxRetryDelay.TotalSeconds));
    }

    private static TimeSpan Clamp(TimeSpan interval)
        => interval < MinInterval ? MinInterval : interval > MaxInterval ? MaxInterval : interval;
}
