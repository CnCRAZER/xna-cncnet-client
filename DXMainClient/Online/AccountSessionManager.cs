#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

using ClientCore;
using ClientCore.CnCNetAccounts;
using ClientCore.Extensions;
using ClientCore.Launch;

using DTAClient.Domain.Multiplayer.CnCNet;

using Microsoft.Xna.Framework;

using Rampastring.Tools;
using Rampastring.XNAUI;

namespace DTAClient.Online
{
    /// <summary>
    /// Tells the lobby which players are logged in to a CnCNet account, and gives those players priority over guests who use their nickname.
    /// </summary>
    public class AccountSessionManager
    {
        private AccountSessionManager(CnCNetManager connectionManager, AccountSessionService service)
        {
            this.connectionManager = connectionManager;
            this.service = service;

            connectionManager.WelcomeMessageReceived += (_, _) => Start();
            connectionManager.Disconnected += (_, _) => Stop();
            connectionManager.ConnectionLost += (_, _) => Stop();
            connectionManager.LocalUserJoined += ConnectionManager_LocalUserJoined;
            connectionManager.LocalUserLeft += (_, _) => UpdateNickname();
            connectionManager.UserAdded += ConnectionManager_UserAdded;
            connectionManager.UserRemoved += (_, _) => UpdateNickname();
            connectionManager.UserNameChanged += ConnectionManager_UserNameChanged;
            connectionManager.NicknameRefused += ConnectionManager_NicknameRefused;

            service.SessionsChanged += Service_SessionsChanged;
            service.CheckInFailed += Service_CheckInFailed;
        }

        /// <summary>The connection to the lobby.</summary>
        private readonly CnCNetManager connectionManager;

        /// <summary>The connection to the server that knows who is logged in.</summary>
        private readonly AccountSessionService service;

        /// <summary>Nicknames that the server refused lately. Their users can be in channels that we aren't in.</summary>
        private readonly List<string> refusedNicknames = new List<string>();

        private IRCUser? localUser;
        private string? requestedNickname;

        /// <summary>Whether the server refused the local player. They have no more rights to their nickname than a guest then.</summary>
        private bool isRefused;

        /// <summary>The account nickname that the local player connected with, or null if they are a guest.</summary>
        public string? AccountNickname { get; set; }

        /// <summary>
        /// Lets the lobby show who is logged in to an account. This works for guests too.
        /// Returns null if the client has no lobby API for that.
        /// </summary>
        public static AccountSessionManager? Create(CnCNetManager connectionManager, WindowManager windowManager)
        {
            string url = ClientConfiguration.Instance.CnCNetLobbyApiUrl;

            if (string.IsNullOrEmpty(url))
                return null;

            if (!HttpAccountSessionSource.IsValidUrl(url))
            {
                Logger.Log("Ignoring CnCNetLobbyApiUrl, because it doesn't start with https://");
                return null;
            }

            // Only a guess until the server confirms the login
            connectionManager.HasAccountNickname = ClientConfiguration.Instance.UseCnCNetAPI && CnCNetAPI.Instance.HasSavedLogin;

            var source = new HttpAccountSessionSource(url, () => CnCNetAPI.Instance.AuthToken, CnCNetAPI.Instance.GetFreshTokenAsync);

            return new AccountSessionManager(connectionManager, new AccountSessionService(source, action => windowManager.AddCallback(action)));
        }

        /// <summary>Gets the nickname of the account that a user is logged in to, or null if the server doesn't confirm any.</summary>
        public string? FindAccount(IRCUser user) => service.FindAccount(user.Name, user.Ident, user.Hostname);

        /// <summary>Reports the local player to the server, if they connected with an account and joined the lobby.</summary>
        public void CheckIn()
        {
            if (AccountNickname != null && localUser != null && !isRefused)
                service.CheckIn(new LobbyIdentity(localUser.Name, localUser.Ident, localUser.Hostname), AccountNickname);
        }

        /// <summary>Takes the local player off the server's list and stops. Call this before logging out of the account.</summary>
        public void Stop()
        {
            service.Stop();

            localUser = null;
            requestedNickname = null;
            isRefused = false;
            refusedNicknames.Clear();
        }

