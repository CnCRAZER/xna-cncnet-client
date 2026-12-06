using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

using ClientCore;
using ClientCore.Extensions;

using ClientGUI;

using DTAClient.Domain;
using DTAClient.Domain.Multiplayer;
using DTAClient.Domain.Multiplayer.CnCNet;
using DTAClient.DXGUI.Generic;
using DTAClient.DXGUI.Multiplayer.CnCNet;
using DTAClient.DXGUI.Multiplayer.GameLobby.CommandHandlers;
using DTAClient.Online;
using DTAClient.Online.EventArguments;

using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

using Rampastring.Tools;
using Rampastring.XNAUI;
using Rampastring.XNAUI.XNAControls;
using System.Net;

namespace DTAClient.DXGUI.Multiplayer.GameLobby
{
    public class CnCNetGameLobby : MultiplayerGameLobby, IV3NegotiationHost
    {
        private const int HUMAN_PLAYER_OPTIONS_LENGTH = 3;
        private const int AI_PLAYER_OPTIONS_LENGTH = 2;

        private const double GAME_BROADCAST_INTERVAL = 30.0;
        private const double GAME_BROADCAST_ACCELERATION = 10.0;

        /// <summary>
        /// Seconds from hosting until the game is first announced in the game list.
        /// It was 10 seconds, so a new game stayed invisible for that long.
        /// </summary>
        private const double INITIAL_GAME_BROADCAST_DELAY = 3.0;

        /// <summary>
        /// Seconds from a change of the players, map or game mode until the game list is told,
        /// so that a burst of changes (a player joining sends several) goes out as one broadcast.
        /// </summary>
        private const double GAME_BROADCAST_CHANGE_DELAY = 3.0;

        /// <summary>
        /// The least number of seconds between two broadcasts sent because of such changes.
        /// A broadcast is a long line that uses about half of the server's flood allowance,
        /// so sending it more often would slow down the lobby's own updates.
        /// </summary>
        private const double GAME_BROADCAST_MIN_SPACING = 15.0;

        /// <summary>
        /// The least number of seconds between two broadcasts when the second one tells the game
        /// list that the room became joinable or stopped being joinable (locked, unlocked, full,
        /// a slot freed). Other players act on that, so it may go out sooner than
        /// <see cref="GAME_BROADCAST_MIN_SPACING"/> allows, but only once per that many seconds.
        /// A broadcast costs about 4 to 5 seconds of flood allowance; after this many seconds
        /// the previous one has been paid off.
        /// </summary>
        private const double GAME_BROADCAST_JOINABLE_CHANGE_SPACING = 5.0;

        /// <summary>
        /// A broadcast that is due while the room's own state (game options, players) is still
        /// waiting in the send queue is put off, so that players inside the room are served
        /// first. It is put off no longer than until this many seconds have passed since the
        /// last broadcast. Other clients drop a game from their list about 35 seconds after its
        /// last broadcast, and the regular broadcast every <see cref="GAME_BROADCAST_INTERVAL"/>
        /// seconds is never put off.
        /// </summary>
        private const double GAME_BROADCAST_HOLD_LIMIT = 25.0;

        /// <summary>
        /// Seconds between two checks of whether a broadcast that was put off can go out.
        /// </summary>
        private const double GAME_BROADCAST_HOLD_RECHECK = 1.0;

        /// <summary>
        /// The priority of the automatic room lock when the room fills up. It is below the
        /// room state messages GO, PO and PEO (priority 11), so the player who filled the
        /// room gets the room state first.
        /// </summary>
        private const int AUTOMATIC_LOCK_PRIORITY = 10;

        /// <summary>
        /// The priority of a lock or unlock that goes through the send queue only to keep its
        /// place after an earlier queued one. It is above the game broadcast (20), so the game
        /// list is not told about a free slot before the server has unlocked the room.
        /// </summary>
        private const int ORDERED_LOCK_PRIORITY = 50;

        /// <summary>
        /// A player's notice to the host that its client understands the compact room state
        /// message. Older clients do not send it, and an older host ignores it.
        /// </summary>
        /// <remarks>
        /// Older clients match commands by how they begin, so the names of new commands must
        /// not begin with the name of an existing one (PO, GO, R and so on).
        /// </remarks>
        private const string COMPACT_STATE_CAPABILITY_MESSAGE = "XRC";

        /// <summary>
        /// The compact room state message: the game options, player options and extra player
        /// options in one line, shortened by <see cref="RoomStateCodec"/>. The host sends it
        /// instead of GO, PO and PEO when every player in the room has announced support.
        /// </summary>
        private const string COMPACT_STATE_MESSAGE = "XRS";

        private const int COMPACT_STATE_VERSION = 1;

        /// <summary>
        /// How long the host waits for a new player's <see cref="COMPACT_STATE_CAPABILITY_MESSAGE"/>
        /// before it sends the room state the old way. The notice is the first thing a new
        /// client sends after joining, so it arrives one trip to the server after the join.
        /// The wait only applies when everyone else in the room supports the compact message.
        /// </summary>
        private const double COMPACT_STATE_CAPABILITY_WAIT = 0.6;

        /// <summary>
        /// A compact room state message with more UTF-8 bytes than this is sent as separate
        /// messages instead. The server cuts every line it relays at 512 bytes, and that
        /// includes what it adds in front: the sender's name, ident and host name (up to
        /// about 95 bytes on GameSurge), the command, the channel name and the CTCP framing.
        /// </summary>
        private const int COMPACT_STATE_MAX_BYTES = 350;

        private const int ROOM_STATE_PART_COUNT = 3;
        private const int ROOM_STATE_GAME_OPTIONS = 0;
        private const int ROOM_STATE_PLAYER_OPTIONS = 1;
        private const int ROOM_STATE_PLAYER_EXTRA_OPTIONS = 2;

        private static readonly Color ERROR_MESSAGE_COLOR = Color.Yellow;

        private const string MAP_SHARING_FAIL_MESSAGE = "MAPFAIL";
        private const string MAP_SHARING_DOWNLOAD_REQUEST = "MAPOK";
        private const string MAP_SHARING_UPLOAD_REQUEST = "MAPREQ";
        private const string MAP_SHARING_DISABLED_MESSAGE = "MAPSDISABLED";
        private const string CHEAT_DETECTED_MESSAGE = "CD";
        private const string DICE_ROLL_MESSAGE = "DR";

        public CnCNetGameLobby(
            WindowManager windowManager,
            TopBar topBar,
            CnCNetManager connectionManager,
            TunnelHandler tunnelHandler,
            GameCollection gameCollection,
            CnCNetUserData cncnetUserData,
            MapLoader mapLoader,
            DiscordHandler discordHandler,
            PrivateMessagingWindow pmWindow,
            Random random
        ) : base(windowManager, "MultiplayerGameLobby", topBar, mapLoader, discordHandler, pmWindow, random)
        {
            this.connectionManager = connectionManager;
            localGame = ClientConfiguration.Instance.LocalGame;
            this.tunnelHandler = tunnelHandler;
            this.gameCollection = gameCollection;
            this.cncnetUserData = cncnetUserData;
            this.pmWindow = pmWindow;
            this.random = random;
            this._tunnelMode = (TunnelMode)UserINISettings.Instance.TunnelMode.Value;
            _negotiator = new V3TunnelNegotiationManager(this, tunnelHandler, windowManager);

            gameHostInactiveChecker = ClientConfiguration.Instance.InactiveHostKickEnabled? new GameHostInactiveChecker(WindowManager) : null;

            ctcpCommandHandlers = new CommandHandlerBase[]
            {
                new IntCommandHandler("OR", HandleOptionsRequest),
                new IntCommandHandler("R", HandleReadyRequest),
                new StringCommandHandler("PO", ApplyPlayerOptions),
                new StringCommandHandler(PlayerExtraOptions.CNCNET_MESSAGE_KEY, ApplyPlayerExtraOptions),
                new StringCommandHandler("GO", ApplyGameOptions),
                new StringCommandHandler("STARTV2", NonHostLaunchGameV2),
                new StringCommandHandler("STARTV3", NonHostLaunchGameV3),
                new NotificationHandler("AISPECS", HandleNotification, AISpectatorsNotification),
                new NotificationHandler("GETREADY", HandleNotification, GetReadyNotification),
                new NotificationHandler("INSFSPLRS", HandleNotification, InsufficientPlayersNotification),
                new NotificationHandler("TMPLRS", HandleNotification, TooManyPlayersNotification),
                new NotificationHandler("CLRS", HandleNotification, SharedColorsNotification),
                new NotificationHandler("SLOC", HandleNotification, SharedStartingLocationNotification),
                new NotificationHandler("LCKGME", HandleNotification, LockGameNotification),
                new IntNotificationHandler("NVRFY", HandleIntNotification, NotVerifiedNotification),
                new IntNotificationHandler("INGM", HandleIntNotification, StillInGameNotification),
                new StringCommandHandler(MAP_SHARING_UPLOAD_REQUEST, HandleMapUploadRequest),
                new StringCommandHandler(MAP_SHARING_FAIL_MESSAGE, HandleMapTransferFailMessage),
                new StringCommandHandler(MAP_SHARING_DOWNLOAD_REQUEST, HandleMapDownloadRequest),
                new NoParamCommandHandler(MAP_SHARING_DISABLED_MESSAGE, HandleMapSharingBlockedMessage),
                new NoParamCommandHandler("STRTD", GameStartedNotification),
                new NoParamCommandHandler("RETURN", ReturnNotification),
                new IntCommandHandler("TNLPNG", HandleTunnelPing),
                new StringCommandHandler("FHSH", FileHashNotification),
                new StringCommandHandler("MM", CheaterNotification),
                new StringCommandHandler(DICE_ROLL_MESSAGE, HandleDiceRollResult),
                new NoParamCommandHandler(CHEAT_DETECTED_MESSAGE, HandleCheatDetectedMessage),
                new StringCommandHandler(TunnelNegotiationCommands.ChangeTunnelServer, HandleTunnelServerChangeMessage),
                new StringCommandHandler(TunnelNegotiationCommands.NegotiationReport, HandleNegotiationReportMessage),
                new StringCommandHandler(TunnelNegotiationCommands.RenegotiateAll, HandleRenegotiateAll),
                new StringCommandHandler("GSETTINGS", ApplyGameLobbySettings),
                new StringCommandHandler(COMPACT_STATE_CAPABILITY_MESSAGE, HandleCompactStateCapability),
                new StringCommandHandler(COMPACT_STATE_MESSAGE, ApplyCompactRoomState)
            };

            MapSharer.MapDownloadFailed += MapSharer_MapDownloadFailed;
            MapSharer.MapDownloadComplete += MapSharer_MapDownloadComplete;
            MapSharer.MapUploadFailed += MapSharer_MapUploadFailed;
            MapSharer.MapUploadComplete += MapSharer_MapUploadComplete;

            AddChatBoxCommand(new ChatBoxCommand("TUNNELINFO",
                "View tunnel server information".L10N("Client:Main:TunnelInfoCommand"), false, PrintTunnelServerInformation));
            AddChatBoxCommand(new ChatBoxCommand("CHANGETUNNEL",
                "Change the used CnCNet tunnel server (game host only)".L10N("Client:Main:ChangeTunnelCommand"),
                true, (s) => ShowTunnelSelectionWindow("Select tunnel server:".L10N("Client:Main:SelectTunnelServerCommand"))));
            AddChatBoxCommand(new ChatBoxCommand("DOWNLOADMAP",
                "Download a map from CNCNet's map server using a map ID and an optional filename.\nExample: \"/downloadmap MAPID [2] My Battle Map\"".L10N("Client:Main:DownloadMapCommandDescription"),
                false, DownloadMapByIdCommand));
            AddChatBoxCommand(new ChatBoxCommand("NEGSTATUS",
                "Toggle the tunnel negotiation status display".L10N("Client:Main:NegStatusCommand"),
                false, ToggleNegotiationStatus));
            AddChatBoxCommand(new ChatBoxCommand("NS",
                "Shorthand for /NEGSTATUS".L10N("Client:Main:NSCommand"),
                false, ToggleNegotiationStatus));
            AddChatBoxCommand(new ChatBoxCommand("RENEGOTIATE",
                "Force all players to renegotiate tunnel connections (V3 Dynamic, host only)".L10N("Client:Main:RenegotiateCommand"),
                true, RenegotiateAllCommand));
        }

        public event EventHandler GameLeft;

        private TunnelHandler tunnelHandler;
        private TunnelSelectionWindow tunnelSelectionWindow;
        private GameLobbySettingsWindow gameLobbySettingsWindow;
        private XNAClientButton btnChangeTunnel;
        private XNAClientButton btnGameLobbySettings;
        private XNAClientButton? btnNegotiationStatus;

        private Channel channel;
        private CnCNetManager connectionManager;
        private string localGame;

        private readonly GameHostInactiveChecker gameHostInactiveChecker;

        private GameCollection gameCollection;
        private CnCNetUserData cncnetUserData;
        private readonly PrivateMessagingWindow pmWindow;
        private GlobalContextMenu globalContextMenu;

        private string hostName;

        private CommandHandlerBase[] ctcpCommandHandlers;

        private IRCColor chatColor;

        private XNATimerControl gameBroadcastTimer;

        /// <summary>
        /// Ends the wait for a new player's <see cref="COMPACT_STATE_CAPABILITY_MESSAGE"/>.
        /// A control of its own, added to the window manager directly, because the lobby
        /// itself is not updated while the host looks at another tab.
        /// </summary>
        private XNATimerControl roomStateWaitTimer;

        /// <summary>
        /// The players, map and game mode as of the last game broadcast, or null before the first one.
        /// </summary>
        private string lastGameBroadcastSummary;

        private DateTime lastGameBroadcastTime = DateTime.MinValue;

        /// <summary>
        /// Whether the last game broadcast showed the room as joinable (not locked and not full).
        /// </summary>
        private bool lastGameBroadcastJoinable;

        /// <summary>
        /// When a broadcast last went out sooner than <see cref="GAME_BROADCAST_MIN_SPACING"/>
        /// after the one before it.
        /// </summary>
        private DateTime lastEarlyGameBroadcastTime = DateTime.MinValue;

        /// <summary>
        /// Set once a lock of this room went through the send queue instead of being sent at
        /// once. From then on every lock and unlock of the room goes through the queue, so
        /// that they reach the server in the order they were made.
        /// </summary>
        private bool lockChangesUseQueue;

        /// <summary>
        /// The players whose clients have announced that they understand the compact room
        /// state message. Kept by the host only.
        /// </summary>
        private readonly HashSet<string> compactStateCapablePlayers = new HashSet<string>();

        /// <summary>
        /// Players who joined and have not been sent the room state yet, because the host is
        /// waiting to learn whether their client understands the compact message, with the
        /// time until which the host waits for each. Players who join close together wait
        /// together, and stay in here until the room state is sent to all of them.
        /// </summary>
        private readonly Dictionary<string, DateTime> playersAwaitingRoomState = new Dictionary<string, DateTime>();

        /// <summary>
        /// The parts of the room state that changed and wait to go out in one compact message
        /// at the start of the next frame. A part that did not change is null.
        /// </summary>
        private readonly string[] pendingRoomStateParts = new string[ROOM_STATE_PART_COUNT];

        /// <summary>
        /// The parts that the last compact message handed to the send queue carried. If that
        /// message is still waiting there, the next one replaces it and has to carry them too.
        /// </summary>
        private readonly string[] queuedRoomStateParts = new string[ROOM_STATE_PART_COUNT];

        /// <summary>
        /// For each part of the room state, the command of the last message of its own (GO, PO
        /// or PEO) handed to the send queue. If it is still waiting there when a compact
        /// message with a newer copy of that part is queued, it is taken out of the queue.
        /// </summary>
        private readonly string[] lastOwnRoomStateCommands = new string[ROOM_STATE_PART_COUNT];

        private bool roomStateFlushScheduled;

        /// <summary>
        /// How long to wait before a game broadcast that was put off is looked at again.
        /// </summary>
        private TimeSpan heldGameBroadcastRecheck;

        private int playerLimit;

        protected override int MaxPlayerCount => playerLimit;

        private bool closed = false;

        private int skillLevel = ClientConfiguration.Instance.DefaultSkillLevelIndex;

        private string gameRoomName;

        private bool isCustomPassword = false;

        /// <summary>
        /// The hash of our game files, or null while it is still being calculated
        /// in the background after joining or hosting a game.
        /// </summary>
        private string gameFilesHash;

        /// <summary>
        /// Counts the game rooms entered. A background task started for one room
        /// compares it to find out that the room has been left in the meantime.
        /// </summary>
        private int gameRoomSerial;

        /// <summary>
        /// Set while the host waits for a V2 tunnel server to answer the request for player ports.
        /// </summary>
        private bool v2TunnelPortRequestPending;

        /// <summary>
        /// File hashes that players reported to us as the host before our own hash was ready.
        /// </summary>
        private readonly List<(string Sender, string FilesHash)> pendingPlayerFileHashes = new List<(string Sender, string FilesHash)>();

        /// <summary>
        /// On non-host clients: tracks map SHA1s for which the host has already communicated
        /// their final result (either MAPOK or MAPFAIL). Used to prevent the client from
        /// sending repeated MAPREQ messages when the host has already tried.
        /// </summary>
        private List<string> hostUploadedMaps = new List<string>();
        private List<string> chatCommandDownloadedMaps = new List<string>();

        private MapSharingConfirmationPanel mapSharingConfirmationPanel;

        private Random random;

        private readonly V3TunnelNegotiationManager _negotiator;
        private TunnelMode _tunnelMode;

        /// <summary>
        /// Set to true if the host has selected a tunnel server that this client
        /// cannot resolve, which prevents this client from readying up / launching.
        /// </summary>
        private bool tunnelErrorMode;
        private bool _allNegotiationsCompleteMessageShown;
        private TunnelNegotiationStatusPanel _negotiationStatusPanel;

        /// <summary>
        /// The SHA1 of the latest selected map.
        /// Used for map sharing.
        /// </summary>
        private string lastMapSHA1;

        /// <summary>
        /// The SHA1 of the map the local player last agreed to download through map sharing.
        /// </summary>
        private string confirmedMapDownloadSHA1;

        /// <summary>
        /// The map name of the latest selected map.
        /// Used for map sharing.
        /// </summary>
        private string lastMapName;

        /// <summary>
        /// The game mode of the latest selected map.
        /// Used for map sharing.
        /// </summary>
        private string lastGameMode;

