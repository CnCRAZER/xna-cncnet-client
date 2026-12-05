namespace DTAClient.Online
{
    /// <summary>
    /// The type of a CnCNet IRC network message.
    /// </summary>
    public enum QueuedMessageType
    {
        UNDEFINED,
        CHAT_MESSAGE,
        SYSTEM_MESSAGE,
        GAME_SETTINGS_MESSAGE,
        GAME_PLAYERS_MESSAGE,
        GAME_PLAYERS_READY_STATUS_MESSAGE,
        GAME_LOCKED_MESSAGE,
        GAME_GET_READY_MESSAGE,
        GAME_NOTIFICATION_MESSAGE,
        GAME_HOSTING_MESSAGE,
        GAME_CHEATER_MESSAGE,
        GAME_BROADCASTING_MESSAGE,
        WHOIS_MESSAGE,
        INSTANT_MESSAGE,
        GAME_PLAYERS_EXTRA_MESSAGE,
        GAME_NEGOTIATION_MESSAGE,

        /// <summary>
        /// The host's lobby settings (GSETTINGS: room name, player limit, skill level,
        /// password). Kept apart from GAME_SETTINGS_MESSAGE, so that a queued GSETTINGS
        /// and a queued game options message (GO) can no longer replace each other.
        /// </summary>
        GAME_LOBBY_SETTINGS_MESSAGE,

        /// <summary>
        /// A player's tunnel ping report (TNLPNG). A queued report is replaced by a newer one.
        /// </summary>
        TUNNEL_PING_MESSAGE,

        /// <summary>
        /// The host's "map is uploaded, download it" notice (MAPOK). A queued notice is
        /// replaced by a newer one, so several players asking for the same map at once
        /// get one notice instead of one each.
        /// </summary>
        MAP_SHARING_DOWNLOAD_MESSAGE,

        /// <summary>
        /// The host's compact room state message (XRS), which carries the game options,
        /// player options and extra player options in one line. A queued one is replaced
        /// by a newer one.
        /// </summary>
        GAME_ROOM_STATE_MESSAGE,
    }
}
