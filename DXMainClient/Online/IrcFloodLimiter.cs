#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace DTAClient.Online
{
    /// <summary>
    /// Decides when the client may send its next IRC line without being
    /// throttled or disconnected by the server's flood protection.
    /// </summary>
    /// <remarks>
    /// <para>
    /// CnCNet's IRC network (GameSurge) runs ircu. ircu keeps a per-client
    /// timer. Every line the client sends moves that timer forward by a
    /// penalty of 2 seconds plus 1 second for every 120 bytes in the line.
    /// The timer never falls behind the current time. The server processes
    /// a line straight away while the timer is less than 10 seconds ahead of
    /// the current time. Past that, it leaves the line in its receive queue
    /// and comes back to it later. If too many bytes pile up in that queue
    /// the client is disconnected with "Excess Flood".
    /// </para>
    /// <para>
    /// This class keeps its own copy of that timer, so the client can send
    /// a short burst of lines at once and then settle at the rate the server
    /// accepts, instead of waiting a fixed time after every line. It only
    /// allows a send while its copy of the timer is less than
    /// <see cref="WindowMs"/> ahead. The default window of 8 seconds leaves a
    /// 2 second safety margin below ircu's 10 seconds, which covers clock
    /// rounding on the server and lines that arrive bunched together because
    /// of network jitter.
    /// </para>
    /// <para>
    /// The timer alone is not enough. ircu checks the size of its receive
    /// queue as soon as data arrives, before it processes any of it, and
    /// disconnects the client if more than 1024 bytes (ircu's default
    /// CLIENT_FLOOD) are waiting. Lines written back to back can reach the
    /// server in a single read, so this class also limits how many bytes are
    /// sent within <see cref="BURST_BYTES_WINDOW_MS"/> to
    /// <see cref="BurstBytes"/>.
    /// </para>
    /// <para>
    /// Every line written to the socket must be passed to
    /// <see cref="RecordSentLine"/>, including lines that skip the send queue
    /// (PING, PONG, MODE, JOIN and so on), because the server counts them all.
    /// </para>
    /// <para>This class is thread-safe.</para>
    /// </remarks>
    public sealed class IrcFloodLimiter
    {
        /// <summary>
        /// The default window, in milliseconds. ircu uses 10 seconds; this
        /// keeps a 2 second safety margin.
        /// </summary>
        public const int DEFAULT_WINDOW_MS = 8000;

        /// <summary>
        /// The default penalty for every line, in milliseconds. Matches ircu.
        /// </summary>
        public const int DEFAULT_BASE_PENALTY_MS = 2000;

        /// <summary>
        /// The default number of bytes in a line that add one extra second of
        /// penalty. Matches ircu.
        /// </summary>
        public const int DEFAULT_BYTES_PER_EXTRA_SECOND = 120;

        /// <summary>
        /// The default number of bytes that may be sent within
        /// <see cref="BURST_BYTES_WINDOW_MS"/>. ircu disconnects a client with
        /// more than 1024 unprocessed bytes; this keeps a 25% margin.
        /// </summary>
        public const int DEFAULT_BURST_BYTES = 768;

        /// <summary>
        /// The time span, in milliseconds, over which <see cref="BurstBytes"/>
        /// is counted. Lines sent further apart than this are very unlikely to
        /// reach the server in the same read.
        /// </summary>
        public const int BURST_BYTES_WINDOW_MS = 1000;

        private readonly object locker = new();
        private readonly Func<long> getTimeMs;

        /// <summary>
        /// Our estimate of the server's flood timer, in the units of
        /// <see cref="getTimeMs"/>.
        /// </summary>
        private long serverTimerMs;

        /// <summary>
        /// Lines sent within the last <see cref="BURST_BYTES_WINDOW_MS"/>:
        /// when each was sent and how many bytes it had.
        /// </summary>
        private readonly Queue<(long TimeMs, int ByteCount)> recentLines = new();
        private int recentByteCount;

        /// <summary>
        /// Creates a new flood limiter.
        /// </summary>
        /// <param name="windowMs">How far ahead of the current time the
        /// estimated server timer may be before sending is paused. With 0, a
        /// line is only sent once the timer has caught up with the current
        /// time, which gives no burst at all.</param>
        /// <param name="basePenaltyMs">The penalty added for every line.</param>
        /// <param name="bytesPerExtraSecond">Every full multiple of this many
        /// bytes in a line adds one extra second of penalty. Zero or less
        /// disables the length-based penalty.</param>
        /// <param name="burstBytes">How many bytes may be sent within
        /// <see cref="BURST_BYTES_WINDOW_MS"/>. Zero or less disables this check.</param>
        /// <param name="getTimeMs">A monotonic clock in milliseconds. Defaults
        /// to <see cref="Stopwatch"/>. Tests can pass a fake clock.</param>
        public IrcFloodLimiter(int windowMs, int basePenaltyMs, int bytesPerExtraSecond, int burstBytes, Func<long>? getTimeMs = null)
        {
            if (windowMs < 0)
                throw new ArgumentOutOfRangeException(nameof(windowMs));

            if (basePenaltyMs < 0)
                throw new ArgumentOutOfRangeException(nameof(basePenaltyMs));

            WindowMs = windowMs;
            BasePenaltyMs = basePenaltyMs;
            BytesPerExtraSecond = bytesPerExtraSecond;
            BurstBytes = burstBytes;
            this.getTimeMs = getTimeMs ?? GetStopwatchTimeMs;
            serverTimerMs = this.getTimeMs();
        }

        /// <summary>
        /// How far ahead of the current time the estimated server timer may be
        /// before sending is paused, in milliseconds.
        /// </summary>
        public int WindowMs { get; }

        /// <summary>
        /// The penalty added for every line, in milliseconds.
        /// </summary>
        public int BasePenaltyMs { get; }

        /// <summary>
        /// Every full multiple of this many bytes in a line adds one extra
        /// second of penalty. Zero or less disables the length-based penalty.
        /// </summary>
        public int BytesPerExtraSecond { get; }

        /// <summary>
        /// How many bytes may be sent within <see cref="BURST_BYTES_WINDOW_MS"/>.
        /// Zero or less disables this check.
        /// </summary>
        public int BurstBytes { get; }

        /// <summary>
        /// Returns how long the caller should wait before sending the next
        /// line. <see cref="TimeSpan.Zero"/> means the line can be sent now.
        /// </summary>
        /// <param name="byteCount">The size of the line in bytes, including
        /// the trailing CR LF.</param>
        public TimeSpan GetDelayBeforeNextSend(int byteCount)
        {
            lock (locker)
            {
                long now = getTimeMs();
                long aheadMs = Math.Max(serverTimerMs, now) - now;
                long timerDelayMs = 0;

                // A timer that has caught up with the current time always allows a line,
                // so that a window of 0 still lets lines through one at a time.
                if (aheadMs > 0 && aheadMs >= WindowMs)
                    timerDelayMs = aheadMs - WindowMs + 1;

                long bytesDelayMs = GetBurstBytesDelayMs(now, byteCount);
                long delayMs = Math.Max(timerDelayMs, bytesDelayMs);

                return delayMs > 0 ? TimeSpan.FromMilliseconds(delayMs) : TimeSpan.Zero;
            }
        }

        /// <summary>
        /// Returns how long to wait until sending a line of the given size keeps
        /// the bytes sent within <see cref="BURST_BYTES_WINDOW_MS"/> at or below
        /// <see cref="BurstBytes"/>. Must be called while holding the lock.
        /// </summary>
        private long GetBurstBytesDelayMs(long now, int byteCount)
        {
            if (BurstBytes <= 0)
                return 0;

            ForgetOldLines(now);

            long delayMs = 0;
            int bytesInWindow = recentByteCount;

            // Wait for the oldest lines to leave the window until the new line fits.
            // A line is always allowed once the window is empty, even if it is larger
            // than the budget on its own.
            foreach ((long timeMs, int lineByteCount) in recentLines)
            {
                if (bytesInWindow + byteCount <= BurstBytes)
                    break;

                bytesInWindow -= lineByteCount;
                delayMs = timeMs + BURST_BYTES_WINDOW_MS - now;
            }

            return delayMs;
        }

        /// <summary>
        /// Removes lines that were sent more than <see cref="BURST_BYTES_WINDOW_MS"/>
        /// ago. Must be called while holding the lock.
        /// </summary>
        private void ForgetOldLines(long now)
        {
            while (recentLines.Count > 0 && recentLines.Peek().TimeMs + BURST_BYTES_WINDOW_MS <= now)
                recentByteCount -= recentLines.Dequeue().ByteCount;
        }

        /// <summary>
        /// Records that a line was written to the socket.
        /// </summary>
        /// <param name="byteCount">The size of the line in bytes, including
        /// the trailing CR LF.</param>
        public void RecordSentLine(int byteCount)
        {
            lock (locker)
            {
                long now = getTimeMs();
                serverTimerMs = Math.Max(serverTimerMs, now) + GetPenaltyMs(byteCount);

                ForgetOldLines(now);
                recentLines.Enqueue((now, byteCount));
                recentByteCount += byteCount;
            }
        }

        /// <summary>
        /// Resets the estimate, for example after connecting to a new server.
        /// </summary>
        public void Reset()
        {
            lock (locker)
            {
                serverTimerMs = getTimeMs();
                recentLines.Clear();
                recentByteCount = 0;
            }
        }

        /// <summary>
        /// Returns the penalty the server adds for a line of the given size,
        /// in milliseconds.
        /// </summary>
        /// <param name="byteCount">The size of the line in bytes.</param>
        public long GetPenaltyMs(int byteCount)
        {
            long penaltyMs = BasePenaltyMs;

            if (BytesPerExtraSecond > 0 && byteCount > 0)
                penaltyMs += byteCount / BytesPerExtraSecond * 1000L;

            return penaltyMs;
        }

        /// <summary>
        /// A monotonic clock shared by all limiters. Unlike
        /// <see cref="DateTime.Now"/>, it does not jump when the system clock
        /// changes, and unlike <see cref="Environment.TickCount"/>, it does
        /// not wrap around. It also works on .NET Framework.
        /// </summary>
        private static readonly Stopwatch clock = Stopwatch.StartNew();

        private static long GetStopwatchTimeMs() => clock.ElapsedMilliseconds;
    }
}