        public override void Initialize()
        {
            IniNameOverride = nameof(CnCNetGameLobby);
            base.Initialize();

            if (gameHostInactiveChecker != null)
            {
                MouseMove += (sender, args) => gameHostInactiveChecker.Reset();
                gameHostInactiveChecker.CloseEvent += GameHostInactiveChecker_CloseEvent;
            }

            btnChangeTunnel = FindChild<XNAClientButton>(nameof(btnChangeTunnel));
            btnChangeTunnel.LeftClick += BtnChangeTunnel_LeftClick;

            btnGameLobbySettings = FindChild<XNAClientButton>(nameof(btnGameLobbySettings), optional: true);
            btnGameLobbySettings?.LeftClick += BtnGameLobbySettings_LeftClick;

            gameBroadcastTimer = new XNATimerControl(WindowManager);
            gameBroadcastTimer.AutoReset = true;
            gameBroadcastTimer.Interval = TimeSpan.FromSeconds(GAME_BROADCAST_INTERVAL);
            gameBroadcastTimer.Enabled = false;
            gameBroadcastTimer.TimeElapsed += GameBroadcastTimer_TimeElapsed;

            roomStateWaitTimer = new XNATimerControl(WindowManager);
            roomStateWaitTimer.AutoReset = false;
            roomStateWaitTimer.Interval = TimeSpan.FromSeconds(COMPACT_STATE_CAPABILITY_WAIT);
            roomStateWaitTimer.TimeElapsed += RoomStateWaitTimer_TimeElapsed;

            tunnelSelectionWindow = new TunnelSelectionWindow(WindowManager, tunnelHandler);
            tunnelSelectionWindow.Initialize();
            tunnelSelectionWindow.DrawOrder = 1;
            tunnelSelectionWindow.UpdateOrder = 1;
            DarkeningPanel.AddAndInitializeWithControl(WindowManager, tunnelSelectionWindow);
            tunnelSelectionWindow.CenterOnParent();
            tunnelSelectionWindow.Disable();
            tunnelSelectionWindow.TunnelSelected += TunnelSelectionWindow_TunnelSelected;

            gameLobbySettingsWindow = new GameLobbySettingsWindow(WindowManager);
            gameLobbySettingsWindow.Initialize();
            gameLobbySettingsWindow.DrawOrder = 1;
            gameLobbySettingsWindow.UpdateOrder = 1;
            DarkeningPanel.AddAndInitializeWithControl(WindowManager, gameLobbySettingsWindow);
            gameLobbySettingsWindow.CenterOnParent();
            gameLobbySettingsWindow.Disable();
            gameLobbySettingsWindow.SettingsChanged += GameLobbySettingsWindow_SettingsChanged;

            mapSharingConfirmationPanel = new MapSharingConfirmationPanel(WindowManager);
            MapPreviewBox.AddChild(mapSharingConfirmationPanel);
            mapSharingConfirmationPanel.MapDownloadConfirmed += MapSharingConfirmationPanel_MapDownloadConfirmed;

            WindowManager.AddAndInitializeControl(gameBroadcastTimer);
            WindowManager.AddAndInitializeControl(roomStateWaitTimer);

            globalContextMenu = new GlobalContextMenu(WindowManager, connectionManager, cncnetUserData, pmWindow);
            AddChild(globalContextMenu);

            MultiplayerNameRightClicked += MultiplayerName_RightClick;

            _negotiationStatusPanel = new TunnelNegotiationStatusPanel(WindowManager);
            _negotiationStatusPanel.Name = nameof(_negotiationStatusPanel);
            _negotiationStatusPanel.X = Width - _negotiationStatusPanel.Width - 10;
            _negotiationStatusPanel.Y = MapPreviewBox.Y;
            _negotiationStatusPanel.RenegotiateAllRequested += (s, e) => TriggerRenegotiateAll();
            AddChild(_negotiationStatusPanel);

            btnNegotiationStatus = FindChild<XNAClientButton>(nameof(btnNegotiationStatus), optional: true);
            if (btnNegotiationStatus != null)
                btnNegotiationStatus?.LeftClick += (s, e) => ToggleNegotiationStatus(string.Empty);

            PostInitialize();
        }

        private void MultiplayerName_RightClick(object sender, MultiplayerNameRightClickedEventArgs args)
        {
            globalContextMenu.Show(new GlobalContextMenuData()
            {
                PlayerName = args.PlayerName,
                PreventJoinGame = true
            }, GetCursorPoint());
        }

        private void BtnChangeTunnel_LeftClick(object sender, EventArgs e) => ShowTunnelSelectionWindow("Select tunnel server:".L10N("Client:Main:SelectTunnelServer"));

        private void GameBroadcastTimer_TimeElapsed(object sender, EventArgs e)
        {
            // The room became joinable and then not joinable again (or the other way round)
            // before the early broadcast for it went out. There is nothing urgent left to
            // tell, so the usual spacing applies again.
            if (lastGameBroadcastSummary != null && IsGameJoinable() == lastGameBroadcastJoinable &&
                GetTimeUntilBroadcastSpacingAllows() > TimeSpan.Zero)
            {
                heldGameBroadcastRecheck = GetTimeUntilBroadcastSpacingAllows();
                WindowManager.AddCallback(new Action(RecheckHeldGameBroadcast), null);
                return;
            }

            if (ShouldHoldGameBroadcast())
            {
                // The timer restarts with its full interval right after this handler returns,
                // so the shorter time has to be set once the handler is done.
                heldGameBroadcastRecheck = TimeSpan.FromSeconds(GAME_BROADCAST_HOLD_RECHECK);
                WindowManager.AddCallback(new Action(RecheckHeldGameBroadcast), null);
                return;
            }

            BroadcastGame();
        }

        /// <summary>
        /// Whether a game broadcast that is due now should wait, because the room's own state
        /// is still waiting in the send queue. See <see cref="GAME_BROADCAST_HOLD_LIMIT"/>.
        /// </summary>
        private bool ShouldHoldGameBroadcast()
        {
            if (!IsHost || lastGameBroadcastSummary == null)
                return false;

            if ((DateTime.UtcNow - lastGameBroadcastTime).TotalSeconds >= GAME_BROADCAST_HOLD_LIMIT)
                return false;

            if (playersAwaitingRoomState.Count > 0)
                return true;

            return connectionManager.IsAnyMessageQueued(
                QueuedMessageType.GAME_ROOM_STATE_MESSAGE,
                QueuedMessageType.GAME_SETTINGS_MESSAGE,
                QueuedMessageType.GAME_PLAYERS_MESSAGE,
                QueuedMessageType.GAME_PLAYERS_EXTRA_MESSAGE);
        }

        private void RecheckHeldGameBroadcast()
        {
            if (!IsHost || !gameBroadcastTimer.Enabled)
                return;

            if (gameBroadcastTimer.GetTime() > heldGameBroadcastRecheck)
                gameBroadcastTimer.SetTime(heldGameBroadcastRecheck);
        }

        public void SetUp(Channel channel, bool isHost, int playerLimit,
            CnCNetTunnel tunnel, string hostName, bool isCustomPassword,
            int skillLevel)
        {
            this.channel = channel;
            channel.MessageAdded += Channel_MessageAdded;
            channel.CTCPReceived += Channel_CTCPReceived;
            channel.UserKicked += Channel_UserKicked;
            channel.UserQuitIRC += Channel_UserQuitIRC;
            channel.UserLeft += Channel_UserLeft;
            channel.UserAdded += Channel_UserAdded;
            channel.UserNameChanged += Channel_UserNameChanged;
            channel.UserListReceived += Channel_UserListReceived;

            this.hostName = hostName;
            this.playerLimit = playerLimit;
            this.isCustomPassword = isCustomPassword;
            this.skillLevel = ClientConfiguration.Instance.NormalizeSkillLevel(skillLevel);
            this.gameRoomName = channel.UIName;
            tunnelErrorMode = false;
            
            hostUploadedMaps.Clear();
            chatCommandDownloadedMaps.Clear();

            _negotiator.RegenerateV3PlayerInfos();

            this._tunnelMode = TunnelModeExtensions.FromTunnel(tunnel);

            if (isHost)
            {
                RandomSeed = random.Next();
                RefreshMapSelectionUI();
                btnGameLobbySettings?.Enable();
                StartInactiveCheck();
            }
            else
            {

                channel.ChannelModesChanged += Channel_ChannelModesChanged;
                AIPlayers.Clear();
                btnGameLobbySettings?.Disable();
            }

            if (_tunnelMode != TunnelMode.V3Dynamic)
                tunnelHandler.CurrentTunnel = tunnel;

            tunnelHandler.CurrentTunnelPinged += TunnelHandler_CurrentTunnelPinged;
            connectionManager.ConnectionLost += ConnectionManager_ConnectionLost;
            connectionManager.Disconnected += ConnectionManager_Disconnected;

            Refresh(isHost);

            if (IsHost)
                btnChangeTunnel.Enable();
            else
                btnChangeTunnel.Disable();

            _negotiationStatusPanel.SetIsHost(IsHost);
            if (_tunnelMode == TunnelMode.V3Dynamic)
                btnNegotiationStatus?.Enable();
            else
                btnNegotiationStatus?.Disable();
        }

        private void TunnelHandler_CurrentTunnelPinged(object sender, EventArgs e) => UpdatePing();

        /// <summary>
        /// The tunnel ping this client last reported to the lobby, or null if none was sent.
        /// </summary>
        private int? lastSentTunnelPing;

        private DateTime lastTunnelPingSentAt;

        /// <summary>
        /// How many of the next tunnel ping results must be reported even if unchanged,
        /// for example because a player joined who has not seen our ping yet.
        /// </summary>
        private int tunnelPingResendCount = 1;

        /// <summary>
        /// The tunnel is pinged every 20 seconds. Reporting every result costs every
        /// player one IRC line each time, so only report a ping that changed noticeably,
        /// one that a new player has not seen yet, and otherwise once a minute.
        /// </summary>
        private bool ShouldSendTunnelPing(int ping)
        {
            const int minimumChangeMs = 10;
            TimeSpan maximumInterval = TimeSpan.FromSeconds(60);

            if (tunnelPingResendCount > 0 || lastSentTunnelPing == null)
                return true;

            int lastPing = lastSentTunnelPing.Value;

            // Switching between a known and an unknown (negative) ping always counts as a change
            if ((lastPing < 0) != (ping < 0))
                return true;

            if (Math.Abs(ping - lastPing) >= minimumChangeMs)
                return true;

            return DateTime.UtcNow - lastTunnelPingSentAt >= maximumInterval;
        }

        private void UpdateNegotiationUI()
        {
            if (_tunnelMode != TunnelMode.V3Dynamic || !_negotiationStatusPanel.Enabled)
            {
                _negotiationStatusPanel.Disable();
                return;
            }

            var playerNames = Players.Select(p => p.Name).ToList();
            _negotiationStatusPanel.UpdateNegotiationStatus(playerNames, _negotiator.NegotiationData, inferInProgress: true);

            if (IsHost)
            {
                var summary = _negotiator.NegotiationData.GetStatusSummary(playerNames);
                Logger.Log($"Negotiation Status: {summary}");
            }
        }

        private void ToggleNegotiationStatus(string args)
        {
            if (_tunnelMode != TunnelMode.V3Dynamic)
            {
                AddNotice("Negotiation status is only available when using dynamic tunnels.".L10N("Client:Main:NegStatusOnlyDynamic"));
                return;
            }

            if (_negotiationStatusPanel.Enabled)
            {
                _negotiationStatusPanel.Disable();
            }
            else
            {
                _negotiationStatusPanel.Enable();
                UpdateNegotiationUI();
            }
        }

        private void GameHostInactiveChecker_CloseEvent(object sender, EventArgs e) => LeaveGameLobby();

        /// <summary>
        /// Calculates the hash of our game files on a background thread and reports it
        /// to the host when it is ready.
        /// </summary>
        /// <remarks>
        /// Hashing reads the game executable, the client binaries and the game's INI files.
        /// It used to run on the UI thread, which froze the client for a moment every time
        /// a game room was joined or hosted. What is sent is unchanged; a non-host player's
        /// FHSH message just leaves when the hash is ready instead of right away.
        /// </remarks>
        private void StartGameFilesHashCalculation()
        {
            gameFilesHash = null;
            pendingPlayerFileHashes.Clear();

            int serial = ++gameRoomSerial;

            RunOnBackgroundThread(() =>
            {
                string hash;

                try
                {
                    FileHashCalculator fhc = new FileHashCalculator();
                    fhc.CalculateHashes();
                    hash = fhc.GetCompleteHash();
                }
                catch (Exception ex)
                {
                    // Report an empty hash rather than none, so that the host still hears from us.
                    Logger.Log("Calculating the game files hash failed: " + ex);
                    hash = string.Empty;
                }

                WindowManager.AddCallback(new Action<int, string>(OnGameFilesHashCalculated), serial, hash);
            });
        }

        /// <summary>
        /// Runs work on a thread of its own instead of the shared thread pool. The tunnel ping
        /// tasks can keep every pool thread busy for seconds, and work queued behind them
        /// (measured: the file hash after joining a room) then waits that long to start.
        /// </summary>
        private static void RunOnBackgroundThread(Action action)
            => new Thread(() => action()) { IsBackground = true }.Start();

        private void OnGameFilesHashCalculated(int serial, string hash)
        {
            // The room was left (and maybe another one joined) while the hash was being calculated
            if (serial != gameRoomSerial || channel == null)
                return;

            gameFilesHash = hash;

            if (!IsHost)
            {
                channel.SendCTCPMessage("FHSH " + gameFilesHash, QueuedMessageType.SYSTEM_MESSAGE, 10);
                return;
            }

            var reportedHashes = new List<(string Sender, string FilesHash)>(pendingPlayerFileHashes);
            pendingPlayerFileHashes.Clear();

            foreach (var (sender, filesHash) in reportedHashes)
                CompareFilesHashWithPlayer(sender, filesHash);
        }

        public void StartInactiveCheck()
        {
            if (isCustomPassword)
                return;

            gameHostInactiveChecker?.Start();
        }

        public void StopInactiveCheck() => gameHostInactiveChecker?.Stop();

        public void OnJoined()
        {
            compactStateCapablePlayers.Clear();
            playersAwaitingRoomState.Clear();
            Array.Clear(pendingRoomStateParts, 0, ROOM_STATE_PART_COUNT);
            Array.Clear(queuedRoomStateParts, 0, ROOM_STATE_PART_COUNT);
            Array.Clear(lastOwnRoomStateCommands, 0, ROOM_STATE_PART_COUNT);

            // The first line a player sends, so that the host has it before it decides in
            // which form to send the room state. An older host ignores it.
            if (!IsHost)
            {
                channel.SendCTCPMessage(COMPACT_STATE_CAPABILITY_MESSAGE + " " + COMPACT_STATE_VERSION,
                    QueuedMessageType.SYSTEM_MESSAGE, 20);
            }

            StartGameFilesHashCalculation();

            if (IsHost)
            {
                connectionManager.SendCustomMessage(new QueuedMessage(
                    string.Format("MODE {0} +klnNs {1} {2}", channel.ChannelName,
                    channel.Password, playerLimit),
                    QueuedMessageType.SYSTEM_MESSAGE, 50));

                connectionManager.SendCustomMessage(new QueuedMessage(
                    string.Format("TOPIC {0} :{1}", channel.ChannelName,
                    ProgramConstants.CNCNET_PROTOCOL_REVISION + ";" + localGame.ToLower()),
                    QueuedMessageType.SYSTEM_MESSAGE, 50));

                lastGameBroadcastSummary = null;
                lastEarlyGameBroadcastTime = DateTime.MinValue;
                lockChangesUseQueue = false;
                gameBroadcastTimer.Enabled = true;
                gameBroadcastTimer.Start();
                gameBroadcastTimer.SetTime(TimeSpan.FromSeconds(INITIAL_GAME_BROADCAST_DELAY));
            }

            TopBar.AddPrimarySwitchable(this);
            TopBar.SwitchToPrimary();
            WindowManager.SelectedControl = tbChatInput;
            ResetAutoReadyCheckbox();

            // This object is reused for every game room, so forget the previous room's report
            lastSentTunnelPing = null;
            tunnelPingResendCount = 1;
            UpdatePing();
            UpdateDiscordPresence(true);
        }

        private void UpdatePing()
        {
            if (tunnelHandler.CurrentTunnel == null || _tunnelMode == TunnelMode.V3Dynamic)
                return;

            int ping = tunnelHandler.CurrentTunnel.Ping.Milliseconds;

            if (ShouldSendTunnelPing(ping))
            {
                channel.SendCTCPMessage("TNLPNG " + ping, QueuedMessageType.TUNNEL_PING_MESSAGE, QueuedMessagePriority.BACKGROUND, true);
                lastSentTunnelPing = ping;
                lastTunnelPingSentAt = DateTime.UtcNow;
                tunnelPingResendCount = Math.Max(0, tunnelPingResendCount - 1);
            }

            PlayerInfo pInfo = Players.Find(p => p.Name.Equals(ProgramConstants.PLAYERNAME));
            if (pInfo != null)
            {
                pInfo.Ping = tunnelHandler.CurrentTunnel.Ping;
                UpdatePlayerPingIndicator(pInfo);
                CopyPlayerDataToUI();
            }
        }

        protected override void CopyPlayerDataToUI()
        {
            base.CopyPlayerDataToUI();

            for (int i = AIPlayers.Count + Players.Count; i < MAX_PLAYER_COUNT; i++)
            {
                StatusIndicators[i].SwitchTexture(
                    i < playerLimit ? PlayerSlotState.Empty : PlayerSlotState.Unavailable);
            }
        }

        /// <summary>
        /// Updates player ping indicator with V3 tunnel information if available.
        /// </summary>
        protected override void UpdatePlayerPingIndicator(PlayerInfo pInfo,
            NegotiationStatus? negotiationStatus = null,
            string? tooltipText = null)
        {
            // In dynamic mode there is no connection to yourself, so the local player
            // gets a blank (but equally sized) indicator instead of a ping icon.
            if (_tunnelMode == TunnelMode.V3Dynamic && pInfo.Name == ProgramConstants.PLAYERNAME)
            {
                HidePlayerPingIndicator(pInfo);
                return;
            }

            if (_tunnelMode == TunnelMode.V3Dynamic)
            {
                // Derive the icon from the pair's merged status instead of the event that
                // triggered this update. Events can arrive out of order (e.g. the peer's stale
                // Succeeded report landing mid-renegotiation) and full UI refreshes like
                // CopyPlayerDataToUI pass no status at all — both would flicker the icon
                // between the negotiating icon and a ping icon while a negotiation runs.
                negotiationStatus = _negotiator.NegotiationData.GetNegotiationStatus(ProgramConstants.PLAYERNAME, pInfo.Name);
            }

            if (tooltipText != null)
            {
                base.UpdatePlayerPingIndicator(pInfo, negotiationStatus, tooltipText);
                return;
            }

            if (_tunnelMode == TunnelMode.V3Dynamic)
            {
                var v3Info = _negotiator.FindPlayer(pInfo.Name);
                tooltipText = BuildV3Tooltip(pInfo, v3Info, negotiationStatus);
            }
            else
            {
                tooltipText = "Ping:".L10N("Client:Main:PlayerInfoPing") + " " + pInfo.Ping.ToString();
            }

            base.UpdatePlayerPingIndicator(pInfo, negotiationStatus, tooltipText);
        }

        protected override Texture2D GetTextureForPing(PingValue ping)
            => _tunnelMode == TunnelMode.V3Dynamic
                ? PingTextures[PingQualityVisuals.GetTextureIndex(PingQualityRules.GetV3Tier(ping))]
                : base.GetTextureForPing(ping);

        /// <summary>
        /// Builds a tooltip for V3 dynamic tunnel ping indicator
        /// </summary>
        private string BuildV3Tooltip(PlayerInfo pInfo, V3PlayerInfo v3Info, NegotiationStatus? status)
        {
            if (status == NegotiationStatus.InProgress)
                return "Negotiating tunnel...".L10N("Client:Main:NegotiatingTunnel");

            if (status == NegotiationStatus.Failed)
                return "Tunnel negotiation failed".L10N("Client:Main:TunnelNegotiationFailed");

            if (v3Info?.Tunnel != null && status is null or NegotiationStatus.Succeeded)
            {
                // NegotiatedPacketLoss is set on both peers (decider measures it, non-decider
                // receives it in the TunnelChoice packet), so both sides display correct stats.
                string tooltip = "Ping:".L10N("Client:Main:PlayerInfoPing") + " " + pInfo.Ping.ToString() + "\n" +
                                 "Tunnel:".L10N("Client:Main:Tunnel") + " " + v3Info.Tunnel.Name;

                if (v3Info.NegotiatedPacketLoss.HasValue)
                    tooltip += "\n" + "Packet Loss:".L10N("Client:Main:PacketLoss") + " " + $"{v3Info.NegotiatedPacketLoss.Value:F1}%";

                return tooltip;
            }

            // NotStarted or no tunnel assigned
            return "Ping:".L10N("Client:Main:PlayerInfoPing") + " " + pInfo.Ping.ToString();
        }

