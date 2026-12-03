#nullable enable
namespace DTAClient.Online
{
    /// <summary>
    /// Send-queue priorities for IRC messages. The send queue sends higher
    /// values first; messages with the same priority keep their order.
    /// </summary>
    /// <remarks>
    /// Only some call sites use these names. Values used elsewhere, from highest
    /// to lowest, are: channel MODE and TOPIC when hosting (50), RETURN and the
    /// game-list broadcast (20), game options GO, player options PO and PEO and
    /// GSETTINGS (11), file hashes, tunnel changes and negotiation reports (10),
    /// JOIN, PART, WHO and map sharing (9), and game notifications such as
    /// GETREADY (0).
    /// </remarks>
    public static class QueuedMessagePriority
    {
        /// <summary>
        /// The message that tells every player to launch the game (STARTV2, STARTV3).
        /// Must stay below the lobby updates (11): players launch with their own copy
        /// of the game options, so any queued GO or PO has to reach them first.
        /// </summary>
        /// <remarks>
        /// The "game started" notice (STRTD) stays at 20, the same as RETURN, so the
        /// two can never swap places; a swap would leave a player marked as in game.
        /// </remarks>
        public const int GAME_START = 10;

        /// <summary>
        /// Lines a person typed: channel chat, private messages, dice rolls and
        /// game invites. They are short and rare, so sending them just ahead of
        /// lobby updates (11) costs the lobby almost nothing, while chat no longer
        /// waits behind every queued update.
        /// </summary>
        public const int USER_CHAT = 12;

        /// <summary>
        /// A player's own requests to the host: ready state (R) and side, color,
        /// team or start changes (OR). Same level as the host's lobby updates.
        /// </summary>
        public const int PLAYER_REQUEST = 11;

        /// <summary>
        /// Tunnel ping reports, which nobody is waiting for. A pending report is
        /// replaced by the next one, so waiting costs nothing.
        /// </summary>
        public const int BACKGROUND = 1;
    }
}
