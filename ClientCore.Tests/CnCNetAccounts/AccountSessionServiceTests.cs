using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using ClientCore.CnCNetAccounts;

using Xunit;

namespace ClientCore.Tests.CnCNetAccounts;

public class AccountSessionServiceTests
{
    private const int MAX_NICKNAME_LENGTH = 15;

    private static readonly LobbyIdentity owner = new("ApocTank", "~YR.a1b2c3", "owner.example.com");
    private static readonly LobbyIdentity local = new("Tanya", "~YR.d4e5f6", "local.example.com");

    private readonly FakeSource source = new();
    private readonly FakeTime time = new();
    private readonly AccountSessionService service;

    public AccountSessionServiceTests()
    {
        service = new AccountSessionService(source, time.RunOnUiThread, () => time.Now, time.DelayAsync);
    }

    [Fact]
    public void List_IsReadAgainAfterAMinute()
    {
        service.Start();
        time.WaitForDelays(1);
        Assert.Null(FindAccount(owner));

        source.List = AccountSessionListTests.CreateList(owner, "ApocTank");
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.Null(FindAccount(owner));

        time.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal("ApocTank", FindAccount(owner));
        Assert.Equal(2, source.ListRequestCount);
    }

    [Fact]
    public void List_StaysUsableForAWhileWhenTheServerIsDown()
    {
        source.List = AccountSessionListTests.CreateList(owner, "ApocTank");
        service.Start();
        time.WaitForDelays(1);

        source.List = null;
        time.Advance(AccountSessionService.ListLifetime - TimeSpan.FromSeconds(1));
        Assert.Equal("ApocTank", FindAccount(owner));

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(FindAccount(owner));
    }

    [Fact]
    public void List_IsAskedForLessOftenWhenTheServerIsDown()
    {
        source.List = null;
        service.Start();
        time.WaitForDelays(1);

        time.Advance(TimeSpan.FromHours(1));

        Assert.InRange(source.ListRequestCount, 10, 15);
    }

    [Fact]
    public void RefreshSoon_ReadsTheListEarlyButNotAllTheTime()
    {
        service.Start();
        time.WaitForDelays(1);

        // The delay until the next regular time goes on, but nobody waits for it anymore
        service.RefreshSoon();
        time.WaitForDelays(2);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(2, source.ListRequestCount);

        // Too early. The sleep gives a wrong refresh the time to start.
        service.RefreshSoon();
        Thread.Sleep(50);
        Assert.Equal(2, time.GetPendingDelayCount());

        time.Advance(TimeSpan.FromSeconds(25));
        service.RefreshSoon();
        time.WaitForDelays(3);
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(3, source.ListRequestCount);
    }

    [Fact]
    public void ChangeNickname_KeepsTheAccountOfTheSameConnection()
    {
        source.List = AccountSessionListTests.CreateList(owner, "ApocTank");
        service.Start();
        time.WaitForDelays(1);

        service.ChangeNickname("ApocTank", "ApocTank_", owner.Ident, owner.Hostname, MAX_NICKNAME_LENGTH);
        service.ChangeNickname("Guest", "ApocTank", local.Ident, local.Hostname, MAX_NICKNAME_LENGTH);

        Assert.Equal("ApocTank", FindAccount(new LobbyIdentity("ApocTank_", owner.Ident, owner.Hostname)));
        Assert.Null(FindAccount(new LobbyIdentity("ApocTank", local.Ident, local.Hostname)));
        Assert.Null(FindAccount(new LobbyIdentity("ApocTank_", local.Ident, local.Hostname)));
    }

    [Theory]
    [InlineData("Tanya")]
    [InlineData("ApocTank2")]
    [InlineData("_ApocTank")]
    public void ChangeNickname_DoesNotTakeTheAccountToAnUnrelatedNickname(string newNickname)
    {
        source.List = AccountSessionListTests.CreateList(owner, "ApocTank");
        service.Start();
        time.WaitForDelays(1);

        service.ChangeNickname("ApocTank", newNickname, owner.Ident, owner.Hostname, MAX_NICKNAME_LENGTH);
        Assert.Null(FindAccount(new LobbyIdentity(newNickname, owner.Ident, owner.Hostname)));

        // Not in two steps either
        service.ChangeNickname("ApocTank", "ApocTank_", owner.Ident, owner.Hostname, MAX_NICKNAME_LENGTH);
        service.ChangeNickname("ApocTank_", newNickname, owner.Ident, owner.Hostname, MAX_NICKNAME_LENGTH);
        Assert.Null(FindAccount(new LobbyIdentity(newNickname, owner.Ident, owner.Hostname)));
    }