        private void PrintTunnelServerInformation(string s)
        {
            // V3 dynamic (per-player)
            if (_tunnelMode == TunnelMode.V3Dynamic)
            {
                AddNotice("V3 Tunnel Mode - Per-player tunnel information:".L10N("Client:Main:V3TunnelHeader"));

                foreach (var v3Player in _negotiator.PlayerInfos.Where(p => p.Name != ProgramConstants.PLAYERNAME))
                {
                    var t = v3Player.Tunnel;

                    if (t != null)
                    {
                        var negotiatedPing = _negotiator.NegotiationData.GetPing(ProgramConstants.PLAYERNAME, v3Player.Name);
                        string pingDisplay = negotiatedPing.HasValue ? negotiatedPing.Value.ToString() : "Unknown".L10N("Client:Main:UnknownPing");

                        AddNotice(string.Format(
                            "{0}: {1} {2} (Ping: {3}) (Players: {4}/{5}) (Official: {6}) Version: {7}"
                                .L10N("Client:Main:V3TunnelInfo"),

                            v3Player.Name,
                            t.Name,
                            t.Country,
                            pingDisplay,
                            t.Clients,
                            t.MaxClients,
                            t.Official,
                            t.Version.ToString()
                        ));
                    }
                    else
                    {
                        AddNotice(string.Format(
                           "{0}: Not negotiated yet".L10N("Client:Main:V3TunnelNotNegotiated"),
                            v3Player.Name
                        ));
                    }
                }
            }

            // V2 legacy tunnels or V3 static with a single tunnel
            else if (tunnelHandler.CurrentTunnel == null)
            {
                AddNotice("Tunnel server unavailable!".L10N("Client:Main:TunnelUnavailable"));
            }
            else
            {
                var t = tunnelHandler.CurrentTunnel;

                AddNotice(string.Format(
                    "Current tunnel server: {0} {1} (Players: {2}/{3}) (Official: {4}) Version: {5}"
                        .L10N("Client:Main:TunnelInfo"),
                    t.Name,
                    t.Country,
                    t.Clients,
                    t.MaxClients,
                    t.Official,
                    t.Version.ToString()
                ));
            }
        }

        private void ShowTunnelSelectionWindow(string description)
        {
            tunnelSelectionWindow.Open(description,
                tunnelHandler.CurrentTunnel,
                _tunnelMode);
        }

        private void TunnelSelectionWindow_TunnelSelected(object sender, TunnelSelectedEventArgs e)
        {
            HandleTunnelModeChange(e.Mode, true, autoSelectTunnel: e.Mode == TunnelMode.V3Dynamic);

            if (e.Mode != TunnelMode.V3Dynamic && e.Tunnel != null)
            {
                channel.SendCTCPMessage($"{TunnelNegotiationCommands.ChangeTunnelServer} {e.Tunnel.Address}:{e.Tunnel.Port}",
                    QueuedMessageType.SYSTEM_MESSAGE, 10);
                AddNotice(string.Format("Changed the tunnel server to: {0}".L10N("Client:Main:YouChangedTunnel"), e.Tunnel.Name));
                HandleTunnelServerChange(e.Tunnel);
            }

            OnGameOptionChanged();
            ClearReadyStatuses();
        }

        private void BtnGameLobbySettings_LeftClick(object sender, EventArgs e)
        {
            if (!IsHost)
                return;

            string displayPassword = isCustomPassword ? channel.Password : string.Empty;
            gameLobbySettingsWindow.Open(gameRoomName, playerLimit, skillLevel, displayPassword);
        }

        private void GameLobbySettingsWindow_SettingsChanged(object sender, GameLobbySettingsEventArgs e)
        {
            if (!IsHost)
                return;

            UpdateGameLobbySettings(e.GameRoomName, e.MaxPlayers, e.SkillLevel, e.Password);
        }

        private void UpdateGameLobbySettings(string newGameRoomName, int newMaxPlayers, int newSkillLevel, string newPassword)
        {
            if (!IsHost)
                return;

            bool gameNameChanged = gameRoomName != newGameRoomName;
            bool maxPlayersChanged = playerLimit != newMaxPlayers;
            int normalizedSkillLevel = ClientConfiguration.Instance.NormalizeSkillLevel(newSkillLevel);
            bool skillLevelChanged = skillLevel != normalizedSkillLevel;

            string currentUserPassword = isCustomPassword ? channel.Password : string.Empty;
            bool passwordChanged = currentUserPassword != newPassword;

            // ensure max players isn't less than current player count
            if (newMaxPlayers < Players.Count + AIPlayers.Count)
            {
                AddNotice(string.Format("Cannot reduce maximum players to {0} with {1} players currently in game."
                    .L10N("Client:Main:CannotReduceMaxPlayers"), newMaxPlayers, Players.Count + AIPlayers.Count));
                return;
            }

            string oldGameRoomName = gameRoomName;
            bool oldIsCustomPassword = isCustomPassword;
            int oldPlayerLimit = playerLimit;
            gameRoomName = newGameRoomName;
            channel.UIName = newGameRoomName;
            playerLimit = newMaxPlayers;
            skillLevel = normalizedSkillLevel;

            if (passwordChanged)
            {
                // if new password is empty, generate password from channel name
                string actualNewPassword = newPassword;
                if (string.IsNullOrEmpty(newPassword))
                {
                    actualNewPassword = Utilities.CalculateSHA1ForString(channel.ChannelName).Substring(0, 10);
                    isCustomPassword = false;
                }
                else
                {
                    isCustomPassword = true;
                }

                channel.ChangePassword(actualNewPassword, 10);
            }

            if (maxPlayersChanged)
                channel.ChangeUserLimit(playerLimit, 10);

            BroadcastGameLobbySettings();

            if (gameNameChanged)
            {
                AddNotice(string.Format("Game room name changed from \"{0}\" to \"{1}\"."
                    .L10N("Client:Main:GameNameChanged"), oldGameRoomName, gameRoomName));
            }

            if (maxPlayersChanged)
            {
                CopyPlayerDataToUI();
                AddNotice(string.Format("Maximum players changed to {0}."
                    .L10N("Client:Main:MaxPlayersChanged"), newMaxPlayers));

                if (!Locked && Players.Count >= playerLimit)
                {
                    AddNotice("Player limit reached. The game room has been locked.".L10N("Client:Main:GameRoomNumberLimitReached"));
                    LockGame();
                }
                else if (Locked && Players.Count >= oldPlayerLimit && Players.Count < playerLimit && !ProgramConstants.IsInGame)
                {
                    UnlockGame(true);
                }
            }

            if (skillLevelChanged)
            {
                string[] skillLevelOptions = ClientConfiguration.Instance.GetSkillLevelOptions();
                string skillLevelName = skillLevelOptions[skillLevel];
                string localizedSkillLevel = skillLevelName.L10N($"INI:ClientDefinitions:SkillLevel:{skillLevel}");
                AddNotice(string.Format("Skill level changed to {0}."
                    .L10N("Client:Main:SkillLevelChanged"), localizedSkillLevel));
            }

            if (passwordChanged)
            {
                if (string.IsNullOrEmpty(newPassword))
                    AddNotice("Password removed from the game.".L10N("Client:Main:PasswordRemoved"));
                else if (!oldIsCustomPassword)
                    AddNotice("Password added to the game.".L10N("Client:Main:PasswordAdded"));
                else
                    AddNotice("Password changed.".L10N("Client:Main:PasswordChanged"));
            }

            BroadcastGame();
        }

        private void BroadcastGameLobbySettings()
        {
            if (!IsHost)
                return;

            StringBuilder sb = new StringBuilder("GSETTINGS ");
            sb.Append(gameRoomName);
            sb.Append(";");
            sb.Append(playerLimit);
            sb.Append(";");
            sb.Append(skillLevel);
            sb.Append(";");
            sb.Append(Convert.ToInt32(isCustomPassword));

            channel.SendCTCPMessage(sb.ToString(), QueuedMessageType.GAME_LOBBY_SETTINGS_MESSAGE, 11);
        }

        private void ApplyGameLobbySettings(string sender, string message)
        {
            if (IsHost || sender != hostName)
                return;

            string[] parts = message.Split(';');

            if (parts.Length < 4)
                return;

            string newGameRoomName = parts[0];
            int newMaxPlayers = Conversions.IntFromString(parts[1], playerLimit);

            if (newMaxPlayers < 1 || newMaxPlayers > MAX_PLAYER_COUNT)
            {
                Logger.Log("Ignored game room settings from the host with an invalid maximum player count: " + parts[1]);
                return;
            }

            int newSkillLevel = ClientConfiguration.Instance.NormalizeSkillLevel(
                Conversions.IntFromString(parts[2], skillLevel));
            bool newIsCustomPassword = Convert.ToBoolean(Conversions.IntFromString(parts[3], 0));

            bool gameNameChanged = gameRoomName != newGameRoomName;
            bool maxPlayersChanged = playerLimit != newMaxPlayers;
            bool skillLevelChanged = skillLevel != newSkillLevel;

            gameRoomName = newGameRoomName;
            channel.UIName = newGameRoomName;
            playerLimit = newMaxPlayers;
            skillLevel = newSkillLevel;
            isCustomPassword = newIsCustomPassword;

            if (gameNameChanged)
            {
                AddNotice(string.Format("{0} changed game room name to \"{1}\"."
                    .L10N("Client:Main:HostChangedGameName"), sender, gameRoomName));
            }

            if (maxPlayersChanged)
            {
                CopyPlayerDataToUI();
                AddNotice(string.Format("{0} changed maximum players to {1}."
                    .L10N("Client:Main:HostChangedMaxPlayers"), sender, newMaxPlayers));
            }

            if (skillLevelChanged)
            {
                string[] skillLevelOptions = ClientConfiguration.Instance.GetSkillLevelOptions();
                string skillLevelName = skillLevelOptions[skillLevel];
                string localizedSkillLevel = skillLevelName.L10N($"INI:ClientDefinitions:SkillLevel:{skillLevel}");
                AddNotice(string.Format("{0} changed skill level to {1}."
                    .L10N("Client:Main:HostChangedSkillLevel"), sender, localizedSkillLevel));
            }
        }

        public void ChangeChatColor(IRCColor chatColor)
        {
            this.chatColor = chatColor;
            tbChatInput.TextColor = chatColor.XnaColor;
        }

        public override void Clear()
        {
            base.Clear();

            // Makes a hash calculation that is still running for this room drop its result
            gameRoomSerial++;
            pendingPlayerFileHashes.Clear();
            v2TunnelPortRequestPending = false;

            _negotiator.ClearAll();
            _allNegotiationsCompleteMessageShown = false;
            tunnelErrorMode = false;

            _negotiationStatusPanel?.Disable();

            if (channel != null)
            {
                channel.MessageAdded -= Channel_MessageAdded;
                channel.CTCPReceived -= Channel_CTCPReceived;
                channel.UserKicked -= Channel_UserKicked;
                channel.UserQuitIRC -= Channel_UserQuitIRC;
                channel.UserLeft -= Channel_UserLeft;
                channel.UserAdded -= Channel_UserAdded;
                channel.UserNameChanged -= Channel_UserNameChanged;
                channel.UserListReceived -= Channel_UserListReceived;

                if (!IsHost)
                {
                    channel.ChannelModesChanged -= Channel_ChannelModesChanged;
                }

                connectionManager.RemoveChannel(channel);
            }

            Disable();
            tunnelSelectionWindow.Disable();
            gameLobbySettingsWindow.Disable();
            PlayerExtraOptionsPanel?.Disable();

            connectionManager.ConnectionLost -= ConnectionManager_ConnectionLost;
            connectionManager.Disconnected -= ConnectionManager_Disconnected;

            gameBroadcastTimer.Enabled = false;
            closed = false;

            tbChatInput.Text = string.Empty;

            tunnelHandler.CurrentTunnel = null;
            tunnelHandler.CurrentTunnelPinged -= TunnelHandler_CurrentTunnelPinged;

            GameLeft?.Invoke(this, EventArgs.Empty);

            TopBar.RemovePrimarySwitchable(this);
            ResetDiscordPresence();
        }

        public void LeaveGameLobby()
        {
            if (IsHost)
            {
                StopInactiveCheck();
                closed = true;
                BroadcastGame();
            }

            Clear();
            channel?.Leave();
        }

        private void ConnectionManager_Disconnected(object sender, EventArgs e) => HandleConnectionLoss();

        private void ConnectionManager_ConnectionLost(object sender, ConnectionLostEventArgs e) => HandleConnectionLoss();

        private void HandleConnectionLoss()
        {
            Clear();
            Disable();
        }

        private void Channel_UserNameChanged(object sender, UserNameChangedEventArgs e)
        {
            Logger.Log("CnCNetGameLobby: Nickname change: " + e.OldUserName + " to " + e.User.Name);
            int index = Players.FindIndex(p => p.Name == e.OldUserName);
            if (index > -1)
            {
                PlayerInfo player = Players[index];
                player.Name = e.User.Name;
                ddPlayerNames[index].Items[0].Text = player.Name;
                AddNotice(string.Format("Player {0} changed their name to {1}".L10N("Client:Main:PlayerRename"), e.OldUserName, e.User.Name));
            }
        }

        protected override void BtnLeaveGame_LeftClick(object sender, EventArgs e) => LeaveGameLobby();

        protected override void UpdateDiscordPresence(bool resetTimer = false)
        {
            if (discordHandler == null)
                return;

            PlayerInfo player = FindLocalPlayer();
            if (player == null || Map == null || GameMode == null)
                return;
            string side = "";
            int playerIndex = Players.IndexOf(player);
            if (playerIndex > -1 && playerIndex < ddPlayerSides.Length &&
                ddPlayerSides[playerIndex].SelectedItem != null)
            {
                side = (string)ddPlayerSides[playerIndex].SelectedItem.Tag;
            }
            string currentState = ProgramConstants.IsInGame ? "In Game" : "In Lobby"; // not UI strings

            discordHandler.UpdatePresence(
                Map.UntranslatedName, GameMode.UntranslatedUIName, "Multiplayer",
                currentState, Players.Count, playerLimit, side,
                channel.UIName, IsHost, isCustomPassword, Locked, resetTimer);
        }

        private void Channel_UserQuitIRC(object sender, UserNameEventArgs e)
        {
            RemovePlayer(e.UserName);

            if (e.UserName == hostName)
            {
                connectionManager.MainChannel.AddMessage(new ChatMessage(
                    ERROR_MESSAGE_COLOR, "The game host abandoned the game.".L10N("Client:Main:HostAbandoned")));
                BtnLeaveGame_LeftClick(this, EventArgs.Empty);
            }
            else
                UpdateDiscordPresence();
        }

        private void Channel_UserLeft(object sender, UserNameEventArgs e)
        {
            RemovePlayer(e.UserName);

            if (e.UserName == hostName)
            {
                connectionManager.MainChannel.AddMessage(new ChatMessage(
                    ERROR_MESSAGE_COLOR, "The game host abandoned the game.".L10N("Client:Main:HostAbandoned")));
                BtnLeaveGame_LeftClick(this, EventArgs.Empty);
            }
            else
                UpdateDiscordPresence();
        }

        private void Channel_UserKicked(object sender, UserNameEventArgs e)
        {
            if (e.UserName == ProgramConstants.PLAYERNAME)
            {
                connectionManager.MainChannel.AddMessage(new ChatMessage(
                    ERROR_MESSAGE_COLOR, "You were kicked from the game!".L10N("Client:Main:YouWereKicked")));
                Clear();
                this.Visible = false;
                this.Enabled = false;
                return;
            }

            int index = Players.FindIndex(p => p.Name == e.UserName);

            if (index > -1)
            {
                _negotiator.RemovePlayer(e.UserName);
                Players.RemoveAt(index);
                CopyPlayerDataToUI();
                UpdateDiscordPresence();
                ClearReadyStatuses();
            }
        }

        private void Channel_UserListReceived(object sender, EventArgs e)
        {
            if (!IsHost)
            {
                if (channel.Users.Find(hostName) == null)
                {
                    connectionManager.MainChannel.AddMessage(new ChatMessage(
                        ERROR_MESSAGE_COLOR, "The game host has abandoned the game.".L10N("Client:Main:HostHasAbandoned")));
                    BtnLeaveGame_LeftClick(this, EventArgs.Empty);
                }
            }

            _negotiator.RegenerateV3PlayerInfos();

            UpdateDiscordPresence();
        }

        private void Channel_UserAdded(object sender, ChannelUserEventArgs e)
        {
            // Keep excess users out of the game lobby
            if (Players.Count >= MAX_PLAYER_COUNT || (IsHost && Players.Count >= playerLimit))
            {
                if (IsHost)
                    channel.SendKickMessage(e.User.IRCUser.Name, 8);

                return;
            }

            PlayerInfo pInfo = new PlayerInfo(e.User.IRCUser.Name);
            Players.Add(pInfo);

            // The new player has not seen our tunnel ping yet. Report it with the next two
            // tunnel ping results (every 20 seconds) rather than right away. A report that
            // reaches the new player before the host's player list is ignored, and sending
            // it twice makes sure one arrives after the list in practice.
            tunnelPingResendCount = 2;

            while (Players.Count + AIPlayers.Count > MAX_PLAYER_COUNT && AIPlayers.Count > 0)
                AIPlayers.RemoveAt(AIPlayers.Count - 1);

            sndJoinSound.Play();
#if WINFORMS
            WindowManager.FlashWindow();
#endif

            _negotiator.RegenerateV3PlayerInfos();
            CopyPlayerDataToUI();

            if (IsHost)
            {
                if (e.User.IRCUser.Name != ProgramConstants.PLAYERNAME)
                {
                    // If everyone else in the room understands the compact room state message,
                    // it is worth a short wait to learn whether the new player does too.
                    // Other new players who are still being waited for do not rule that out.
                    // Otherwise the room state goes out the old way at once.
                    if (CanRoomUseCompactState(pInfo.Name, true))
                    {
                        WaitForCompactStateCapability(pInfo.Name);
                    }
                    else
                    {
                        playersAwaitingRoomState.Clear();
                        SendRoomStateToNewPlayers();
                    }

                    UpdateDiscordPresence();
                }
                else
                {
                    Players[0].Ready = true;
                    CopyPlayerDataToUI();
                }
            }

            _negotiator.StartNegotiationForPlayerName(pInfo.Name);
        }

        /// <summary>
        /// Sends the room state to players who have just joined, and locks the room if it is full.
        /// </summary>
        private void SendRoomStateToNewPlayers()
        {
            // Changing the map applies forced settings (co-op sides etc.) to the
            // new player, and it also sends an options broadcast message
            ChangeMap(GameModeMap);
            BroadcastPlayerOptions();
            BroadcastPlayerExtraOptions();

            // The new players are waiting, so the compact message does not wait for the next frame
            if (roomStateFlushScheduled)
                FlushRoomState();

            if (Players.Count >= playerLimit && !Locked)
            {
                AddNotice("Player limit reached. The game room has been locked.".L10N("Client:Main:GameRoomNumberLimitReached"));

                // The server already keeps further players out through the room's player
                // limit, so this lock can wait until the new player has the room state.
                LockGame(true);
            }
        }

        /// <summary>
        /// Starts or extends the wait for the support notice of a player who has just joined.
        /// </summary>
        private void WaitForCompactStateCapability(string playerName)
        {
            DateTime now = DateTime.UtcNow;
            TimeSpan wait = TimeSpan.FromSeconds(COMPACT_STATE_CAPABILITY_WAIT);

            // A player who joins during the wait for another makes that one wait longer,
            // but nobody waits more than twice the normal time because of later joins.
            if (playersAwaitingRoomState.Count > 0)
            {
                TimeSpan untilLimit = playersAwaitingRoomState.Values.Min().AddSeconds(COMPACT_STATE_CAPABILITY_WAIT) - now;

                if (untilLimit < wait)
                    wait = untilLimit > TimeSpan.Zero ? untilLimit : TimeSpan.Zero;
            }

            playersAwaitingRoomState[playerName] = now.AddSeconds(COMPACT_STATE_CAPABILITY_WAIT);
            roomStateWaitTimer.Start();
            roomStateWaitTimer.SetTime(wait);
        }