        /// <summary>
        /// Changes the local player's nickname if a logged-in player has priority: either somebody else for the local player's nickname,
        /// or the local player for their account's nickname. Does nothing while the player is in a game room, the LAN lobby or a game,
        /// which keep track of players by nickname.
        /// </summary>
        public void UpdateNickname()
        {
            if (localUser == null || requestedNickname != null)
                return;

            if (connectionManager.IsInGameRoom || connectionManager.IsInLanMode || GameSessionManager.IsGameRunning)
                return;

            requestedNickname = NicknamePriority.GetNewNickname(ProgramConstants.PLAYERNAME, isRefused ? null : AccountNickname,
                BelongsToOtherPlayer, IsTaken, ClientConfiguration.Instance.MaxNameLength);

            if (requestedNickname == null)
                return;

            Logger.Log($"Account sessions: changing the nickname from {ProgramConstants.PLAYERNAME} to {requestedNickname}.");
            connectionManager.ChangeNickname(requestedNickname);
        }

        private bool BelongsToOtherPlayer(string nickname)
            => connectionManager.UserList.Any(user => user != localUser
                && FindAccount(user) is string account && NicknamePriority.IsSameNickname(account, nickname));

        private bool IsTaken(string nickname)
            => refusedNicknames.Contains(nickname)
                || connectionManager.UserList.Any(user => user != localUser && NicknamePriority.IsSameNickname(user.Name, nickname));

        private void Start()
        {
            Stop();
            service.Start();
        }

        private void ConnectionManager_LocalUserJoined(object? sender, UserEventArgs e)
        {
            localUser = e.User;
            CheckIn();
        }

        private void ConnectionManager_UserAdded(object? sender, UserEventArgs e)
        {
            // This can be the player whose account has our nickname. Find out soon, so that they get it without a long wait.
            if (localUser != null && ProgramConstants.PLAYERNAME != AccountNickname
                && NicknamePriority.IsAlternativeOf(e.User.Name, ProgramConstants.PLAYERNAME, ClientConfiguration.Instance.MaxNameLength))
            {
                service.RefreshSoon();
            }
        }

        private void ConnectionManager_UserNameChanged(object? sender, UserNameChangedEventArgs e)
        {
            service.ChangeNickname(e.OldUserName, e.User.Name, e.User.Ident, e.User.Hostname, ClientConfiguration.Instance.MaxNameLength);

            if (e.User == localUser)
            {
                if (requestedNickname == e.User.Name)
                    AnnounceNewNickname(e.OldUserName, e.User.Name);

                requestedNickname = null;
                CheckIn();
            }

            UpdateNickname();
        }

        private void AnnounceNewNickname(string oldNickname, string newNickname)
        {
            string message = newNickname == AccountNickname
                ? string.Format("You now have your account's nickname {0}.".L10N("Client:CnCNet:AccountNicknameReceived"), newNickname)
                : string.Format("The nickname {0} belongs to a player who is logged in to a CnCNet account. Your nickname is now {1}."
                    .L10N("Client:CnCNet:AccountNicknameGivenUp"), oldNickname, newNickname);

            connectionManager.MainChannel.AddMessage(new ChatMessage(Color.White, message));
        }

        private void ConnectionManager_NicknameRefused(object? sender, UserNameEventArgs e)
        {
            refusedNicknames.Add(e.UserName);
            requestedNickname = null;
            UpdateNickname();
        }

        private void Service_SessionsChanged()
        {
            // The list is read about once a minute. Try nicknames again that were refused before, and don't wait any longer for a change
            // that the server doesn't allow, for example because the last one was too recent. Asking again right away would make that wait longer.
            refusedNicknames.Clear();
            requestedNickname = null;
            UpdateNickname();
        }

        private void Service_CheckInFailed(CheckInResult result)
        {
            isRefused = true;

            string message = result.Status == CheckInStatus.LoginExpired
                ? "Your CnCNet account login has expired. Log in again so that other players can see that you are logged in.".L10N("Client:CnCNet:AccountCheckInExpired")
                : "The CnCNet server did not confirm your account for this nickname.".L10N("Client:CnCNet:AccountCheckInRefused");

            if (!string.IsNullOrEmpty(result.Message))
                message += " " + result.Message;

            connectionManager.MainChannel.AddMessage(new ChatMessage(Color.White, message));
        }
    }
}