    [Fact]
    public void CheckIn_ShowsTheLocalPlayerAtOnce()
    {
        service.Start();
        service.CheckIn(local, "Tanya");
        Assert.Null(FindAccount(local));

        time.WaitForDelays(2);

        Assert.Equal("Tanya", FindAccount(local));
        Assert.Equal((local, "Tanya"), Assert.Single(source.CheckIns));
    }

    [Fact]
    public void CheckIn_RepeatsEveryFiveMinutes()
    {
        service.Start();
        service.CheckIn(local, "Tanya");
        service.CheckIn(local, "Tanya");
        time.WaitForDelays(2);

        time.Advance(TimeSpan.FromMinutes(14));

        Assert.Equal(3, source.CheckIns.Count);
    }

    [Fact]
    public void CheckIn_EndsWhenTheServerStopsConfirming()
    {
        service.Start();
        service.CheckIn(local, "Tanya");
        time.WaitForDelays(2);

        source.CheckInResult = new CheckInResult(CheckInStatus.Unavailable);
        time.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal("Tanya", FindAccount(local));

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(FindAccount(local));

        source.CheckInResult = new CheckInResult(CheckInStatus.Accepted);
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal("Tanya", FindAccount(local));
    }

    [Theory]
    [InlineData(CheckInStatus.Refused)]
    [InlineData(CheckInStatus.LoginExpired)]
    public void CheckIn_ReportsARefusalOnceAndStops(CheckInStatus status)
    {
        var failures = new List<CheckInResult>();
        service.CheckInFailed += failures.Add;
        source.CheckInResult = new CheckInResult(status, "Not your nickname.");

        service.Start();
        service.CheckIn(local, "Tanya");
        time.WaitForDelays(1);
        time.WaitUntil(() => failures.Count > 0);
        time.Advance(TimeSpan.FromHours(1));

        Assert.Null(FindAccount(local));
        Assert.Equal("Not your nickname.", Assert.Single(failures).Message);
        Assert.Single(source.CheckIns);
    }

    [Fact]
    public void CheckIn_KeepsTheLocalAccountWhenOnlyTheNicknameChanges()
    {
        var renamed = new LobbyIdentity("Tanya_", local.Ident, local.Hostname);
        service.Start();
        service.CheckIn(local, "Tanya");
        time.WaitForDelays(2);

        source.CheckInResult = new CheckInResult(CheckInStatus.Unavailable);
        service.CheckIn(renamed, "Tanya");

        Assert.Equal("Tanya", FindAccount(renamed));
        Assert.Null(FindAccount(local));

        // Another connection has to be confirmed first
        var reconnected = new LobbyIdentity("Tanya", local.Ident, "other.example.com");
        service.CheckIn(reconnected, "Tanya");

        Assert.Null(FindAccount(reconnected));
    }

    [Fact]
    public void Stop_ForgetsEverythingAndEndsTheSession()
    {
        source.List = AccountSessionListTests.CreateList(owner, "ApocTank");
        service.Start();
        service.CheckIn(local, "Tanya");
        time.WaitForDelays(2);

        service.Stop();
        time.Advance(TimeSpan.FromHours(1));

        Assert.Null(FindAccount(owner));
        Assert.Null(FindAccount(local));
        Assert.Equal(local, Assert.Single(source.EndedSessions));
        Assert.Equal(1, source.ListRequestCount);
        Assert.Single(source.CheckIns);
    }

    [Fact]
    public void Stop_IgnoresAnswersThatArriveLater()
    {
        source.List = AccountSessionListTests.CreateList(owner, "ApocTank");
        time.HoldUiThread = true;
        service.Start();
        service.CheckIn(local, "Tanya");
        time.WaitForDelays(2);

        service.Stop();
        time.HoldUiThread = false;
        time.RunUiActions();

        Assert.Null(FindAccount(owner));
        Assert.Null(FindAccount(local));
    }