        /// <summary>
        /// Sends the room state to the new players if all of them have announced support
        /// for the compact message.
        /// </summary>
        /// <returns>True if the room state was sent.</returns>
        private bool SendRoomStateIfNewPlayersAnnounced()
        {
            if (playersAwaitingRoomState.Count == 0)
                return false;

            foreach (string playerName in playersAwaitingRoomState.Keys)
            {
                if (!compactStateCapablePlayers.Contains(playerName))
                    return false;
            }

            playersAwaitingRoomState.Clear();
            SendRoomStateToNewPlayers();

            return true;
        }

        /// <summary>
        /// Whether every player in the room except the host, and except the given player,
        /// has announced support for the compact room state message.
        /// </summary>
        /// <param name="exceptPlayerName">A player to leave out.</param>
        /// <param name="exceptAwaitedPlayers">Whether to also leave out the new players
        /// whose support notice the host is still waiting for.</param>
        private bool CanRoomUseCompactState(string exceptPlayerName = null, bool exceptAwaitedPlayers = false)
        {
            foreach (PlayerInfo pInfo in Players)
            {
                if (pInfo.Name == ProgramConstants.PLAYERNAME || pInfo.Name == exceptPlayerName)
                    continue;

                if (exceptAwaitedPlayers && playersAwaitingRoomState.ContainsKey(pInfo.Name))
                    continue;

                if (!compactStateCapablePlayers.Contains(pInfo.Name))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Handles a player's notice that its client understands the compact room state message.
        /// </summary>
        private void HandleCompactStateCapability(string sender, string message)
        {
            if (!IsHost || sender == ProgramConstants.PLAYERNAME || Players.Find(p => p.Name == sender) == null)
                return;

            if (Conversions.IntFromString(message, 0) < COMPACT_STATE_VERSION)
                return;

            compactStateCapablePlayers.Add(sender);
            SendRoomStateIfNewPlayersAnnounced();
        }

        /// <summary>
        /// Sends the room state the old way once the wait for the new players' support
        /// notices is over. The timer is set again on every join that has to wait, so
        /// when it runs out the wait is over for everyone.
        /// </summary>
        private void RoomStateWaitTimer_TimeElapsed(object sender, EventArgs e)
        {
            if (playersAwaitingRoomState.Count == 0)
                return;

            // Nobody is left to wait for: the new players' clients have not announced support
            playersAwaitingRoomState.Clear();

            if (IsHost && channel != null)
                SendRoomStateToNewPlayers();
        }

        /// <summary>
        /// Sends one part of the room state to the room: as its own message the way older
        /// clients expect it, or, if every player supports it, as part of a compact room
        /// state message that goes out at the start of the next frame.
        /// </summary>
        /// <param name="part">Which part of the room state this is.</param>
        /// <param name="command">The name of the part's own message (GO, PO or PEO).</param>
        /// <param name="parameters">The part's content in the form of its own message.</param>
        /// <param name="compactParameters">The content as it goes into the compact message.</param>
        private void SendRoomStatePart(int part, string command, string parameters, string compactParameters)
        {
            if (!CanRoomUseCompactState())
            {
                // An earlier change of this part may still wait for the next frame. It is out of date now.
                pendingRoomStateParts[part] = null;
                SendRoomStatePartAsOwnMessage(part, command + " " + parameters);

                return;
            }

            pendingRoomStateParts[part] = compactParameters;

            if (!roomStateFlushScheduled)
            {
                roomStateFlushScheduled = true;
                WindowManager.AddCallback(new Action(FlushRoomState), null);
            }
        }

        private void SendRoomStatePartAsOwnMessage(int part, string message)
        {
            // The two forms do not replace each other in the send queue. A compact message
            // that is still waiting there with an older copy of this part could be sent
            // after this message, so the part is taken out of it first.
            RemovePartFromQueuedCompactMessage(part);

            lastOwnRoomStateCommands[part] = channel.GetCTCPMessageCommand(message);

            switch (part)
            {
                case ROOM_STATE_GAME_OPTIONS:
                    channel.SendCTCPMessage(message, QueuedMessageType.GAME_SETTINGS_MESSAGE, 11);
                    break;
                case ROOM_STATE_PLAYER_OPTIONS:
                    channel.SendCTCPMessage(message, QueuedMessageType.GAME_PLAYERS_MESSAGE, 11);
                    break;
                case ROOM_STATE_PLAYER_EXTRA_OPTIONS:
                    channel.SendCTCPMessage(message, QueuedMessageType.GAME_PLAYERS_EXTRA_MESSAGE, 11, true);
                    break;
            }
        }

        /// <summary>
        /// Takes one part out of the compact message that waits in the send queue, if there
        /// is one, and removes that message if no other part is left in it.
        /// </summary>
        private void RemovePartFromQueuedCompactMessage(int part)
        {
            if (queuedRoomStateParts[part] == null)
                return;

            queuedRoomStateParts[part] = null;

            // The compact message has left the queue already, so it goes out first
            if (!connectionManager.IsAnyMessageQueued(QueuedMessageType.GAME_ROOM_STATE_MESSAGE))
                return;

            if (Array.TrueForAll(queuedRoomStateParts, queuedPart => queuedPart == null))
            {
                connectionManager.RemoveQueuedMessagesOfType(QueuedMessageType.GAME_ROOM_STATE_MESSAGE);
            }
            else
            {
                channel.SendCTCPMessage(GetCompactRoomStateMessage(queuedRoomStateParts),
                    QueuedMessageType.GAME_ROOM_STATE_MESSAGE, 11);
            }
        }

        private static string GetCompactRoomStateMessage(string[] parts)
        {
            return COMPACT_STATE_MESSAGE + " " + string.Join(RoomStateCodec.PART_SEPARATOR.ToString(),
                parts.Select(part => part ?? string.Empty));
        }

        /// <summary>
        /// Sends the parts of the room state that changed during the last frame as one compact message.
        /// </summary>
        private void FlushRoomState()
        {
            roomStateFlushScheduled = false;

            if (!IsHost || channel == null)
            {
                Array.Clear(pendingRoomStateParts, 0, ROOM_STATE_PART_COUNT);
                return;
            }

            // A compact message that is still waiting in the send queue is replaced by this
            // one, so this one has to carry the parts of that message as well.
            bool previousIsQueued = connectionManager.IsAnyMessageQueued(QueuedMessageType.GAME_ROOM_STATE_MESSAGE);
            bool anyPart = false;

            for (int i = 0; i < ROOM_STATE_PART_COUNT; i++)
            {
                if (pendingRoomStateParts[i] != null)
                    queuedRoomStateParts[i] = pendingRoomStateParts[i];
                else if (!previousIsQueued)
                    queuedRoomStateParts[i] = null;

                anyPart |= pendingRoomStateParts[i] != null;
                pendingRoomStateParts[i] = null;
            }

            if (!anyPart)
                return;

            // A message of its own for a part that this compact message carries may still wait
            // in the send queue. It is older, and it could be sent after this message.
            for (int i = 0; i < ROOM_STATE_PART_COUNT; i++)
            {
                if (queuedRoomStateParts[i] == null || lastOwnRoomStateCommands[i] == null)
                    continue;

                connectionManager.RemoveQueuedMessages(lastOwnRoomStateCommands[i]);
                lastOwnRoomStateCommands[i] = null;
            }

            string message = GetCompactRoomStateMessage(queuedRoomStateParts);

            if (Encoding.UTF8.GetByteCount(message) <= COMPACT_STATE_MAX_BYTES)
            {
                channel.SendCTCPMessage(message, QueuedMessageType.GAME_ROOM_STATE_MESSAGE, 11);
                return;
            }

            // Too long for one line: send the parts as their own compact messages
            for (int i = 0; i < ROOM_STATE_PART_COUNT; i++)
            {
                if (queuedRoomStateParts[i] == null)
                    continue;

                string[] parts = new string[ROOM_STATE_PART_COUNT];
                parts[i] = queuedRoomStateParts[i];

                channel.SendCTCPMessage(GetCompactRoomStateMessage(parts), QueuedMessageType.SYSTEM_MESSAGE, 11);
            }

            connectionManager.RemoveQueuedMessagesOfType(QueuedMessageType.GAME_ROOM_STATE_MESSAGE);
            Array.Clear(queuedRoomStateParts, 0, ROOM_STATE_PART_COUNT);
        }

        /// <summary>
        /// Handles the compact room state message sent by the game host.
        /// </summary>
        private void ApplyCompactRoomState(string sender, string message)
        {
            if (sender != hostName || IsHost)
                return;

            string[] parts = message.Split(RoomStateCodec.PART_SEPARATOR);

            if (parts.Length != ROOM_STATE_PART_COUNT)
            {
                Logger.Log("Ignored a compact room state message with a wrong number of parts.");
                return;
            }

            string gameOptions = null;
            string playerOptions = null;

            try
            {
                if (parts[ROOM_STATE_GAME_OPTIONS].Length > 0)
                    gameOptions = RoomStateCodec.DecodeFields(parts[ROOM_STATE_GAME_OPTIONS]);

                if (parts[ROOM_STATE_PLAYER_OPTIONS].Length > 0)
                    playerOptions = DecodeCompactPlayerOptions(parts[ROOM_STATE_PLAYER_OPTIONS]);
            }
            catch (FormatException ex)
            {
                Logger.Log("Ignored a compact room state message that could not be read: " + ex.Message);
                return;
            }

            // The same order in which the host sends the separate messages
            if (gameOptions != null)
                ApplyGameOptions(sender, gameOptions);

            if (playerOptions != null)
                ApplyPlayerOptions(sender, playerOptions);

            if (parts[ROOM_STATE_PLAYER_EXTRA_OPTIONS].Length > 0)
                ApplyPlayerExtraOptions(sender, parts[ROOM_STATE_PLAYER_EXTRA_OPTIONS]);
        }

        /// <summary>
        /// Turns the player options part of a compact room state message back into the
        /// content of a PO message. Hosts send names in full. Name tags, which hosts on an
        /// earlier form of the message sent, are looked up among the users in the room.
        /// </summary>
        private string DecodeCompactPlayerOptions(string compactPlayerOptions)
        {
            var roomUserNames = new List<string>();
            channel.Users.DoForAllUsers(user => roomUserNames.Add(user.IRCUser.Name));

            string[] fields = compactPlayerOptions.Split(RoomStateCodec.FIELD_SEPARATOR);
            var sb = new StringBuilder();

            for (int i = 0; i < fields.Length; i++)
            {
                string field = fields[i];

                if (field.Length > 0 && field[0] == RoomStateCodec.NAME_TAG_MARKER)
                {
                    field = RoomStateCodec.ResolveNameTag(field, roomUserNames);

                    if (field == null)
                    {
                        // The player has left the room in the meantime, or two users in the
                        // room share the tag. With a PO message a player who left would be
                        // listed and then removed; here the player is left out.
                        Logger.Log("Compact room state: no single user in the room for name tag " + fields[i]);
                        i += HUMAN_PLAYER_OPTIONS_LENGTH - 1;

                        continue;
                    }
                }
                else
                {
                    field = RoomStateCodec.DecodeField(field);
                }

                sb.Append(field);

                if (i < fields.Length - 1)
                    sb.Append(RoomStateCodec.FIELD_SEPARATOR);
            }

            return sb.ToString();
        }

        private void RemovePlayer(string playerName)
        {
            PlayerInfo pInfo = Players.Find(p => p.Name == playerName);

            if (pInfo == null)
                return;

            compactStateCapablePlayers.Remove(playerName);
            playersAwaitingRoomState.Remove(playerName);

            _negotiator.RemovePlayer(playerName);

            Players.Remove(pInfo);
            CopyPlayerDataToUI();

            // New players who waited together with the one who left may be all that the host
            // was waiting for. They get the whole room state, the player list included.
            if (IsHost && !SendRoomStateIfNewPlayersAnnounced())
                BroadcastPlayerOptions();

            sndLeaveSound.Play();

            if (IsHost && Locked && !ProgramConstants.IsInGame)
            {
                UnlockGame(true);
            }

            _allNegotiationsCompleteMessageShown = false;

            UpdateNegotiationUI();

            if (Players.Count > 1 && _tunnelMode == TunnelMode.V3Dynamic)
                CheckAllNegotiationsComplete();
        }

        private void Channel_ChannelModesChanged(object sender, ChannelModeEventArgs e)
        {
            // The host has applied its own lock or unlock already. The server's echo of it can
            // arrive after the host has changed the lock again, and must not undo that.
            if (IsHost && e.UserName == ProgramConstants.PLAYERNAME)
                return;

            if (e.ModeString == "+i")
            {
                if (Players.Count >= playerLimit)
                    AddNotice("Player limit reached. The game room has been locked.".L10N("Client:Main:GameRoomNumberLimitReached"));
                else
                    AddNotice("The game host has locked the game room.".L10N("Client:Main:RoomLockedByHost"));
                Locked = true;
            }
            else if (e.ModeString == "-i")
            {
                AddNotice("The game room has been unlocked.".L10N("Client:Main:GameRoomUnlocked"));
                Locked = false;
            }
        }

        private void Channel_CTCPReceived(object sender, ChannelCTCPEventArgs e)
        {
            Logger.Log("CnCNetGameLobby_CTCPReceived");

            foreach (CommandHandlerBase cmdHandler in ctcpCommandHandlers)
            {
                if (cmdHandler.Handle(e.UserName, e.Message))
                {
                    UpdateDiscordPresence();
                    return;
                }
            }

            Logger.Log("Unhandled CTCP command: " + e.Message + " from " + e.UserName);
        }

        private void Channel_MessageAdded(object sender, IRCMessageEventArgs e)
        {
            if (cncnetUserData.IsIgnored(e.Message.SenderIdent))
            {
                lbChatMessages.AddMessage(new ChatMessage(Color.Silver,
                    string.Format("Message blocked from {0}".L10N("Client:Main:MessageBlockedFromPlayer"), e.Message.SenderName)));
            }
            else
            {
                lbChatMessages.AddMessage(e.Message);

                if (e.Message.SenderName != null)
                    sndMessageSound.Play();
            }
        }

        /// <summary>
        /// Starts the game for the game host.
        /// </summary>
        protected override void HostLaunchGame()
        {
            if (_negotiator.LaunchConnectivityCheckInProgress)
            {
                AddNotice("Still verifying player connections...".L10N("Client:Main:VerifyingConnectionsWait"), Color.Yellow);
                return;
            }

            if (_tunnelMode == TunnelMode.V3Dynamic && !_negotiator.AreAllNegotiationsSuccessful())
            {
                var (incomplete, failed) = _negotiator.NegotiationData.GetNegotiationStatusCounts(Players.Select(p => p.Name).ToList());

                if (failed > 0)
                {
                    AddNotice("Cannot start game: Some tunnel negotiations have failed.".L10N("Client:Main:CannotStartNegotiationsFailed"), Color.Red);
                    ShowFailedNegotiations();

                    // Put the recovery tool in front of the host: the negotiation status panel
                    // lists the failed pairs and carries the Renegotiate All button.
                    if (!_negotiationStatusPanel.Enabled)
                    {
                        _negotiationStatusPanel.Enable();
                        UpdateNegotiationUI();
                    }

                    return;
                }

                if (incomplete > 0)
                {
                    var incompleteNegotiations = _negotiator.NegotiationData.GetIncompleteNegotiations(Players.Select(p => p.Name).ToList());
                    AddNotice("Waiting for negotiations between:".L10N("Client:Main:WaitingForNegotiations"), Color.Yellow);
                    foreach (var (p1, p2, status) in incompleteNegotiations)
                        AddNotice($"  {p1} <-> {p2} ({status.GetDescription()})", Color.Yellow);
                    return;
                }
            }

            if (Players.Count > 1)
            {
                // with V2 tunnels we get our ids from the tunnel server
                // V3 tunnels register on the fly
                if (tunnelHandler.CurrentTunnel?.Version == 2)
                {
                    // The answer of an earlier click on Launch Game is still on its way
                    if (v2TunnelPortRequestPending)
                        return;

                    AddNotice("Contacting V2 tunnel server...".L10N("Client:Main:ConnectingTunnelV2"));

                    // The request is a web request with a timeout of 10 seconds. It used to run
                    // here on the UI thread and froze the client until the tunnel server answered.
                    // The launch continues from FinishV2TunnelLaunch.
                    v2TunnelPortRequestPending = true;

                    int serial = gameRoomSerial;
                    CnCNetTunnel tunnel = tunnelHandler.CurrentTunnel;
                    int playerCount = Players.Count;
                    string playerNames = GetPlayerNamesString();

                    RunOnBackgroundThread(() =>
                    {
                        List<int> playerPorts = tunnel.GetPlayerPortInfo(playerCount);
                        WindowManager.AddCallback(new Action<int, CnCNetTunnel, string, List<int>>(FinishV2TunnelLaunch),
                            serial, tunnel, playerNames, playerPorts);
                    });

                    return;
                }
                else if (!_negotiator.TryReserveGamePort())
                {
                    AddNotice("Could not reserve a local port for the game tunnel bridge. Try again or restart the client.".L10N("Client:Main:GamePortReserveFailed"), ERROR_MESSAGE_COLOR);
                    return;
                }
                else if (_tunnelMode == TunnelMode.V3Dynamic)
                {
                    // Double-check everyone is still reachable before STARTV3 goes out over
                    // IRC — IRC can take minutes to notice a dead connection, and a start
                    // command sent to a player who never receives it strands the rest at the
                    // loading screen. Launch continues from FinishV3DynamicLaunch.
                    _negotiator.BeginLaunchConnectivityCheck(FinishV3DynamicLaunch);
                    return;
                }
                else if (tunnelHandler.CurrentTunnel?.Version == 3)
                {
                    SendStartV3ToPlayers();
                }
            }

            cncnetUserData.AddRecentPlayers(Players.Select(p => p.Name), channel.UIName);

            StartGameOrShowError();
        }

        private string GetPlayerNamesString() => string.Join(",", Players.Select(p => p.Name));

        /// <summary>
        /// Launch tail for V2 tunnels, run once the tunnel server has answered the request for player ports.
        /// </summary>
        private void FinishV2TunnelLaunch(int serial, CnCNetTunnel tunnel, string playerNames, List<int> playerPorts)
        {
            // The room was left while the tunnel server was being contacted
            if (serial != gameRoomSerial)
                return;

            v2TunnelPortRequestPending = false;

            if (!IsHost)
                return;

            // The ports were requested for the players and the tunnel as they were at the click
            if (!tunnel.Equals(tunnelHandler.CurrentTunnel) || GetPlayerNamesString() != playerNames)
            {
                AddNotice(("The players or the tunnel server changed while contacting the tunnel server. " +
                    "Press Launch Game again.").L10N("Client:Main:LaunchInterruptedByChange"), ERROR_MESSAGE_COLOR);
                return;
            }

            if (playerPorts.Count < Players.Count)
            {
                ShowTunnelSelectionWindow(("An error occured while contacting " +
                    "the CnCNet tunnel server.\nTry picking a different tunnel server:").L10N("Client:Main:ConnectTunnelError1"));
                AddNotice(("An error occured while contacting the specified CnCNet " +
                    "tunnel server. Please try using a different tunnel server").L10N("Client:Main:ConnectTunnelError2") + " ", ERROR_MESSAGE_COLOR);
                return;
            }

            // The room stayed in use while the tunnel server was being contacted. A player
            // may have cancelled ready or changed an option since the click, so the checks
            // of the launch button are made again. They tell the players what is missing.
            if (!CheckHostLaunchRequirements())
                return;

            SendStartV2ToPlayers(playerPorts);
            cncnetUserData.AddRecentPlayers(Players.Select(p => p.Name), channel.UIName);
            StartGameOrShowError();
        }

        /// <summary>
        /// Launch tail for V3 dynamic mode, run once the pre-launch connectivity check verifies
        /// that every player is still reachable.
        /// </summary>
        private void FinishV3DynamicLaunch()
        {
            SendStartV3ToPlayers();
            cncnetUserData.AddRecentPlayers(Players.Select(p => p.Name), channel.UIName);
            StartGameOrShowError();
        }

        private void SendStartV2ToPlayers(List<int> playerPorts)
        {
            StringBuilder sb = new("STARTV2 ");
            sb.Append(UniqueGameID);
            for (int pId = 0; pId < Players.Count; pId++)
            {
                Players[pId].Port = playerPorts[pId];
                sb.Append(";");
                sb.Append(Players[pId].Name);
                sb.Append(";");
                // Carry the tunnel address so clients can verify/correct their tunnel at start —
                // a client that joined around a tunnel change may still have the old one selected.
                sb.Append(tunnelHandler.CurrentTunnel.Address + ":");
                sb.Append(playerPorts[pId]);
            }
            channel.SendCTCPMessage(sb.ToString(), QueuedMessageType.SYSTEM_MESSAGE, QueuedMessagePriority.GAME_START);
        }

        private void SendStartV3ToPlayers()
        {
            //STARTV3 345353;1234567891;Player1;[tunnelIP]:[tunnelPort];9876543210;Player2;[tunnelIP]:[tunnelPort]
            channel.SendCTCPMessage($"STARTV3 {UniqueGameID};{_negotiator.GenerateV3StartPayload()}", QueuedMessageType.SYSTEM_MESSAGE, QueuedMessagePriority.GAME_START);
        }

        private void ShowFailedNegotiations()
        {
            var failedPairs = _negotiator.NegotiationData.GetFailedPairs(Players.Select(p => p.Name).ToList());

            if (failedPairs.Count > 0)
            {
                AddNotice("Failed negotiations between:".L10N("Client:Main:FailedNegotiationsBetween"), Color.Red);
                foreach (var (p1, p2) in failedPairs)
                    AddNotice($" {p1} <-> {p2}", Color.Red);
                AddNotice("Use the Renegotiate All button (or type /renegotiate) to retry. If failures persist, consider changing tunnel mode or having the affected players rejoin.".L10N("Client:Main:RenegotiateHint"), Color.Yellow);
            }
        }

        // IV3NegotiationHost implementation — the shared negotiation orchestration lives in
        // V3TunnelNegotiationManager; these members supply lobby-specific transport and UI.
        List<PlayerInfo> IV3NegotiationHost.Players => Players;

        string IV3NegotiationHost.ChannelName => channel.ChannelName;

        TunnelMode IV3NegotiationHost.TunnelMode => _tunnelMode;

        bool IV3NegotiationHost.IsHost => IsHost;

        void IV3NegotiationHost.SendNegotiationReport(string message)
            => channel.SendCTCPMessage(message, QueuedMessageType.GAME_NEGOTIATION_MESSAGE, 10);

        void IV3NegotiationHost.AddNotice(string message, Color color) => AddNotice(message, color);

        void IV3NegotiationHost.OnNegotiationStateChanged()
        {
            UpdateNegotiationUI();
            UpdateLaunchGameButtonStatus();
        }

        void IV3NegotiationHost.OnLocalNegotiationStatus(PlayerInfo player, NegotiationStatus status, int ping)
        {
            if (status == NegotiationStatus.Succeeded)
                RefreshV3PlayerPing(player, ping);

            UpdatePlayerPingIndicator(player, status);

            if (status == NegotiationStatus.Succeeded)
                CopyPlayerDataToUI();
        }

        void IV3NegotiationHost.OnRemoteNegotiationStatus(PlayerInfo player, NegotiationStatus status, int ping)
        {
            if (ping >= 0)
            {
                RefreshV3PlayerPing(player, ping);
                UpdatePlayerPingIndicator(player, status);
                CopyPlayerDataToUI();
            }
            else
            {
                UpdatePlayerPingIndicator(player, status);
            }
        }

        void IV3NegotiationHost.OnNegotiationsRestarted() => _allNegotiationsCompleteMessageShown = false;

        void IV3NegotiationHost.OnPairPingUpdated(PlayerInfo player, int ping)
        {
            RefreshV3PlayerPing(player, ping);
            UpdatePlayerPingIndicator(player);
        }

        /// <summary>
        /// Sets the roster ping from the merged pair ping — the same value the negotiation
        /// status panel displays — instead of the raw ping of whichever event fired last.
        /// The two directions of a pair can carry different measurements (local keepalive
        /// vs. the peer's report).
        /// </summary>
        private void RefreshV3PlayerPing(PlayerInfo player, int eventPing)
        {
            var pairPing = _negotiator.NegotiationData.GetPing(ProgramConstants.PLAYERNAME, player.Name);
            player.Ping = pairPing ?? (eventPing >= 0 ? PingValue.FromMs(eventPing) : PingValue.Unknown);
        }

        protected override void RequestPlayerOptions(int side, int color, int start, int team)
        {
            byte[] value = new byte[]
            {
                (byte)side,
                (byte)color,
                (byte)start,
                (byte)team
            };

            int intValue = BinaryPrimitives.ReadInt32LittleEndian(value);

            channel.SendCTCPMessage(
                string.Format("OR {0}", intValue),
                QueuedMessageType.GAME_SETTINGS_MESSAGE, QueuedMessagePriority.PLAYER_REQUEST);
        }

        protected override void RequestReadyStatus()
        {
            if (Map == null || GameMode == null)
            {
                AddNotice(("The game host needs to select a different map or " +
                    "you will be unable to participate in the match.").L10N("Client:Main:HostMustReplaceMap"));

                if (chkAutoReady.Checked)
                    channel.SendCTCPMessage("R 0", QueuedMessageType.GAME_PLAYERS_READY_STATUS_MESSAGE, QueuedMessagePriority.PLAYER_REQUEST);

                return;
            }

            PlayerInfo pInfo = Players.Find(p => p.Name == ProgramConstants.PLAYERNAME);
            if (pInfo == null)
                return;

            int readyState = 0;

            if (chkAutoReady.Checked)
                readyState = 2;
            else if (!pInfo.Ready)
                readyState = 1;

            channel.SendCTCPMessage($"R {readyState}", QueuedMessageType.GAME_PLAYERS_READY_STATUS_MESSAGE, QueuedMessagePriority.PLAYER_REQUEST);
        }

        protected override void AddNotice(string message, Color color) => channel.AddMessage(new ChatMessage(color, message));

        /// <summary>
        /// Handles player option requests received from non-host players.
        /// </summary>
        private void HandleOptionsRequest(string playerName, int options)
        {
            if (!IsHost)
                return;

            if (ProgramConstants.IsInGame)
                return;

            PlayerInfo pInfo = Players.Find(p => p.Name == playerName);

            if (pInfo == null)
                return;

            byte[] bytes = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, options);

            int side = bytes[0];
            int color = bytes[1];
            int start = bytes[2];
            int team = bytes[3];

            if (side < 0 || side > SideCount + RandomSelectorCount)
                return;

            if (color < 0 || color > MPColors.Count)
                return;

            // Disallowed sides from client, maps, or game modes do not take random selectors into account
            // So, we need to insert "false" for each random at the beginning of this list AFTER getting them
            // from client, maps, or game modes.
            var randomDisallowedSides = new List<bool>(RandomSelectorCount);
            for (int i = 0; i < RandomSelectorCount; i++)
                randomDisallowedSides.Add(false);

            var disallowedSides = randomDisallowedSides.Concat(GetDisallowedSides()).ToArray();

            if (0 < side && side < SideCount && disallowedSides[side])
                return;

            if (GameModeMap?.CoopInfo != null)
            {
                if (GameModeMap.CoopInfo.DisallowedPlayerSides.Contains(side - 1) || side == SideCount + RandomSelectorCount)
                    return;

                if (GameModeMap.CoopInfo.DisallowedPlayerColors.Contains(color - 1))
                    return;
            }

            if (start != 0 && GameModeMap?.AllowedStartingLocations.Contains(start) != true)
                return;

            if (team < 0 || team > 4)
                return;

            if (side != pInfo.SideId
                || start != pInfo.StartingLocation
                || team != pInfo.TeamId)
            {
                ClearReadyStatuses();
            }

            pInfo.SideId = side;
            pInfo.ColorId = color;
            pInfo.StartingLocation = start;
            pInfo.TeamId = team;

            CopyPlayerDataToUI();
            BroadcastPlayerOptions();
        }

        /// <summary>
        /// Handles "I'm ready" messages received from non-host players.
        /// </summary>
        private void HandleReadyRequest(string playerName, int readyStatus)
        {
            if (!IsHost)
                return;

            PlayerInfo pInfo = Players.Find(p => p.Name == playerName);

            if (pInfo == null)
                return;

            pInfo.Ready = readyStatus > 0;
            pInfo.AutoReady = readyStatus > 1;

            CopyPlayerDataToUI();
            BroadcastPlayerOptions();
        }

        /// <summary>
        /// Broadcasts player options to non-host players.
        /// </summary>
        protected override void BroadcastPlayerOptions()
        {
            // Broadcast player options
            StringBuilder sb = new StringBuilder();
            StringBuilder compact = new StringBuilder();

            foreach (PlayerInfo pInfo in Players.Concat(AIPlayers))
            {
                if (pInfo.IsAI)
                {
                    sb.Append(pInfo.AILevel);
                    compact.Append(pInfo.AILevel);
                }
                else
                {
                    sb.Append(pInfo.Name);

                    // The name goes out in full. A name tag would be shorter, but a receiver
                    // whose user list differs from ours for a moment could not resolve it.
                    compact.Append(RoomStateCodec.EncodeField(pInfo.Name));
                }

                sb.Append(";");
                compact.Append(RoomStateCodec.FIELD_SEPARATOR);

                // Combine the options into one integer to save bandwidth in
                // cases where the player uses default options (this is common for AI players)
                // Will hopefully make GameSurge kicking people a bit less common
                byte[] byteArray = new byte[]
                {
                    (byte)pInfo.TeamId,
                    (byte)pInfo.StartingLocation,
                    (byte)pInfo.ColorId,
                    (byte)pInfo.SideId,
                };

                int value = BinaryPrimitives.ReadInt32LittleEndian(byteArray);
                sb.Append(value);
                sb.Append(";");
                compact.Append(RoomStateCodec.EncodeField(value.ToString(CultureInfo.InvariantCulture)));
                compact.Append(RoomStateCodec.FIELD_SEPARATOR);

                if (!pInfo.IsAI)
                {
                    int ready = pInfo.AutoReady && !pInfo.IsInGame && !LastMapChangeWasInvalid ? 2 : Convert.ToInt32(pInfo.Ready);

                    sb.Append(ready);
                    sb.Append(';');
                    compact.Append(ready);
                    compact.Append(RoomStateCodec.FIELD_SEPARATOR);
                }
            }

            SendRoomStatePart(ROOM_STATE_PLAYER_OPTIONS, "PO", sb.ToString(), compact.ToString());

            // Players joining or leaving always end up here.
            ScheduleGameBroadcastIfChanged();
        }

        protected override void PlayerExtraOptions_OptionsChanged(object sender, EventArgs e)
        {
            base.PlayerExtraOptions_OptionsChanged(sender, e);
            BroadcastPlayerExtraOptions();
        }

        protected override void BroadcastPlayerExtraOptions()
        {
            if (!IsHost)
                return;

            var playerExtraOptions = GetPlayerExtraOptions();

            SendRoomStatePart(ROOM_STATE_PLAYER_EXTRA_OPTIONS, PlayerExtraOptions.CNCNET_MESSAGE_KEY,
                playerExtraOptions.ToString(), playerExtraOptions.ToString());
        }

        /// <summary>
        /// Handles player extra option messages received from the game host.
        /// </summary>
        protected override void ApplyPlayerExtraOptions(string sender, string message)
        {
            if (sender != hostName || IsHost)
                return;

            base.ApplyPlayerExtraOptions(sender, message);
        }

        /// <summary>
        /// Handles player option messages received from the game host.
        /// </summary>
        private void ApplyPlayerOptions(string sender, string message)
        {
            if (sender != hostName)
                return;

            var savedPings = Players.ToDictionary(p => p.Name, p => p.Ping);

            // "PO" rebuilds the player list from scratch, so carry over locally tracked
            // state the host's message doesn't include — without this, every options
            // broadcast forgets who is still in a running game.
            var savedInGameStatuses = Players.ToDictionary(p => p.Name, p => p.IsInGame);

            Players.Clear();
            AIPlayers.Clear();

            string[] parts = message.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length;)
            {
                if (Players.Count + AIPlayers.Count >= MAX_PLAYER_COUNT)
                    break;

                PlayerInfo pInfo = new PlayerInfo();

                string pName = parts[i];
                int converted = Conversions.IntFromString(pName, -1);

                if (converted > -1)
                {
                    if (converted >= ProgramConstants.AI_PLAYER_NAMES.Count)
                    {
                        Logger.Log("Ignored an AI player with an unknown AI level in the host's player options.");
                        i += AI_PLAYER_OPTIONS_LENGTH;
                        continue;
                    }

                    pInfo.IsAI = true;
                    pInfo.AILevel = converted;
                    pInfo.Name = AILevelToName(converted);
                }
                else
                {
                    pInfo.Name = pName;

                    // If we can't find the player from the channel user list,
                    // ignore the player
                    // They've either left the channel or got kicked before the
                    // player options message reached us
                    // Also ignore a repeated name, since duplicate names make Players.ToDictionary throw
                    if (channel.Users.Find(pName) == null || Players.Exists(p => p.Name == pName))
                    {
                        i += HUMAN_PLAYER_OPTIONS_LENGTH;
                        continue;
                    }
                }

                if (parts.Length <= i + 1)
                    return;

                int playerOptions = Conversions.IntFromString(parts[i + 1], -1);
                if (playerOptions == -1)
                    return;

                byte[] byteArray = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(byteArray, playerOptions);

                int team = byteArray[0];
                int start = byteArray[1];
                int color = byteArray[2];
                int side = byteArray[3];

                if (side < 0 || side > SideCount + RandomSelectorCount)
                    return;

                if (color < 0 || color > MPColors.Count)
                    return;

                if (start < 0 || start > MAX_PLAYER_COUNT)
                    return;

                if (team < 0 || team > 4)
                    return;

                pInfo.TeamId = byteArray[0];
                pInfo.StartingLocation = byteArray[1];
                pInfo.ColorId = byteArray[2];
                pInfo.SideId = byteArray[3];

                if (pInfo.IsAI)
                {
                    pInfo.Ready = true;
                    AIPlayers.Add(pInfo);
                    i += AI_PLAYER_OPTIONS_LENGTH;
                }
                else
                {
                    if (parts.Length <= i + 2)
                        return;

                    int readyStatus = Conversions.IntFromString(parts[i + 2], -1);

                    if (readyStatus == -1)
                        return;

                    pInfo.Ready = readyStatus > 0;
                    pInfo.AutoReady = readyStatus > 1;

                    if (pInfo.Name == ProgramConstants.PLAYERNAME)
                        btnLaunchGame.Text = pInfo.Ready ? BTN_LAUNCH_NOT_READY : BTN_LAUNCH_READY;

                    if (savedPings.TryGetValue(pInfo.Name, out PingValue savedPing))
                        pInfo.Ping = savedPing;

                    if (savedInGameStatuses.TryGetValue(pInfo.Name, out bool savedInGame))
                        pInfo.IsInGame = savedInGame;

                    Players.Add(pInfo);
                    i += HUMAN_PLAYER_OPTIONS_LENGTH;
                }
            }

            _negotiator.RegenerateV3PlayerInfos();

            CopyPlayerDataToUI();

            // When you join a lobby, you get existing player information here.
            // Start negotiating with players that we haven't already negotiated with or in the middle of negotiating
            _negotiator.StartPendingNegotiations();
        }

        private void HandleNegotiationReportMessage(string sender, string data)
        {
            _negotiator.HandleNegotiationReportMessage(sender, data);
            CheckAllNegotiationsComplete();
        }

        private void HandleRenegotiateAll(string sender, string data)
        {
            if (sender != hostName || IsHost)
                return;

            // The running game routes its traffic through the current tunnels; tearing
            // them down would freeze or break it. RestartNegotiations refuses too — this
            // early-out just avoids a misleading "renegotiating" chat notice.
            if (ProgramConstants.IsInGame)
            {
                Logger.Log("Ignored a renegotiate-all request because the game is running.");
                return;
            }

            // The payload is the host's authoritative participant list: the players the
            // host sees in the lobby. Restart only pairs among them, so in-game players
            // are left alone even by clients that don't know they are in game (e.g.
            // someone who joined mid-game and never saw their STRTD notification).
            var participants = data
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(name => name.Trim())
                .ToHashSet();

            if (!participants.Contains(ProgramConstants.PLAYERNAME))
            {
                Logger.Log("Ignored a renegotiate-all request that does not include the local player.");
                return;
            }

            AddNotice(string.Format("{0} has requested all players renegotiate tunnel connections.".L10N("Client:Main:RenegotiateAllReceived"), sender));

            var affectedPlayers = _negotiator.PlayerInfos
                .Where(p => p.Name != ProgramConstants.PLAYERNAME && participants.Contains(p.Name))
                .ToList();
            _negotiator.RestartNegotiations(affectedPlayers);
        }

        private void RenegotiateAllCommand(string parameters)
        {
            if (_tunnelMode != TunnelMode.V3Dynamic)
            {
                AddNotice("Renegotiate is only available when using dynamic tunnels.".L10N("Client:Main:RenegotiateOnlyDynamic"));
                return;
            }

            // Peers only obey RENEGALL from the host, so a non-host restart would run
            // one-sided and leave its pairs stuck in progress.
            if (!IsHost)
            {
                AddNotice("Only the host can request a renegotiation.".L10N("Client:Main:RenegotiateHostOnly"));
                return;
            }

            TriggerRenegotiateAll();
        }

        private void TriggerRenegotiateAll()
        {
            // Only players in the lobby take part; in-game players' routes carry live game
            // traffic and are left alone. The list rides along so every receiver applies
            // the host's view instead of relying on its own possibly stale in-game flags.
            var participatingPlayers = Players.Where(p => !p.IsInGame).Select(p => p.Name).ToList();

            if (participatingPlayers.Count <= 1)
            {
                AddNotice("Cannot renegotiate: all other players are currently in game.".L10N("Client:Main:RenegotiateAllInGame"), Color.Yellow);
                return;
            }

            // One renegotiation round at a time: firing another while one is running tears
            // down in-flight negotiations whose stale packets then corrupt the fresh round.
            // Local negotiations aren't enough — the host's own pairs can finish while a pair
            // between two other players is still negotiating (their reports say InProgress),
            // and a RENEGALL landing mid-round on them is just as destructive. Only pairs
            // among the participants count, though: a pair involving an in-game player can
            // sit at InProgress (e.g. a one-sided report) without blocking renegotiation of
            // the lobby-side pairs that would fix exactly that.
            bool remoteNegotiationRunning = _negotiator.NegotiationData
                .GetIncompleteNegotiations(participatingPlayers)
                .Any(pair => pair.status == NegotiationStatus.InProgress);

            if (_negotiator.HasActiveNegotiations || remoteNegotiationRunning)
            {
                AddNotice("Tunnel negotiations are already in progress. Wait for them to finish before renegotiating.".L10N("Client:Main:RenegotiateAlreadyRunning"), Color.Yellow);
                return;
            }

            AddNotice("Requesting all players renegotiate tunnel connections...".L10N("Client:Main:RenegotiateAllSent"));
            channel.SendCTCPMessage($"{TunnelNegotiationCommands.RenegotiateAll} {string.Join(",", participatingPlayers)}", QueuedMessageType.SYSTEM_MESSAGE, 10);
            _negotiator.RestartAllNegotiations();
        }