    [Fact]
    public void FindAccount_NeedsAnIdentAndAHostname()
    {
        source.List = AccountSessionListTests.CreateList(owner, "ApocTank");
        service.Start();
        time.WaitForDelays(1);

        Assert.Null(service.FindAccount("ApocTank", null, owner.Hostname));
        Assert.Null(service.FindAccount("ApocTank", owner.Ident, string.Empty));
        Assert.Equal("ApocTank", service.FindAccount("ApocTank", owner.Ident, owner.Hostname));
    }

    private string? FindAccount(LobbyIdentity player) => service.FindAccount(player.Nickname, player.Ident, player.Hostname);

    private sealed class FakeSource : IAccountSessionSource
    {
        public AccountSessionList? List { get; set; } = AccountSessionList.Empty;

        public CheckInResult CheckInResult { get; set; } = new(CheckInStatus.Accepted);

        public int ListRequestCount { get; private set; }

        public ConcurrentQueue<(LobbyIdentity Player, string Account)> CheckIns { get; } = new();

        public ConcurrentQueue<LobbyIdentity> EndedSessions { get; } = new();

        public Task<AccountSessionList?> GetSessionsAsync(CancellationToken cancellationToken)
        {
            ListRequestCount++;
            return Task.FromResult(List);
        }

        public Task<CheckInResult> CheckInAsync(LobbyIdentity player, string account, CancellationToken cancellationToken)
        {
            CheckIns.Enqueue((player, account));
            return Task.FromResult(CheckInResult);
        }

        public Task EndSessionAsync(LobbyIdentity player)
        {
            EndedSessions.Enqueue(player);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A clock that only moves when a test says so. The test's own thread is the UI thread.
    /// </summary>
    private sealed class FakeTime
    {
        private readonly object locker = new();
        private readonly List<(DateTime End, TaskCompletionSource<bool> Task)> delays = new();
        private readonly ConcurrentQueue<Action> uiActions = new();

        public DateTime Now { get; private set; } = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public bool HoldUiThread { get; set; }

        public void RunOnUiThread(Action action) => uiActions.Enqueue(action);

        public Task DelayAsync(TimeSpan time, CancellationToken cancellationToken)
        {
            var delay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => delay.TrySetCanceled());

            lock (locker)
                delays.Add((Now + time, delay));

            return delay.Task;
        }

        /// <summary>
        /// Waits until the background work has nothing left to do but to wait for the given number of delays,
        /// and does its work for the UI thread.
        /// </summary>
        public void WaitForDelays(int count) => WaitUntil(() => GetPendingDelayCount() == count);

        public void WaitUntil(Func<bool> condition)
        {
            var stopwatch = Stopwatch.StartNew();

            while (true)
            {
                bool isDone = condition();
                RunUiActions();

                if (isDone)
                    return;

                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), "The background work didn't finish.");
                Thread.Sleep(1);
            }
        }

        public void RunUiActions()
        {
            while (!HoldUiThread && uiActions.TryDequeue(out Action? action))
                action();
        }

        /// <summary>
        /// Moves the clock. Whoever waited for a delay must start the next one before the clock moves on.
        /// </summary>
        public void Advance(TimeSpan time)
        {
            DateTime end = Now + time;

            while (true)
            {
                (DateTime End, TaskCompletionSource<bool> Task) next;
                int pendingDelayCount = GetPendingDelayCount();

                lock (locker)
                {
                    delays.RemoveAll(delay => delay.Task.Task.IsCompleted);
                    next = delays.Where(delay => delay.End <= end).OrderBy(delay => delay.End).FirstOrDefault();
                }

                if (next.Task == null)
                    break;

                Now = next.End;
                next.Task.TrySetResult(true);
                WaitForDelays(pendingDelayCount);
            }

            Now = end;
        }

        public int GetPendingDelayCount()
        {
            lock (locker)
                return delays.Count(delay => !delay.Task.Task.IsCompleted);
        }
    }
}