        private void CheckAllNegotiationsComplete()
        {
            if (_tunnelMode != TunnelMode.V3Dynamic || Players.Count <= 1)
                return;

            if (_negotiator.AreAllNegotiationsSuccessful() && !_allNegotiationsCompleteMessageShown)
            {
                _allNegotiationsCompleteMessageShown = true;
                CheckHighPingPairs();
            }

            UpdateLaunchGameButtonStatus();
        }

        private void CheckHighPingPairs()
        {
            var highPingPairs = new List<(string, string, int)>();

            var playerNames = Players.Select(p => p.Name).ToList();
            foreach (var (player1, player2) in _negotiator.NegotiationData.GetPlayerPairs(playerNames))
            {
                var ping = _negotiator.NegotiationData.GetPing(player1, player2);
                if (ping.HasValue && PingQualityRules.IsHighForWarning(ping.Value))
                    highPingPairs.Add((player1, player2, ping.Value.Milliseconds));
            }

            if (highPingPairs.Count > 0)
            {
                AddNotice("Warning: The following player pairs have high ping:".L10N("Client:Main:HighPingPairsWarning"), Color.Yellow);
                foreach (var (p1, p2, ping) in highPingPairs)
                    AddNotice($"  {p1} <-> {p2}: {ping}ms", Color.Yellow);
            }

            SuggestKickForLagReduction(playerNames);
        }

        /// <summary>
        /// The game's input lag is driven by the worst pair ping in the lobby (the spawner
        /// derives the latency level from the worst connection). If removing a single player
        /// would significantly lower that worst ping, tell the host — they're the one who
        /// can act on it. Only shown once per negotiation round (called from the
        /// all-negotiations-complete path) and only for a meaningful saving.
        /// </summary>
        private void SuggestKickForLagReduction(List<string> playerNames)
        {
            if (!IsHost || playerNames.Count < 3)
                return;

            // A complete ping matrix is required — with unknown pairs the math would lie.
            var pairPings = new List<(string p1, string p2, int ping)>();
            foreach (var (p1, p2) in _negotiator.NegotiationData.GetPlayerPairs(playerNames))
            {
                var ping = _negotiator.NegotiationData.GetPing(p1, p2);
                if (!ping.HasValue || !ping.Value.IsValid())
                    return;

                pairPings.Add((p1, p2, ping.Value.Milliseconds));
            }

            if (pairPings.Count == 0)
                return;

            int worstOverall = pairPings.Max(p => p.ping);
            if (worstOverall < PingQualityRules.KickSuggestionMinWorstMs)
                return;

            string bestCandidate = null;
            int bestWorstWithout = worstOverall;

            foreach (string player in playerNames)
            {
                var remainingPairs = pairPings.Where(p => p.p1 != player && p.p2 != player).ToList();
                if (remainingPairs.Count == 0)
                    continue;

                int worstWithout = remainingPairs.Max(p => p.ping);
                if (worstWithout < bestWorstWithout)
                {
                    bestWorstWithout = worstWithout;
                    bestCandidate = player;
                }
            }

            if (bestCandidate == null || worstOverall - bestWorstWithout < PingQualityRules.KickSuggestionMinImprovementMs)
                return;

            if (bestCandidate == ProgramConstants.PLAYERNAME)
            {
                AddNotice(string.Format("Note: your connection is the bottleneck — the worst ping in this game is {0} ms, and without you it would be {1} ms.".L10N("Client:Main:KickSuggestionSelf"),
                    worstOverall, bestWorstWithout), Color.Yellow);
            }
            else
            {
                AddNotice(string.Format("Note: {0} has high ping with the other players. Kicking them would improve the worst connection from {1} ms to {2} ms.".L10N("Client:Main:KickSuggestion"),
                    bestCandidate, worstOverall, bestWorstWithout), Color.Yellow);
            }
        }

        /// <summary>
        /// Broadcasts game options to non-host players
        /// when the host has changed an option.
        /// </summary>
        protected override void OnGameOptionChanged()
        {
            base.OnGameOptionChanged();

            if (!IsHost)
                return;

            bool[] optionValues = new bool[CheckBoxes.Count];
            for (int i = 0; i < CheckBoxes.Count; i++)
                optionValues[i] = CheckBoxes[i].Checked;

            // Let's pack the booleans into bytes
            List<byte> byteList = Conversions.BoolArrayIntoBytes(optionValues).ToList();

            while (byteList.Count % 4 != 0)
                byteList.Add(0);

            int integerCount = byteList.Count / 4;
            byte[] byteArray = byteList.ToArray();

            ExtendedStringBuilder sb = new ExtendedStringBuilder(string.Empty, true, ';');

            for (int i = 0; i < integerCount; i++)
                sb.Append(BinaryPrimitives.ReadInt32LittleEndian(byteArray.AsSpan(i * 4)));

            // We don't gain much in most cases by packing the drop-down values
            // (because they're bytes to begin with, and usually non-zero),
            // so let's just transfer them as usual

            foreach (GameLobbyDropDown dd in DropDowns)
                sb.Append(dd.SelectedIndex);

            sb.Append(Convert.ToInt32(Map?.Official ?? false));
            sb.Append(Map?.SHA1 ?? string.Empty);
            sb.Append(GameMode?.Name ?? string.Empty);
            sb.Append(FrameSendRate);
            sb.Append(MaxAhead);
            sb.Append(ProtocolVersion);
            sb.Append(RandomSeed);
            sb.Append(Convert.ToInt32(RemoveStartingLocations));
            sb.Append(Map?.UntranslatedName ?? string.Empty);
            sb.Append((int)_tunnelMode);
            sb.Append(ddDifficulty?.SelectedIndex ?? -1);

            string gameOptions = sb.ToString();

            SendRoomStatePart(ROOM_STATE_GAME_OPTIONS, "GO", gameOptions, EncodeCompactGameOptions(gameOptions, integerCount + DropDowns.Count));

            // Map and game mode changes always end up here.
            ScheduleGameBroadcastIfChanged();
        }

        /// <summary>
        /// Handles game option messages received from the game host.
        /// </summary>
        /// <summary>
        /// Shortens the content of a GO message for the compact room state message.
        /// </summary>
        /// <param name="gameOptions">The content of the GO message.</param>
        /// <param name="mapFieldsIndex">The index of the "map is official" field, which the
        /// map hash, game mode and, further on, the map name follow.</param>
        private string EncodeCompactGameOptions(string gameOptions, int mapFieldsIndex)
        {
            string[] fields = gameOptions.Split(RoomStateCodec.FIELD_SEPARATOR);

            // Every client has the official maps and finds the name by the map's hash.
            // The name of a custom map stays, because it is needed to download the map.
            if (Map != null && Map.Official && fields.Length > mapFieldsIndex + 8)
                fields[mapFieldsIndex + 8] = string.Empty;

            return RoomStateCodec.EncodeFields(string.Join(RoomStateCodec.FIELD_SEPARATOR.ToString(), fields));
        }

        private void ApplyGameOptions(string sender, string message)
        {
            if (sender != hostName)
                return;

            string[] parts = message.Split(';');

            // The host packs 32 check boxes into each integer, so it sends one integer
            // for 1 to 32 check boxes, two for 33 to 64, and so on
            int checkBoxIntegerCount = (CheckBoxes.Count + 31) / 32;

            int partIndex = checkBoxIntegerCount + DropDowns.Count;

            if (parts.Length < partIndex + 11 ||
                (parts[partIndex + 1].Length > 0 && !MapSharer.IsValidSHA1(parts[partIndex + 1])))
            {
                AddNotice(("The game host has sent an invalid game options message! " +
                    "The game host's game version might be different from yours.").L10N("Client:Main:HostGameOptionInvalid"), Color.Red);
                return;
            }

            string mapOfficial = parts[partIndex];
            bool isMapOfficial = Conversions.BooleanFromString(mapOfficial, true);

            string mapSHA1 = parts[partIndex + 1];

            string gameMode = parts[partIndex + 2];

            int frameSendRate = Conversions.IntFromString(parts[partIndex + 3], FrameSendRate);
            if (frameSendRate != FrameSendRate)
            {
                FrameSendRate = frameSendRate;
                AddNotice(string.Format("The game host has changed FrameSendRate (order lag) to {0}".L10N("Client:Main:HostChangeFrameSendRate"), frameSendRate));
            }

            int maxAhead = Conversions.IntFromString(parts[partIndex + 4], MaxAhead);
            if (maxAhead != MaxAhead)
            {
                MaxAhead = maxAhead;
                AddNotice(string.Format("The game host has changed MaxAhead to {0}".L10N("Client:Main:HostChangeMaxAhead"), maxAhead));
            }

            int protocolVersion = Conversions.IntFromString(parts[partIndex + 5], ProtocolVersion);
            if (protocolVersion != ProtocolVersion)
            {
                ProtocolVersion = protocolVersion;
                AddNotice(string.Format("The game host has changed ProtocolVersion to {0}".L10N("Client:Main:HostChangeProtocolVersion"), protocolVersion));
            }

            string mapName = parts[partIndex + 8];
            GameModeMap currentGameModeMap = GameModeMap;

            lastGameMode = gameMode;
            lastMapSHA1 = mapSHA1;
            lastMapName = mapName;

            GameModeMap = GameModeMaps.FirstOrDefault(gmm => gmm.GameMode.Name == gameMode && gmm.Map.SHA1 == mapSHA1);
            if (GameModeMap == null)
            {
                ChangeMap(null);

                if (!string.IsNullOrEmpty(mapSHA1))
                {
                    if (!isMapOfficial)
                        RequestMap(mapSHA1);
                    else
                        ShowOfficialMapMissingMessage(mapSHA1);
                }
            }
            else if (GameModeMap != currentGameModeMap)
            {
                ChangeMap(GameModeMap);
            }

            // By changing the game options after changing the map, we know which
            // game options were changed by the map and which were changed by the game host

            // If the map doesn't exist on the local installation, it's impossible
            // to know which options were set by the host and which were set by the
            // map, so we'll just assume that the host has set all the options.
            // Very few (if any) custom maps force options, so it'll be correct nearly always

            for (int i = 0; i < checkBoxIntegerCount; i++)
            {
                if (parts.Length <= i)
                    return;

                int checkBoxStatusInt;
                bool success = int.TryParse(parts[i], out checkBoxStatusInt);

                if (!success)
                {
                    AddNotice(("Failed to parse check box options sent by game host!" +
                        "The game host's game version might be different from yours.").L10N("Client:Main:HostCheckBoxParseError"), Color.Red);
                    return;
                }

                byte[] byteArray = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(byteArray, checkBoxStatusInt);
                bool[] boolArray = Conversions.BytesIntoBoolArray(byteArray);

                for (int optionIndex = 0; optionIndex < boolArray.Length; optionIndex++)
                {
                    int gameOptionIndex = i * 32 + optionIndex;

                    if (gameOptionIndex >= CheckBoxes.Count)
                        break;

                    GameLobbyCheckBox checkBox = CheckBoxes[gameOptionIndex];

                    if (checkBox.Checked != boolArray[optionIndex])
                    {
                        if (boolArray[optionIndex])
                            AddNotice(string.Format("The game host has enabled {0}".L10N("Client:Main:HostEnableOption"), checkBox.Text));
                        else
                            AddNotice(string.Format("The game host has disabled {0}".L10N("Client:Main:HostDisableOption"), checkBox.Text));
                    }

                    CheckBoxes[gameOptionIndex].Checked = boolArray[optionIndex];
                }
            }

            for (int i = checkBoxIntegerCount; i < DropDowns.Count + checkBoxIntegerCount; i++)
            {
                if (parts.Length <= i)
                {
                    AddNotice(("The game host has sent an invalid game options message! " +
                    "The game host's game version might be different from yours.").L10N("Client:Main:HostGameOptionInvalid"), Color.Red);
                    return;
                }

                int ddSelectedIndex;
                bool success = int.TryParse(parts[i], out ddSelectedIndex);

                if (!success)
                {
                    AddNotice(("Failed to parse drop down options sent by game host (2)! " +
                        "The game host's game version might be different from yours.").L10N("Client:Main:HostDropDownParseError"), Color.Red);
                    return;
                }

                GameLobbyDropDown dd = DropDowns[i - checkBoxIntegerCount];

                if (ddSelectedIndex < 0 || ddSelectedIndex >= dd.Items.Count)
                    continue;

                if (dd.SelectedIndex != ddSelectedIndex)
                {
                    string ddName = dd.OptionName;
                    if (dd.OptionName == null)
                        ddName = dd.Name;

                    AddNotice(string.Format("The game host has set {0} to {1}".L10N("Client:Main:HostSetOption"), ddName, dd.Items[ddSelectedIndex].Text));
                }

                DropDowns[i - checkBoxIntegerCount].SelectedIndex = ddSelectedIndex;
            }

            int randomSeed;
            bool parseSuccess = int.TryParse(parts[partIndex + 6], out randomSeed);

            if (!parseSuccess)
            {
                AddNotice(("Failed to parse random seed from game options message! " +
                    "The game host's game version might be different from yours.").L10N("Client:Main:HostRandomSeedError"), Color.Red);
            }

            bool removeStartingLocations = Convert.ToBoolean(Conversions.IntFromString(parts[partIndex + 7],
                Convert.ToInt32(RemoveStartingLocations)));
            SetRandomStartingLocations(removeStartingLocations);

            RandomSeed = randomSeed;

            if (parts.Length > partIndex + 9)
            {
                int tunnelMode = Conversions.IntFromString(parts[partIndex + 9], (int)TunnelMode.V3Static);
                HandleTunnelModeChange((TunnelMode)tunnelMode, false);
            }

            if (parts.Length > partIndex + 10 && GameMode != null && GameMode.UseDifficultyDropDown == true && ddDifficulty != null)
            {
                SetDifficultyFromHost(parts[partIndex + 10]);
            }
        }

        private void HandleTunnelModeChange(TunnelMode mode, bool isHostInitiated, bool autoSelectTunnel = true)
        {
            if (mode == _tunnelMode)
                return;

            bool newUseDynamic = mode == TunnelMode.V3Dynamic;
            var oldMode = _tunnelMode;
            _tunnelMode = mode;

            _negotiator.ApplyModeTransition(oldMode, mode);

            string modeDescription = mode.GetDescription();
            AddNotice(isHostInitiated
                ? string.Format("Tunnel mode changed to {0}.".L10N("Client:Main:TunnelModeChanged"), modeDescription)
                : string.Format("The game host has changed tunnel mode to {0}.".L10N("Client:Main:TunnelModeChangedByHost"), modeDescription));

            if (IsHost)
            {
                btnChangeTunnel.Enable();
                if (newUseDynamic)
                    tunnelHandler.CurrentTunnel = null;
                else if (autoSelectTunnel)
                    AutoSelectBestTunnel();
            }
            else
            {
                btnChangeTunnel.Disable();
            }

            if (newUseDynamic)
                btnNegotiationStatus?.Enable();
            else
                btnNegotiationStatus?.Disable();

            _allNegotiationsCompleteMessageShown = false;

            if (newUseDynamic)
            {
                foreach (PlayerInfo pInfo in Players)
                {
                    pInfo.Ping = PingValue.Unknown;
                    UpdatePlayerPingIndicator(pInfo);
                }
                CopyPlayerDataToUI();
            }
            else
            {
                _negotiationStatusPanel.Disable();
            }
        }

        private void RequestMap(string mapSHA1)
        {
            if (UserINISettings.Instance.EnableMapSharing)
            {
                AddNotice("The game host has selected a map that doesn't exist on your installation.".L10N("Client:Main:MapNotExist"));
                mapSharingConfirmationPanel.ShowForMapDownload();
            }
            else
            {
                AddNotice("The game host has selected a map that doesn't exist on your installation.".L10N("Client:Main:MapNotExist") + " " +
                    ("Because you've disabled map sharing, it cannot be transferred. The game host needs " +
                    "to change the map or you will be unable to participate in the match.").L10N("Client:Main:MapSharingDisabledNotice"));
                channel.SendCTCPMessage(MAP_SHARING_DISABLED_MESSAGE, QueuedMessageType.SYSTEM_MESSAGE, 9);
            }
        }

        private void ShowOfficialMapMissingMessage(string sha1)
        {
            AddNotice(("The game host has selected an official map that doesn't exist on your installation. " +
                "This could mean that the game host has modified game files, or is running a different game version. " +
                "They need to change the map or you will be unable to participate in the match.").L10N("Client:Main:OfficialMapNotExist"));
            channel.SendCTCPMessage(MAP_SHARING_FAIL_MESSAGE + " " + sha1, QueuedMessageType.SYSTEM_MESSAGE, 9);
        }

        private void MapSharingConfirmationPanel_MapDownloadConfirmed(object sender, EventArgs e)
        {
            Logger.Log("Map sharing confirmed.");
            AddNotice("Attempting to download map.".L10N("Client:Main:DownloadingMap"));
            mapSharingConfirmationPanel.SetDownloadingStatus();
            confirmedMapDownloadSHA1 = lastMapSHA1;
            MapSharer.DownloadMap(lastMapSHA1, localGame, lastMapName);
        }

        protected override void ChangeMap(GameModeMap gameModeMap)
        {
            mapSharingConfirmationPanel.Disable();
            base.ChangeMap(gameModeMap);
        }

        protected override void HandleMapUpdated(Map updatedMap, string previousSHA1)
        {
            base.HandleMapUpdated(updatedMap, previousSHA1);

            // If the host's currently selected map was updated, broadcast the new map to other players
            if (IsHost && Map != null && Map.SHA1 == updatedMap.SHA1)
                OnGameOptionChanged();
        }

        /// <summary>
        /// Signals other players that the local player has returned from the game,
        /// and unlocks the game as well as generates a new random seed as the game host.
        /// </summary>
        protected override void GameProcessExited()
        {
            ResetGameState();
        }

        protected void GameStartAborted()
        {
            ResetGameState();
        }

        protected void ResetGameState()
        {
            base.GameProcessExited();

            tunnelHandler.StopGameBridge();

            channel.SendCTCPMessage("RETURN", QueuedMessageType.SYSTEM_MESSAGE, 20);
            ReturnNotification(ProgramConstants.PLAYERNAME);

            if (IsHost)
            {
                RandomSeed = random.Next();
                OnGameOptionChanged();
                ClearReadyStatuses();
                CopyPlayerDataToUI();
                BroadcastPlayerOptions();
                BroadcastPlayerExtraOptions();
                StartInactiveCheck();

                if (Players.Count < playerLimit)
                    UnlockGame(true);
            }
        }

        /// <summary>
        /// Handles the "STARTV2" (game start) command sent by the game host.
        /// </summary>
        private void NonHostLaunchGameV2(string sender, string message)
        {
            if (sender != hostName)
                return;

            if (ProgramConstants.IsInGame)
            {
                Logger.Log("NonHostLaunchGameV2: Ignoring game start while still in a running game.");
                NotifyStartFailed();

                return;
            }

            if (Map == null)
            {
                GameStartAborted();
                return;
            }

            string[] parts = message.Split(';');

            if (parts.Length < 1)
                return;

            UniqueGameID = Conversions.IntFromString(parts[0], -1);
            if (UniqueGameID < 0)
                return;

            var recentPlayers = new List<string>();

            for (int i = 1; i < parts.Length; i += 2)
            {
                if (parts.Length <= i + 1)
                    return;

                string pName = parts[i];
                string[] ipAndPort = parts[i + 1].Split(':');

                if (ipAndPort.Length < 2)
                    return;

                int port;
                bool success = int.TryParse(ipAndPort[1], out port);

                if (!success)
                    return;

                // The host's tunnel address is authoritative: if our CurrentTunnel is out of
                // sync (e.g. we joined around a tunnel change and missed the CHTNL message),
                // playing on the wrong tunnel would silently break the match for us.
                if (pName == ProgramConstants.PLAYERNAME &&
                    !string.Equals(tunnelHandler.CurrentTunnel?.Address, ipAndPort[0], StringComparison.OrdinalIgnoreCase))
                {
                    var matchedTunnel = tunnelHandler.Tunnels.FirstOrDefault(t => t.Version == 2 &&
                        string.Equals(t.Address, ipAndPort[0], StringComparison.OrdinalIgnoreCase));

                    if (matchedTunnel != null)
                    {
                        Logger.Log($"NonHostLaunchGameV2: Correcting tunnel to host-specified {matchedTunnel.Name} ({ipAndPort[0]}).");
                        tunnelHandler.CurrentTunnel = matchedTunnel;
                    }
                    else
                    {
                        AddNotice(("Failed to match the tunnel address provided by the host to any " +
                            "available tunnel server. The game cannot be started.").L10N("Client:Main:TunnelErrorMessage"),
                            ERROR_MESSAGE_COLOR);
                        Logger.Log("NonHostLaunchGameV2: Failed to match tunnel address: " + ipAndPort[0]);
                        return;
                    }
                }

                PlayerInfo pInfo = Players.Find(p => p.Name == pName);

                if (pInfo == null)
                    return;

                pInfo.Port = port;
                recentPlayers.Add(pName);
            }
            cncnetUserData.AddRecentPlayers(recentPlayers, channel.UIName);

            StartGameOrShowError();
        }

        /// <summary>
        /// Handles the "STARTV3" (game start) command sent by the game host.
        /// </summary>
        private void NonHostLaunchGameV3(string sender, string message)
        {
            if (sender != hostName)
                return;

            if (ProgramConstants.IsInGame)
            {
                Logger.Log("NonHostLaunchGameV3: Ignoring game start while still in a running game.");
                NotifyStartFailed();
                return;
            }

            if (Map == null)
            {
                GameStartAborted();
                return;
            }

            string[] parts = message.Split(';');

            if (parts.Length != (Players.Count * 3) + 1)
            {
                Logger.Log($"NonHostLaunchGameV3: Invalid start message: expected {(Players.Count * 3) + 1} parts for {Players.Count} players, got {parts.Length}.");
                NotifyStartFailed();
                return;
            }

            UniqueGameID = Conversions.IntFromString(parts[0], -1);
            if (UniqueGameID < 0)
            {
                Logger.Log("NonHostLaunchGameV3: Invalid game ID in start message.");
                NotifyStartFailed();
                return;
            }

            var recentPlayers = new List<string>();

            for (int i = 0; i < Players.Count; i++)
            {
                int offset = 1 + i * 3;
                if (!_negotiator.ApplyV3StartEntry(parts, offset, i))
                {
                    Logger.Log($"NonHostLaunchGameV3: Could not apply start entry for player at position {i}.");
                    NotifyStartFailed();
                    return;
                }

                recentPlayers.Add(parts[offset + 1]);
            }

            cncnetUserData.AddRecentPlayers(recentPlayers, channel.UIName);
            StartGameOrShowError();
        }

        /// <summary>
        /// Tells the player their client could not act on the host's game start message —
        /// everyone else launches, so silence here would leave them stranded in the lobby
        /// with no explanation.
        /// </summary>
        private void NotifyStartFailed()
        {
            AddNotice(("Failed to process the game start message from the host. The game was started " +
                "without you. The host's player list may be out of sync with yours. Try rejoining the game.").L10N("Client:Main:StartMessageInvalid"),
                ERROR_MESSAGE_COLOR);
        }

        protected override void StartGame()
        {
            AddNotice("Starting game...".L10N("Client:Main:StartingGame"));

            FileHashCalculator fhc = new FileHashCalculator();
            fhc.CalculateHashes();

            // gameFilesHash is null only if the game starts before the hash from joining the
            // room is ready. Then there is nothing earlier to compare with.
            if (gameFilesHash != null && gameFilesHash != fhc.GetCompleteHash())
            {
                Logger.Log("Game files modified during client session!");
                channel.SendCTCPMessage(CHEAT_DETECTED_MESSAGE, QueuedMessageType.INSTANT_MESSAGE, 0);
                HandleCheatDetectedMessage(ProgramConstants.PLAYERNAME);
            }

            StopInactiveCheck();

            if (_tunnelMode == TunnelMode.V3Dynamic || tunnelHandler.CurrentTunnel?.Version == 3)
            {
                PlayerInfo localPlayer = FindLocalPlayer();
                if (localPlayer == null)
                {
                    Logger.Log("Could not find local player.");
                    return;
                }

                if (!_negotiator.StartGameBridge())
                {
                    AddNotice("Could not reserve a local port for the game tunnel bridge. Try again or restart the client.".L10N("Client:Main:GamePortReserveFailed"), ERROR_MESSAGE_COLOR);
                    return;
                }
            }

            channel.SendCTCPMessage("STRTD", QueuedMessageType.SYSTEM_MESSAGE, 20);

            base.StartGame();
        }

        protected override void WriteSpawnIniAdditions(IniFile iniFile)
        {
            base.WriteSpawnIniAdditions(iniFile);

            PlayerInfo localPlayer = FindLocalPlayer();
            if (localPlayer == null)
                return;

            if (_tunnelMode != TunnelMode.V2Legacy)
            {
                // Tell the game to connect to our bridge.
                iniFile.SetStringValue("Tunnel", "Ip", IPAddress.Loopback.ToString());
                iniFile.SetIntValue("Tunnel", "Port", tunnelHandler.ReservedGamePort ?? localPlayer.Port);
            }
            else if (tunnelHandler.CurrentTunnel != null)
            {
                iniFile.SetStringValue("Tunnel", "Ip", tunnelHandler.CurrentTunnel.Address);
                iniFile.SetIntValue("Tunnel", "Port", tunnelHandler.CurrentTunnel.Port);
            }

            iniFile.SetIntValue("Settings", "GameID", UniqueGameID);
            iniFile.SetBooleanValue("Settings", "Host", IsHost);
            iniFile.SetIntValue("Settings", "Port", localPlayer.Port);
        }
        protected override void SendChatMessage(string message) => channel.SendChatMessage(message, chatColor);

        #region Notifications

        private void HandleNotification(string sender, Action handler)
        {
            if (sender != hostName)
                return;

            handler();
        }

        private void HandleIntNotification(string sender, int parameter, Action<int> handler)
        {
            if (sender != hostName)
                return;

            handler(parameter);
        }

        protected override void GetReadyNotification()
        {
            base.GetReadyNotification();
#if WINFORMS
            WindowManager.FlashWindow();
#endif
            TopBar.SwitchToPrimary();

            if (IsHost)
                channel.SendCTCPMessage("GETREADY", QueuedMessageType.GAME_GET_READY_MESSAGE, 0);
        }

        protected override void AISpectatorsNotification()
        {
            base.AISpectatorsNotification();

            if (IsHost)
                channel.SendCTCPMessage("AISPECS", QueuedMessageType.GAME_NOTIFICATION_MESSAGE, 0);
        }

        protected override void InsufficientPlayersNotification()
        {
            base.InsufficientPlayersNotification();

            if (IsHost)
                channel.SendCTCPMessage("INSFSPLRS", QueuedMessageType.GAME_NOTIFICATION_MESSAGE, 0);
        }

        protected override void TooManyPlayersNotification()
        {
            base.TooManyPlayersNotification();

            if (IsHost)
                channel.SendCTCPMessage("TMPLRS", QueuedMessageType.GAME_NOTIFICATION_MESSAGE, 0);
        }

        protected override void SharedColorsNotification()
        {
            base.SharedColorsNotification();

            if (IsHost)
                channel.SendCTCPMessage("CLRS", QueuedMessageType.GAME_NOTIFICATION_MESSAGE, 0);
        }

        protected override void SharedStartingLocationNotification()
        {
            base.SharedStartingLocationNotification();

            if (IsHost)
                channel.SendCTCPMessage("SLOC", QueuedMessageType.GAME_NOTIFICATION_MESSAGE, 0);
        }

        protected override void LockGameNotification()
        {
            base.LockGameNotification();

            if (IsHost)
                channel.SendCTCPMessage("LCKGME", QueuedMessageType.GAME_NOTIFICATION_MESSAGE, 0);
        }

        protected override void NotVerifiedNotification(int playerIndex)
        {
            base.NotVerifiedNotification(playerIndex);

            if (IsHost)
                channel.SendCTCPMessage("NVRFY " + playerIndex, QueuedMessageType.GAME_NOTIFICATION_MESSAGE, 0);
        }

        protected override void StillInGameNotification(int playerIndex)
        {
            base.StillInGameNotification(playerIndex);

            if (IsHost)
                channel.SendCTCPMessage("INGM " + playerIndex, QueuedMessageType.GAME_NOTIFICATION_MESSAGE, 0);
        }

        private void GameStartedNotification(string sender)
        {
            PlayerInfo pInfo = Players.Find(p => p.Name == sender);

            if (pInfo != null)
                pInfo.IsInGame = true;

            CopyPlayerDataToUI();
        }

        private void ReturnNotification(string sender)
        {
            AddNotice(string.Format("{0} has returned from the game.".L10N("Client:Main:PlayerReturned"), sender));

            PlayerInfo pInfo = Players.Find(p => p.Name == sender);

            if (pInfo != null)
                pInfo.IsInGame = false;

            sndReturnSound.Play();
            CopyPlayerDataToUI();
        }

        private void HandleTunnelPing(string sender, int ping)
        {
            if (_tunnelMode == TunnelMode.V3Dynamic)
                return;

            PlayerInfo pInfo = Players.Find(p => p.Name.Equals(sender));
            if (pInfo != null)
            {
                pInfo.Ping = ping >= 0 ? PingValue.FromMs(ping) : PingValue.Unknown;
                UpdatePlayerPingIndicator(pInfo);
            }
        }

        private void FileHashNotification(string sender, string filesHash)
        {
            if (!IsHost)
                return;

            PlayerInfo pInfo = Players.Find(p => p.Name == sender);

            if (pInfo != null)
                pInfo.HashReceived = true;
            CopyPlayerDataToUI();

            if (gameFilesHash == null)
            {
                // Our own hash is still being calculated; compare when it is ready
                pendingPlayerFileHashes.Add((sender, filesHash));
                return;
            }

            CompareFilesHashWithPlayer(sender, filesHash);
        }

        private void CompareFilesHashWithPlayer(string sender, string filesHash)
        {
            if (filesHash != gameFilesHash)
            {
                channel.SendCTCPMessage("MM " + sender, QueuedMessageType.GAME_CHEATER_MESSAGE, 10);
                CheaterNotification(ProgramConstants.PLAYERNAME, sender);
            }
        }

        private void CheaterNotification(string sender, string cheaterName)
        {
            if (sender != hostName)
                return;

            AddNotice(string.Format("Player {0} has different files compared to the game host. Either {0} or the game host could be cheating.".L10N("Client:Main:DifferentFileCheating"), cheaterName), Color.Red);
        }

        protected override void BroadcastDiceRoll(int dieSides, int[] results)
        {
            string resultString = string.Join(",", results);
            channel.SendCTCPMessage($"{DICE_ROLL_MESSAGE} {dieSides},{resultString}", QueuedMessageType.CHAT_MESSAGE, QueuedMessagePriority.USER_CHAT);
            PrintDiceRollResult(ProgramConstants.PLAYERNAME, dieSides, results);
        }

        #endregion

        protected override void HandleLockGameButtonClick()
        {
            if (!Locked)
            {
                AddNotice("You've locked the game room.".L10N("Client:Main:RoomLockedByYou"));
                LockGame();
            }
            else
            {
                if (Players.Count < playerLimit)
                {
                    AddNotice("You've unlocked the game room.".L10N("Client:Main:RoomUnlockedByYou"));
                    UnlockGame(false);
                }
                else
                    AddNotice(string.Format(
                        "Cannot unlock game. The player limit ({0}) has been reached.".L10N("Client:Main:RoomCantUnlockAsLimit"), playerLimit));
            }
        }

        protected override void LockGame() => LockGame(false);

        /// <summary>
        /// Locks the game room.
        /// </summary>
        /// <param name="queued">If true, the lock is sent through the send queue behind the
        /// room state messages instead of at once.</param>
        private void LockGame(bool queued)
        {
            string lockCommand = string.Format("MODE {0} +i", channel.ChannelName);
            string unlockCommand = string.Format("MODE {0} -i", channel.ChannelName);

            if (queued || lockChangesUseQueue)
            {
                lockChangesUseQueue = true;

                // An unlock that is still waiting in the queue never reached the server, so the
                // room is still locked there and taking the unlock back is all that is needed.
                // Otherwise the send thread may be writing the unlock right now, and the lock
                // goes through the same queue to arrive after it, never before it.
                if (!connectionManager.RemoveQueuedMessages(unlockCommand))
                {
                    connectionManager.RemoveQueuedMessages(lockCommand);
                    connectionManager.SendCustomMessage(new QueuedMessage(lockCommand,
                        QueuedMessageType.SYSTEM_MESSAGE, queued ? AUTOMATIC_LOCK_PRIORITY : ORDERED_LOCK_PRIORITY));
                }
            }
            else
            {
                connectionManager.SendCustomMessage(new QueuedMessage(
                    lockCommand, QueuedMessageType.INSTANT_MESSAGE, -1));
            }

            Locked = true;
            btnLockGame.Text = "Unlock Game".L10N("Client:Main:UnlockGame");
            AccelerateGameBroadcasting();
        }

        protected override void UnlockGame(bool announce)
        {
            string lockCommand = string.Format("MODE {0} +i", channel.ChannelName);
            string unlockCommand = string.Format("MODE {0} -i", channel.ChannelName);

            if (lockChangesUseQueue)
            {
                // The same in the other direction: a lock that is still waiting in the queue
                // never reached the server, so no unlock is needed. Otherwise the unlock
                // follows the lock through the queue.
                if (!connectionManager.RemoveQueuedMessages(lockCommand))
                {
                    connectionManager.RemoveQueuedMessages(unlockCommand);
                    connectionManager.SendCustomMessage(new QueuedMessage(
                        unlockCommand, QueuedMessageType.SYSTEM_MESSAGE, ORDERED_LOCK_PRIORITY));
                }
            }
            else
            {
                connectionManager.SendCustomMessage(new QueuedMessage(
                    unlockCommand, QueuedMessageType.INSTANT_MESSAGE, -1));
            }

            Locked = false;
            if (announce)
                AddNotice("The game room has been unlocked.".L10N("Client:Main:GameRoomUnlocked"));
            btnLockGame.Text = "Lock Game".L10N("Client:Main:LockGame");
            AccelerateGameBroadcasting();
        }

        protected override void KickPlayer(int playerIndex)
        {
            if (playerIndex >= Players.Count)
                return;

            var pInfo = Players[playerIndex];

            AddNotice(string.Format("Kicking {0} from the game...".L10N("Client:Main:KickPlayer"), pInfo.Name));
            channel.SendKickMessage(pInfo.Name, 8);
        }

        protected override void BanPlayer(int playerIndex)
        {
            if (playerIndex >= Players.Count)
                return;

            var pInfo = Players[playerIndex];

            var user = connectionManager.UserList.FirstOrDefault(u => u.Name == pInfo.Name);

            if (user != null)
            {
                AddNotice(string.Format("Banning and kicking {0} from the game...".L10N("Client:Main:BanAndKickPlayer"), pInfo.Name));
                channel.SendBanMessage(user.Hostname, 8);
                channel.SendKickMessage(user.Name, 8);
            }
        }

        private void HandleCheatDetectedMessage(string sender) =>
            AddNotice(string.Format("{0} has modified game files during the client session. They are likely attempting to cheat!".L10N("Client:Main:PlayerModifyFileCheat"), sender), Color.Red);

        private void HandleTunnelServerChangeMessage(string sender, string tunnelAddressAndPort)
        {
            if (sender != hostName)
                return;

            string[] split = tunnelAddressAndPort.Split(':');
            if (split.Length < 2 || !int.TryParse(split[1], out int tunnelPort))
                return;

            string tunnelAddress = split[0];

            CnCNetTunnel tunnel = tunnelHandler.Tunnels.Find(t => t.Address == tunnelAddress && t.Port == tunnelPort);
            if (tunnel == null)
            {
                tunnelErrorMode = true;
                AddNotice(("The game host has selected an invalid tunnel server! " +
                    "The game host needs to change the server or you will be unable " +
                    "to participate in the match.").L10N("Client:Main:HostInvalidTunnel"),
                    Color.Yellow);
                UpdateLaunchGameButtonStatus();
                return;
            }

            tunnelErrorMode = false;
            AddNotice(string.Format("The game host has changed the tunnel server to: {0}".L10N("Client:Main:HostChangeTunnel"), tunnel.Name));
            HandleTunnelServerChange(tunnel);
            UpdateLaunchGameButtonStatus();
        }

        private void AutoSelectBestTunnel()
        {
            int targetVersion = _tunnelMode == TunnelMode.V2Legacy ? 2 : 3;

            var bestTunnel = tunnelHandler.Tunnels
                .Where(t => t.Ping.IsValid()
                    && (UserINISettings.Instance.PingUnofficialCnCNetTunnels || t.Official || t.Recommended)
                    && t.Version == targetVersion)
                .OrderBy(t => t.Ping.Milliseconds)
                .FirstOrDefault();

            if (bestTunnel != null)
            {
                AddNotice(string.Format("Auto-selected tunnel: {0} (Ping: {1}ms)".L10N("Client:Main:AutoSelectedTunnel"), bestTunnel.Name, bestTunnel.Ping.Milliseconds));
                channel.SendCTCPMessage($"{TunnelNegotiationCommands.ChangeTunnelServer} {bestTunnel.Address}:{bestTunnel.Port}",
                    QueuedMessageType.SYSTEM_MESSAGE, 10);
                HandleTunnelServerChange(bestTunnel);
            }
        }

        /// <summary>
        /// Changes the tunnel server used for the game.
        /// </summary>
        /// <param name="tunnel">The new tunnel server to use.</param>
        private void HandleTunnelServerChange(CnCNetTunnel tunnel)
        {
            bool tunnelChanged = tunnelHandler.CurrentTunnel == null ||
                tunnelHandler.CurrentTunnel.Address != tunnel.Address ||
                tunnelHandler.CurrentTunnel.Port != tunnel.Port;

            tunnelHandler.CurrentTunnel = tunnel;

            // Old pings were measured against the previous tunnel — show unknown until fresh
            // TNLPNG values arrive rather than presenting stale values as current. Gated on an
            // actual tunnel change so repeated/no-op change messages can't flicker the display.
            if (tunnelChanged && _tunnelMode != TunnelMode.V3Dynamic)
            {
                foreach (PlayerInfo pInfo in Players)
                {
                    pInfo.Ping = PingValue.Unknown;
                    UpdatePlayerPingIndicator(pInfo);
                }
            }

            CopyPlayerDataToUI();

            // Pings measured against the new tunnel must be reported even if unchanged
            tunnelPingResendCount = Math.Max(tunnelPingResendCount, 1);
            UpdatePing();

            _negotiator.ApplyStaticTunnel(tunnel);
        }

        protected override bool UpdateLaunchGameButtonStatus()
        {
            btnLaunchGame.Enabled = base.UpdateLaunchGameButtonStatus() && !tunnelErrorMode;
            return btnLaunchGame.Enabled;
        }

        #region CnCNet map sharing

        private void MapSharer_MapDownloadFailed(object sender, SHA1EventArgs e)
            => WindowManager.AddCallback(new Action<SHA1EventArgs>(MapSharer_HandleMapDownloadFailed), e);

        private void MapSharer_HandleMapDownloadFailed(SHA1EventArgs e)
        {
            // If the host has already communicated their upload result (MAPOK or MAPFAIL),
            // we should not request them to re-upload the map — it won't help.
            // Notify the channel that this player cannot get the map.
            if (hostUploadedMaps.Contains(e.SHA1))
            {
                AddNotice("Download of the custom map failed. The host needs to change the map or you will be unable to participate in this match.".L10N("Client:Main:DownloadCustomMapFailed"));
                mapSharingConfirmationPanel.SetFailedStatus();

                channel.SendCTCPMessage(MAP_SHARING_FAIL_MESSAGE + " " + e.SHA1, QueuedMessageType.SYSTEM_MESSAGE, 9);
                return;
            }
            else if (chatCommandDownloadedMaps.Contains(e.SHA1))
            {
                // Notify the user that their chat command map download failed.
                // Do not notify other users with a CTCP message as this is irrelevant to them.
                AddNotice("Downloading map via chat command has failed. Check the map ID and try again.".L10N("Client:Main:DownloadMapCommandFailedGeneric"));
                mapSharingConfirmationPanel.SetFailedStatus();
                return;
            }

            AddNotice("Requesting the game host to upload the map to the CnCNet map database.".L10N("Client:Main:RequestHostUploadMapToDB"));

            channel.SendCTCPMessage(MAP_SHARING_UPLOAD_REQUEST + " " + e.SHA1, QueuedMessageType.SYSTEM_MESSAGE, 9);
        }

        private void MapSharer_MapDownloadComplete(object sender, SHA1EventArgs e) =>
            WindowManager.AddCallback(new Action<SHA1EventArgs>(MapSharer_HandleMapDownloadComplete), e);

        private void MapSharer_HandleMapDownloadComplete(SHA1EventArgs e)
        {
            string mapFileName = MapSharer.GetMapFileName(e.SHA1, e.MapName);
            Logger.Log("Map " + mapFileName + " downloaded successfully.");

            // HandleMapAdded will select the map once the map loader has loaded the downloaded file.
        }

        protected override void HandleMapAdded(Map addedMap)
        {
            bool isFromChatCommand = chatCommandDownloadedMaps.Contains(addedMap.SHA1);
            bool isFromHostSharing = lastMapSHA1 == addedMap.SHA1 && !isFromChatCommand;

            // If this is a map we downloaded, select it
            if (isFromChatCommand || isFromHostSharing)
            {
                AddNotice($"Map {addedMap.Name} loaded successfully.");

                RefreshGameModeFilter();

                GameModeMap gameModeMap = GameModeMaps.FirstOrDefault(gmm => gmm.Map.SHA1 == addedMap.SHA1);

                if (gameModeMap != null)
                {
                    // select game mode
                    int gameModeIndex = ddGameModeMapFilter.Items.FindIndex(item =>
                        (item.Tag as GameModeMapFilter)?.GetGameModeMaps().Any(gmm => gmm.GameMode.Name == gameModeMap.GameMode.Name) ?? false);

                    if (gameModeIndex >= 0)
                        ddGameModeMapFilter.SelectedIndex = gameModeIndex;

                    ListMaps();

                    // select map
                    for (int i = 0; i < lbGameModeMapList.ItemCount; i++)
                    {
                        var item = lbGameModeMapList.GetItem(1, i);
                        if ((item.Tag as GameModeMap)?.Map.SHA1 == addedMap.SHA1)
                        {
                            lbGameModeMapList.SelectedIndex = i;
                            break;
                        }
                    }

                    ChangeMap(gameModeMap);
                }

                if (isFromChatCommand)
                    chatCommandDownloadedMaps.Remove(addedMap.SHA1);
            }
            else
            {
                base.HandleMapAdded(addedMap);
            }
        }

        private void MapSharer_MapUploadFailed(object sender, MapEventArgs e) =>
            WindowManager.AddCallback(new Action<MapEventArgs>(MapSharer_HandleMapUploadFailed), e);

        private void MapSharer_HandleMapUploadFailed(MapEventArgs e)
        {
            Map map = e.Map;

            AddNotice(string.Format("Uploading map {0} to the CnCNet map database failed.".L10N("Client:Main:UpdateMapToDBFailed"), map.Name));
            if (map == Map)
            {
                AddNotice("You need to change the map or some players won't be able to participate in this match.".L10N("Client:Main:YouMustReplaceMap"));
                channel.SendCTCPMessage(MAP_SHARING_FAIL_MESSAGE + " " + map.SHA1, QueuedMessageType.SYSTEM_MESSAGE, 9);
            }
        }

        private void MapSharer_MapUploadComplete(object sender, MapEventArgs e) =>
            WindowManager.AddCallback(new Action<MapEventArgs>(MapSharer_HandleMapUploadComplete), e);

        private void MapSharer_HandleMapUploadComplete(MapEventArgs e)
        {
            AddNotice(string.Format("Uploading map {0} to the CnCNet map database complete.".L10N("Client:Main:UpdateMapToDBSuccess"), e.Map.Name));
            if (e.Map == Map)
            {
                channel.SendCTCPMessage(MAP_SHARING_DOWNLOAD_REQUEST + " " + Map.SHA1, QueuedMessageType.MAP_SHARING_DOWNLOAD_MESSAGE, 9, true);
            }
        }

        /// <summary>
        /// Handles a map upload request sent by a player.
        /// </summary>
        /// <param name="sender">The sender of the request.</param>
        /// <param name="mapSHA1">The SHA1 of the requested map.</param>
        private void HandleMapUploadRequest(string sender, string mapSHA1)
        {
            // If the map was already successfully uploaded, send a download notification
            // immediately instead of re-uploading it.
            if (MapSharer.IsMapUploaded(mapSHA1))
            {
                Logger.Log("HandleMapUploadRequest: Map " + mapSHA1 + " is already uploaded, sending download notification.");

                if (Map != null && Map.SHA1 == mapSHA1)
                    channel.SendCTCPMessage(MAP_SHARING_DOWNLOAD_REQUEST + " " + mapSHA1, QueuedMessageType.MAP_SHARING_DOWNLOAD_MESSAGE, 9, true);

                return;
            }

            Map map = null;

            foreach (GameMode gm in GameModeMaps.GameModes)
            {
                map = gm.Maps.Find(m => m.SHA1 == mapSHA1);

                if (map != null)
                    break;
            }

            if (map == null)
            {
                Logger.Log("Unknown map upload request from " + sender + ": " + mapSHA1);
                return;
            }

            if (map.Official)
            {
                Logger.Log("HandleMapUploadRequest: Map is official, so skip request");

                AddNotice(string.Format(("{0} doesn't have the map '{1}' on their local installation. " +
                    "The map needs to be changed or {0} is unable to participate in the match.").L10N("Client:Main:PlayerMissingMap"),
                    sender, map.Name));

                return;
            }

            if (!IsHost)
                return;

            AddNotice(string.Format(("{0} doesn't have the map '{1}' on their local installation. " +
                "Attempting to upload the map to the CnCNet map database.").L10N("Client:Main:UpdateMapToDBPrompt"),
                sender, map.Name));

            MapSharer.UploadMap(map, localGame);
        }

        /// <summary>
        /// Handles a map transfer failure message sent by either the player or the game host.
        /// </summary>
        private void HandleMapTransferFailMessage(string sender, string sha1)
        {
            if (sender == hostName)
            {
                AddNotice("The game host failed to upload the map to the CnCNet map database.".L10N("Client:Main:HostUpdateMapToDBFailed"));

                hostUploadedMaps.Add(sha1);

                if (lastMapSHA1 == sha1 && Map == null)
                {
                    AddNotice("The game host needs to change the map or you won't be able to participate in this match.".L10N("Client:Main:HostMustChangeMap"));
                }

                return;
            }

            if (lastMapSHA1 == sha1)
            {
                if (!IsHost)
                {
                    AddNotice(string.Format("{0} has failed to download the map from the CnCNet map database.".L10N("Client:Main:PlayerDownloadMapFailed") + " " +
                        "The host needs to change the map or {0} won't be able to participate in this match.".L10N("Client:Main:HostNeedChangeMapForPlayer"), sender));
                }
                else
                {
                    AddNotice(string.Format("{0} has failed to download the map from the CnCNet map database.".L10N("Client:Main:PlayerDownloadMapFailed") + " " +
                        "You need to change the map or {0} won't be able to participate in this match.".L10N("Client:Main:YouNeedChangeMapForPlayer"), sender));
                }
            }
        }

        private void HandleMapDownloadRequest(string sender, string sha1)
        {
            if (sender != hostName)
                return;

            hostUploadedMaps.Add(sha1);

            if (lastMapSHA1 == sha1 && Map == null && confirmedMapDownloadSHA1 == sha1 && UserINISettings.Instance.EnableMapSharing)
            {
                Logger.Log("The game host has uploaded the map into the database. Re-attempting download...");
                MapSharer.DownloadMap(sha1, localGame, lastMapName);
            }
        }

        private void HandleMapSharingBlockedMessage(string sender)
        {
            AddNotice(string.Format(("The selected map doesn't exist on {0}'s installation, and they " +
                "have map sharing disabled in settings. The game host needs to change to a non-custom map or " +
                "they will be unable to participate in this match.").L10N("Client:Main:PlayerMissingMapDisabledSharing"), sender));
        }

        /// <summary>
        /// Download a map from CNCNet using a map hash ID.
        ///
        /// Users and testers can get map hash IDs from this URL template:
        ///
        /// - http://mapdb.cncnet.org/search.php?game=GAME_ID&search=MAP_NAME_SEARCH_STRING
        ///
        /// </summary>
        /// <param name="parameters">
        /// This is a string beginning with the sha1 hash map ID, and (optionally) the name to use as a local filename for the map file.
        /// Every character after the first space will be treated as part of the map name.
        ///
        /// "?" characters are removed from the sha1 due to weird copy and paste behavior from the map search endpoint.
        /// </param>
        private void DownloadMapByIdCommand(string parameters)
        {
            string sha1;
            string mapName;
            string message;

            // Make sure no spaces at the beginning or end of the string will mess up arg parsing.
            parameters = parameters.Trim();
            // Check if the parameter's contain spaces.
            // The presence of spaces indicates a user-specified map name.
            int firstSpaceIndex = parameters.IndexOf(' ');

            if (firstSpaceIndex == -1)
            {
                // The user did not supply a map name.
                sha1 = parameters;
                mapName = "user_chat_command_download";
            }
            else
            {
                // User supplied a map name.
                sha1 = parameters.Substring(0, firstSpaceIndex);
                mapName = parameters.Substring(firstSpaceIndex + 1);
                mapName = mapName.Trim();
            }

            // Remove erroneous "?". These sneak in when someone double-clicks a map ID and copies it from the cncnet search endpoint.
            // There is some weird whitespace that gets copied to chat as a "?" at the end of the hash. It's hard to spot, so just hold the user's hand.
            sha1 = sha1.Replace("?", "");

            if (!MapSharer.IsValidSHA1(sha1))
            {
                message = string.Format("\"{0}\" is not a valid map ID.".L10N("Client:Main:DownloadMapCommandInvalidSha1"), sha1);
                AddNotice(message, Color.Yellow);
                Logger.Log(message);

                return;
            }

            // See if the user already has this map, with any filename, before attempting to download it.
            GameModeMap loadedMap = GameModeMaps.FirstOrDefault(gmm => gmm.Map.SHA1 == sha1);

            if (loadedMap != null)
            {
                message = String.Format(
                    "The map for ID \"{0}\" is already loaded from \"{1}.{2}\", delete the existing file before trying again.".L10N("Client:Main:DownloadMapCommandSha1AlreadyExists"),
                    sha1,
                    loadedMap.Map.BaseFilePath,
                    ClientConfiguration.Instance.MapFileExtension);
                AddNotice(message, Color.Yellow);
                Logger.Log(message);
                return;
            }

            // Replace any characters that are not safe for filenames.
            char replaceUnsafeCharactersWith = '-';
            // Use a hashset instead of an array for quick lookups in `invalidChars.Contains()`.
            HashSet<char> invalidChars = new HashSet<char>(Path.GetInvalidFileNameChars());
            string safeMapName = new String(mapName.Select(c => invalidChars.Contains(c) ? replaceUnsafeCharactersWith : c).ToArray());

            chatCommandDownloadedMaps.Add(sha1);

            message = String.Format("Attempting to download map via chat command: sha1={0}, mapName={1}".L10N("Client:Main:DownloadMapCommandStartingDownload"), sha1, mapName);
            Logger.Log(message);
            AddNotice(message);

            MapSharer.DownloadMap(sha1, localGame, safeMapName);
        }

        #endregion

        #region Game broadcasting logic

        /// <summary>
        /// Lowers the time until the next game broadcasting message.
        /// </summary>
        private void AccelerateGameBroadcasting()
        {
            gameBroadcastTimer.Accelerate(TimeSpan.FromSeconds(GAME_BROADCAST_ACCELERATION));

            // A join or leave in a full room also locks or unlocks it, right after
            // ScheduleGameBroadcastIfChanged has brought the timer forward. Without this,
            // the two would add up and send a broadcast for nearly every join or leave.
            TimeSpan untilSpacingAllows = GetTimeUntilBroadcastSpacingAllows();
            if (gameBroadcastTimer.GetTime() < untilSpacingAllows)
                gameBroadcastTimer.SetTime(untilSpacingAllows);

            ScheduleGameBroadcastIfJoinableChanged();
        }

        /// <summary>
        /// Whether other players can join the room: it is not locked and not full.
        /// </summary>
        private bool IsGameJoinable() => !Locked && Players.Count < playerLimit;

        /// <summary>
        /// Brings the next game broadcast forward when the room became joinable or stopped
        /// being joinable since the last broadcast.
        /// </summary>
        /// <remarks>
        /// With only <see cref="GAME_BROADCAST_MIN_SPACING"/>, a freed slot or a full room
        /// reached the game list up to 15 seconds late. One such broadcast per
        /// <see cref="GAME_BROADCAST_MIN_SPACING"/> seconds may go out as soon as
        /// <see cref="GAME_BROADCAST_JOINABLE_CHANGE_SPACING"/> seconds after the last broadcast.
        /// </remarks>
        private void ScheduleGameBroadcastIfJoinableChanged()
        {
            if (!IsHost || !gameBroadcastTimer.Enabled || lastGameBroadcastSummary == null)
                return;

            if (IsGameJoinable() == lastGameBroadcastJoinable)
                return;

            DateTime now = DateTime.UtcNow;

            // Once the early broadcast of this period is used up, the usual spacing applies
            bool earlyBroadcastUsed = (now - lastEarlyGameBroadcastTime).TotalSeconds < GAME_BROADCAST_MIN_SPACING;

            TimeSpan delay = earlyBroadcastUsed
                ? GetTimeUntilBroadcastSpacingAllows()
                : lastGameBroadcastTime + TimeSpan.FromSeconds(GAME_BROADCAST_JOINABLE_CHANGE_SPACING) - now;
            TimeSpan changeDelay = TimeSpan.FromSeconds(GAME_BROADCAST_CHANGE_DELAY);

            if (delay < changeDelay)
                delay = changeDelay;

            if (gameBroadcastTimer.GetTime() > delay)
                gameBroadcastTimer.SetTime(delay);
        }

        /// <summary>
        /// The time until <see cref="GAME_BROADCAST_MIN_SPACING"/> seconds have passed since the
        /// last broadcast, or zero if they have, or if no broadcast has been sent yet for this game.
        /// </summary>
        private TimeSpan GetTimeUntilBroadcastSpacingAllows()
        {
            if (lastGameBroadcastSummary == null)
                return TimeSpan.Zero;

            TimeSpan remaining = lastGameBroadcastTime + TimeSpan.FromSeconds(GAME_BROADCAST_MIN_SPACING) - DateTime.UtcNow;

            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        private string GetGameBroadcastSummary() =>
            string.Join(",", Players.Select(p => p.Name)) + ";" + (Map?.SHA1 ?? string.Empty) + ";" + (GameMode?.Name ?? string.Empty);

        /// <summary>
        /// Brings the next game broadcast forward when the players, map or game mode
        /// changed since the last one.
        /// </summary>
        /// <remarks>
        /// Before, only locking and unlocking did this, so the game list showed the old
        /// player count and map for up to 30 seconds after a change. The broadcast goes out
        /// <see cref="GAME_BROADCAST_CHANGE_DELAY"/> seconds after the change, and never
        /// sooner than <see cref="GAME_BROADCAST_MIN_SPACING"/> seconds after the last one.
        /// </remarks>
        private void ScheduleGameBroadcastIfChanged()
        {
            if (!IsHost || !gameBroadcastTimer.Enabled || lastGameBroadcastSummary == null)
                return;

            if (GetGameBroadcastSummary() == lastGameBroadcastSummary)
                return;

            TimeSpan untilSpacingAllows = GetTimeUntilBroadcastSpacingAllows();
            TimeSpan delay = TimeSpan.FromSeconds(GAME_BROADCAST_CHANGE_DELAY);

            if (untilSpacingAllows > delay)
                delay = untilSpacingAllows;

            if (gameBroadcastTimer.GetTime() > delay)
                gameBroadcastTimer.SetTime(delay);
        }

        private void BroadcastGame()
        {
            Channel broadcastChannel = connectionManager.FindChannel(gameCollection.GetGameBroadcastingChannelNameFromIdentifier(localGame));

            if (broadcastChannel == null)
                return;

            if (ProgramConstants.IsInGame && broadcastChannel.Users.Count > 500)
                return;

            StringBuilder sb = new StringBuilder("GAME ");
            sb.Append(ProgramConstants.CNCNET_PROTOCOL_REVISION);
            sb.Append(";");
            sb.Append(ProgramConstants.GAME_VERSION);
            sb.Append(";");
            sb.Append(playerLimit);
            sb.Append(";");
            sb.Append(channel.ChannelName);
            sb.Append(";");
            sb.Append(gameRoomName);
            sb.Append(";");
            if (Locked)
                sb.Append("1");
            else
                sb.Append("0");
            sb.Append(Convert.ToInt32(isCustomPassword));
            sb.Append(Convert.ToInt32(closed));
            sb.Append("0"); // IsLoadedGame
            sb.Append("0"); // IsLadder
            sb.Append(";");
            foreach (PlayerInfo pInfo in Players)
            {
                sb.Append(pInfo.Name);
                sb.Append(",");
            }

            sb.Remove(sb.Length - 1, 1);
            sb.Append(";");
            sb.Append(Map?.UntranslatedName ?? string.Empty);
            sb.Append(";");
            sb.Append(GameMode?.UntranslatedUIName ?? string.Empty);
            sb.Append(";");
            if (_tunnelMode == TunnelMode.V3Dynamic)
                sb.Append("[DYN]");
            else
                sb.Append(tunnelHandler.CurrentTunnel != null
                    ? tunnelHandler.CurrentTunnel.Address + ":" + tunnelHandler.CurrentTunnel.Port
                    : "0.0.0.0:0");
            sb.Append(";");
            sb.Append(0); // LoadedGameId
            sb.Append(";");
            sb.Append(skillLevel); // SkillLevel
            sb.Append(";");
            sb.Append(Map?.SHA1);

            string gameOptionValues = GetPackedGameOptionValuesString();
            sb.Append(";");
            sb.Append(gameOptionValues);
            sb.Append(";");
            sb.Append(ddDifficulty?.SelectedIndex ?? -1);

            // A queued periodic broadcast is replaced by the next one instead of piling up.
            // The final "closed" broadcast must never be replaced, for example by the next
            // room's broadcast, or the closed room would stay in everyone's game list.
            QueuedMessageType broadcastType = closed ? QueuedMessageType.SYSTEM_MESSAGE : QueuedMessageType.GAME_BROADCASTING_MESSAGE;
            broadcastChannel.SendCTCPMessage(sb.ToString(), broadcastType, 20);

            DateTime now = DateTime.UtcNow;

            if (lastGameBroadcastSummary != null && (now - lastGameBroadcastTime).TotalSeconds < GAME_BROADCAST_MIN_SPACING)
                lastEarlyGameBroadcastTime = now;

            lastGameBroadcastSummary = GetGameBroadcastSummary();
            lastGameBroadcastTime = now;
            lastGameBroadcastJoinable = IsGameJoinable();
        }


        #endregion

        public override string GetSwitchName() => "Game Lobby".L10N("Client:Main:GameLobby");
    }
}
