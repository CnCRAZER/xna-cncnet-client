using ClientCore;
using ClientCore.Extensions;
using Rampastring.Tools;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DTAClient.Online
{
    /// <summary>
    /// The CnCNet connection handler.
    /// </summary>
    public class Connection
    {
        private const int MAX_RECONNECT_COUNT = 8;
        private const int MAX_ERROR_COUNT = 30;
        private const int RECONNECT_WAIT_DELAY = 4000;

        /// <summary>
        /// How many reconnect attempts in a row use the short <see cref="RECONNECT_WAIT_DELAY"/>.
        /// ircu, which GameSurge runs, refuses the fourth connection from one address that
        /// follows the previous one within 40 seconds ("throttled"), and every refused
        /// attempt starts the 40 seconds again. The first connection and two quick
        /// reconnects stay below that.
        /// </summary>
        private const int FAST_RECONNECT_COUNT = 2;

        /// <summary>
        /// The wait before later reconnect attempts, in milliseconds. Longer than the
        /// 40 seconds after which the server forgets the earlier connections.
        /// </summary>
        private const int SLOW_RECONNECT_WAIT_DELAY = 45000;

        /// <summary>
        /// The longest random extra wait added to every reconnect delay, in milliseconds,
        /// so that clients that lost the connection together do not all return at once.
        /// </summary>
        private const int RECONNECT_WAIT_JITTER = 3000;
        private const int ID_LENGTH = 9;
        private const int MAXIMUM_LATENCY = 400;
        private const int BYTE_ARRAY_MSG_LEN = 1024;

        public Connection(IConnectionManager connectionManager, Random random)
        {
            this.connectionManager = connectionManager;
            this.Rng = random;
        }

        IConnectionManager connectionManager;

        public Random Rng;

        /// <summary>
        /// Set while the current connection comes from an automatic reconnect. Joins and parts of
        /// persistent channels then wait a random time (see <see cref="Channel.Join"/>).
        /// </summary>
        /// <remarks>
        /// After a server split or outage every client reconnects at the same moment, and the
        /// random wait keeps them from all joining the lobby channels in the same second.
        /// A player who logs in or switches channels themselves is on their own, so there is
        /// nothing to spread out, and waiting up to 10 seconds only keeps the lobby empty.
        /// </remarks>
        public bool SpreadChannelJoins { get; set; }

        private static IList<Server> _servers = null;
        /// <summary>
        /// The list of CnCNet / GameSurge IRC servers to connect to.
        /// </summary>
        private static IList<Server> Servers
        {
            get
            {
                if (_servers is not null)
                    return _servers;

                IEnumerable<string> serversList;
                if (ClientConfiguration.Instance.IRCServers.Count > 0)
                    serversList = ClientConfiguration.Instance.IRCServers;
                else
                {
                    // fallback to the hardcoded servers list
                    serversList = [
                        "irc.gamesurge.net|GameSurge|6667,6660,6666,6668,6669",
                    ];
                }

                _servers = serversList.Select(Server.Deserialize).ToList();
                return _servers;
            }
        }

        bool _isConnected = false;
        public bool IsConnected
        {
            get { return _isConnected; }
        }

        bool _attemptingConnection = false;
        public bool AttemptingConnection
        {
            get { return _attemptingConnection; }
        }

        /// <summary>
        /// The longest time the send thread waits before checking the queue and
        /// the connection state again, in milliseconds.
        /// </summary>
        private const int SEND_QUEUE_MAX_WAIT_MS = 250;

        private List<QueuedMessage> MessageQueue = new List<QueuedMessage>();
        private TimeSpan MessageQueueDelay;

        /// <summary>
        /// Paces outgoing lines to match the server's flood control.
        /// Null when the legacy fixed <see cref="MessageQueueDelay"/> is used instead.
        /// </summary>
        private IrcFloodLimiter floodLimiter;

        /// <summary>
        /// Wakes the send thread when a message is queued, so it does not have to poll.
        /// </summary>
        private readonly AutoResetEvent sendQueueSignal = new AutoResetEvent(false);

        /// <summary>
        /// Serializes writes to the socket. Lines are written by the send thread,
        /// by callers of INSTANT_MESSAGE, and by the auto-ping timer.
        /// </summary>
        private readonly object sendLocker = new object();

        private NetworkStream serverStream;
        private TcpClient tcpClient;

        volatile int reconnectCount = 0;

        private volatile bool connectionCut = false;
        private volatile bool welcomeMessageReceived = false;

        /// <summary>
        /// Set when the server refused the connection because this address connected
        /// too often within a short time.
        /// </summary>
        private volatile bool throttledByServer = false;

        /// <summary>
        /// Whether the lines that are left out of the log by default are logged as well.
        /// Read from the user's settings on every connect.
        /// </summary>
        private volatile bool detailedLogging = false;
        private volatile bool sendQueueExited = false;
        bool _disconnect = false;
        private bool disconnect
        {
            get
            {
                lock (locker)
                    return _disconnect;
            }
            set
            {
                lock (locker)
                    _disconnect = value;
            }
        }

        private string overMessage;

        private readonly Encoding encoding = Encoding.UTF8;

        /// <summary>
        /// A list of server IPs that have dropped our connection.
        /// The client skips these servers when attempting to re-connect, to
        /// prevent a server that first accepts a connection and then drops it
        /// right afterwards from preventing online play.
        /// </summary>
        private readonly List<string> failedServerIPs = new List<string>();
        private volatile string currentConnectedServerIP;

        private static readonly object locker = new object();
        private static readonly object messageQueueLocker = new object();

        private static bool idSet = false;
        private static string systemId;
        private static readonly object idLocker = new object();

        public static void SetId(string id)
        {
            lock (idLocker)
            {
                int maxLength = ID_LENGTH - (ClientConfiguration.Instance.LocalGame.Length + 1);
                systemId = Utilities.CalculateSHA1ForString(id).Substring(0, maxLength);
                idSet = true;
            }
        }

        public static bool IsIdSet()
        {
            lock (idLocker)
            {
                return idSet;
            }
        }

        /// <summary>
        /// Attempts to connect to CnCNet without blocking the calling thread.
        /// </summary>
        public void ConnectAsync()
        {
            if (_isConnected)
                throw new InvalidOperationException("The client is already connected!");

            if (_attemptingConnection)
                return; // Maybe we should throw in this case as well?

            welcomeMessageReceived = false;
            throttledByServer = false;
            connectionCut = false;
            _attemptingConnection = true;
            disconnect = false;

            detailedLogging = ProgramConstants.LOG_LEVEL > 1 || UserINISettings.Instance.DetailedIRCLogging;

            MessageQueueDelay = TimeSpan.FromMilliseconds(ClientConfiguration.Instance.SendSleep);

            if (ClientConfiguration.Instance.UseIRCFloodLimiter)
            {
                floodLimiter = new IrcFloodLimiter(
                    ClientConfiguration.Instance.IRCFloodWindowMs,
                    ClientConfiguration.Instance.IRCFloodPenaltyMs,
                    ClientConfiguration.Instance.IRCFloodBytesPerExtraSecond,
                    ClientConfiguration.Instance.IRCFloodBurstBytes);
            }
            else
            {
                floodLimiter = null;
            }

            Thread connection = new Thread(ConnectToServer);
            connection.Start();
        }

        /// <summary>
        /// Attempts to connect to CnCNet.
        /// </summary>
        private void ConnectToServer()
        {
            IList<Server> sortedServerList = GetServerListSortedByLatency();

            foreach (Server server in sortedServerList)
            {
                try
                {
                    for (int i = 0; i < server.Ports.Length; i++)
                    {
                        connectionManager.OnAttemptedServerChanged(server.Name);

                        TcpClient client = new TcpClient(AddressFamily.InterNetwork);
                        var result = client.BeginConnect(server.Host, server.Ports[i], null, null);
                        result.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(3), false);

                        Logger.Log("Attempting connection to " + server.Host + ":" + server.Ports[i]);

                        if (!client.Connected)
                        {
                            Logger.Log("Connecting to " + server.Host + " port " + server.Ports[i] + " timed out!");
                            continue; // Start all over again, using the next port
                        }

                        Logger.Log("Succesfully connected to " + server.Host + " on port " + server.Ports[i]);
                        client.EndConnect(result);

                        // Set up the stream before the send thread starts. Otherwise
                        // the send thread can take a message off the queue while
                        // serverStream is still null, and SendMessage drops it.
                        tcpClient = client;
                        serverStream = tcpClient.GetStream();
                        serverStream.ReadTimeout = 1000;

                        // The server starts a fresh flood timer for every new connection.
                        floodLimiter?.Reset();

                        _isConnected = true;
                        _attemptingConnection = false;

                        connectionManager.OnConnected();

                        // Reset before starting the thread, so that after a reconnect
                        // HandleComm waits for this thread rather than seeing the
                        // previous thread's "exited" flag.
                        sendQueueExited = false;

                        Thread sendQueueHandler = new Thread(RunSendQueue);
                        sendQueueHandler.IsBackground = true;
                        sendQueueHandler.Start();

                        currentConnectedServerIP = server.Host;
                        HandleComm();
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log("Unable to connect to the server. " + ex.ToString());
                }
            }

            Logger.Log("Connecting to CnCNet failed!");
            // Clear the failed server list in case connecting to all servers has failed
            failedServerIPs.Clear();
            _attemptingConnection = false;
            connectionManager.OnConnectAttemptFailed();
        }

        private void HandleComm()
        {
            int errorTimes = 0;
            byte[] message = new byte[BYTE_ARRAY_MSG_LEN];
            // A socket read can end in the middle of a multi-byte UTF-8 character.
            // Unlike Encoding.GetString, which turns each half into U+FFFD, this decoder
            // keeps the incomplete bytes and finishes the character on the next read.
            Decoder decoder = encoding.GetDecoder();

            Register();

            Timer timer = new Timer(AutoPing, null, 30000, 120000);

            connectionCut = true;

            while (true)
            {
                if (connectionManager.GetDisconnectStatus())
                {
                    connectionManager.OnDisconnected();
                    connectionCut = false; // This disconnect is intentional
                    break;
                }

                int bytesRead = 0;

                try
                {
                    bytesRead = serverStream.Read(message, 0, BYTE_ARRAY_MSG_LEN);
                }
                catch (IOException ex)
                {
                    errorTimes++;

                    if (errorTimes > MAX_ERROR_COUNT)
                    {
                        const string errorMessage = "Disconnected from CnCNet after not receiving a packet for too long.";
                        Logger.Log(errorMessage + Environment.NewLine + "Message: " + ex.ToString());
                        failedServerIPs.Add(currentConnectedServerIP);
                        connectionManager.OnConnectionLost(errorMessage.L10N("Client:Main:ClientDisconnectedAfterRetries"));
                        break;
                    }

                    continue;
                }
                catch (Exception ex)
                {
                    const string errorMessage = "Disconnected from CnCNet due to an internal error.";
                    Logger.Log(errorMessage + Environment.NewLine + "Message: " + ex.ToString());
                    failedServerIPs.Add(currentConnectedServerIP);
                    connectionManager.OnConnectionLost(errorMessage.L10N("Client:Main:ClientDisconnectedAfterException"));
                    break;
                }

                if (bytesRead == 0)
                {
                    errorTimes++;

                    if (errorTimes > MAX_ERROR_COUNT)
                    {
                        Logger.Log("Disconnected from CnCNet.");
                        failedServerIPs.Add(currentConnectedServerIP);
                        connectionManager.OnConnectionLost("Server disconnected.".L10N("Client:Main:ServerDisconnected"));
                        break;
                    }

                    continue;
                }

                errorTimes = 0;

                // A message has been succesfully received
                char[] chars = new char[decoder.GetCharCount(message, 0, bytesRead)];
                int charCount = decoder.GetChars(message, 0, bytesRead, chars, 0);
                string msg = new string(chars, 0, charCount);

                // Each line is logged again below as "RMP:" once it is parsed. Logging the raw
                // chunk as well doubles the file writes on this thread, which delay every line
                // behind it, so the raw form is only logged when detailed logging is on.
                if (detailedLogging)
                    Logger.Log("Message received: " + msg);

                try
                {
                    HandleMessage(msg);
                }
                catch (Exception ex)
                {
                    Logger.Log("Failed to handle IRC message: " + ex.ToString());
                }

                timer.Change(30000, 30000);
            }

            timer.Change(Timeout.Infinite, Timeout.Infinite);
            timer.Dispose();

            _isConnected = false;
            disconnect = false;

            // Let the send thread notice the disconnect without waiting for its timeout
            sendQueueSignal.Set();

            if (connectionCut)
            {
                while (!sendQueueExited)
                    Thread.Sleep(100);

                reconnectCount++;

                if (reconnectCount > MAX_RECONNECT_COUNT)
                {
                    Logger.Log("Reconnect attempt count exceeded!");
                    return;
                }

                int reconnectDelay = GetReconnectDelay();
                Logger.Log("Waiting " + reconnectDelay + " ms before reconnect attempt " + reconnectCount + ".");

                // Sleep in short steps so that a manual reconnect ends the wait
                for (int waited = 0; waited < reconnectDelay && !IsConnected && !AttemptingConnection; waited += 250)
                    Thread.Sleep(250);

                if (IsConnected || AttemptingConnection)
                {
                    Logger.Log("Cancelling reconnection attempt because the user has attempted to reconnect manually.");
                    return;
                }

                Logger.Log("Attempting to reconnect to CnCNet.");
                connectionManager.OnReconnectAttempt();
            }
        }

        /// <summary>
        /// Returns how long to wait, in milliseconds, before the next reconnect attempt.
        /// </summary>
        private int GetReconnectDelay()
        {
            bool fast = reconnectCount <= FAST_RECONNECT_COUNT && !throttledByServer;
            int delay = fast ? RECONNECT_WAIT_DELAY : SLOW_RECONNECT_WAIT_DELAY;

            return delay + Rng.Next(0, RECONNECT_WAIT_JITTER);
        }

        /// <summary>
        /// Get all IP addresses of Lobby servers by resolving the hostname and test the latency to the servers.
        /// The maximum latency is defined in <c>MAXIMUM_LATENCY</c>, see <see cref="Connection.MAXIMUM_LATENCY"/>.
        /// Servers that did not respond to ICMP messages in time will be placed at the end of the list.
        /// </summary>
        /// <returns>A list of Lobby servers sorted by latency.</returns>
        private IList<Server> GetServerListSortedByLatency()
        {
            // Resolve the hostnames.
            ICollection<Task<IEnumerable<Tuple<IPAddress, string, int[]>>>>
                dnsTasks = new List<Task<IEnumerable<Tuple<IPAddress, string, int[]>>>>(Servers.Count);

            foreach (Server server in Servers)
            {
                string serverHostnameOrIPAddress = server.Host;
                string serverName = server.Name;
                int[] serverPorts = server.Ports;

                Task<IEnumerable<Tuple<IPAddress, string, int[]>>> dnsTask = new Task<IEnumerable<Tuple<IPAddress, string, int[]>>>(() =>
                {
                    Logger.Log($"Attempting to DNS resolve {serverName} ({serverHostnameOrIPAddress}).");
                    ICollection<Tuple<IPAddress, string, int[]>> _serverInfos = new List<Tuple<IPAddress, string, int[]>>();

                    try
                    {
                        // If hostNameOrAddress is an IP address, this address is returned without querying the DNS server.
                        IEnumerable<IPAddress> serverIPAddresses = Dns.GetHostAddresses(serverHostnameOrIPAddress)
                                                                      .Where(IPAddress => IPAddress.AddressFamily == AddressFamily.InterNetwork);

                        Logger.Log($"DNS resolved {serverName} ({serverHostnameOrIPAddress}): " +
                            $"{string.Join(", ", serverIPAddresses.Select(item => item.ToString()))}");

                        // Store each IPAddress in a different tuple.
                        foreach (IPAddress serverIPAddress in serverIPAddresses)
                        {
                            _serverInfos.Add(new Tuple<IPAddress, string, int[]>(serverIPAddress, serverName, serverPorts));
                        }
                    }
                    catch (SocketException ex)
                    {
                        Logger.Log($"Caught an exception when DNS resolving {serverName} ({serverHostnameOrIPAddress}) Lobby server: {ex.ToString()}");
                    }

                    return _serverInfos;
                });

                dnsTask.Start();
                dnsTasks.Add(dnsTask);
            }

            Task.WaitAll(dnsTasks.ToArray());

            // Group the tuples by IPAddress to merge duplicate servers.
            IEnumerable<IGrouping<IPAddress, Tuple<string, int[]>>>
                serverInfosGroupedByIPAddress = dnsTasks.SelectMany(dnsTask => dnsTask.Result)      // Tuple<IPAddress, serverName, serverPorts>
                                                        .GroupBy(
                                                            serverInfo => serverInfo.Item1,         // IPAddress
                                                            serverInfo => new Tuple<string, int[]>(
                                                                serverInfo.Item2,                   // serverName
                                                                serverInfo.Item3                    // serverPorts
                                                            )
                                                        );

            // Process each group:
            //   1. Get IPAddress.
            //   2. Concatenate serverNames.
            //   3. Remove duplicate ports.
            //   4. Construct and return a tuple that contains the IPAddress, concatenated serverNames and unique ports.
            IEnumerable<Tuple<IPAddress, string, int[]>> serverInfos = serverInfosGroupedByIPAddress.Select(serverInfoGroup =>
            {
                IPAddress ipAddress = serverInfoGroup.Key;
                string serverNames = string.Join(", ", serverInfoGroup.Select(serverInfo => serverInfo.Item1));
                int[] serverPorts = serverInfoGroup.SelectMany(serverInfo => serverInfo.Item2).Distinct().ToArray();

                return new Tuple<IPAddress, string, int[]>(ipAddress, serverNames, serverPorts);
            });

            // Do logging.
            foreach (Tuple<IPAddress, string, int[]> serverInfo in serverInfos)
            {
                string serverIPAddress = serverInfo.Item1.ToString();
                string serverNames = string.Join(", ", serverInfo.Item2.ToString());
                string serverPorts = string.Join(", ", serverInfo.Item3.Select(port => port.ToString()));

                Logger.Log($"Got a Lobby server. IP: {serverIPAddress}; Name: {serverNames}; Ports: {serverPorts}.");
            }

            Logger.Log($"The number of Lobby servers is {serverInfos.Count()}.");

            // Test the latency.
            ICollection<Task<Tuple<Server, long>>> pingTasks = new List<Task<Tuple<Server, long>>>(serverInfos.Count());

            foreach (Tuple<IPAddress, string, int[]> serverInfo in serverInfos)
            {
                IPAddress serverIPAddress = serverInfo.Item1;
                string serverNames = serverInfo.Item2;
                int[] serverPorts = serverInfo.Item3;

                if (failedServerIPs.Contains(serverIPAddress.ToString()))
                {
                    Logger.Log($"Skipped a failed server {serverNames} ({serverIPAddress}).");
                    continue;
                }

                Task<Tuple<Server, long>> pingTask = new Task<Tuple<Server, long>>(() =>
                {
                    Logger.Log($"Attempting to ping {serverNames} ({serverIPAddress}).");
                    Server server = new Server(serverIPAddress.ToString(), serverNames, serverPorts);

                    using (Ping ping = new Ping())
                    {
                        try
                        {
                            PingReply pingReply = ping.Send(serverIPAddress, MAXIMUM_LATENCY);

                            if (pingReply.Status == IPStatus.Success)
                            {
                                long pingInMs = pingReply.RoundtripTime;
                                Logger.Log($"The latency in milliseconds to the server {serverNames} ({serverIPAddress}): {pingInMs}.");

                                return new Tuple<Server, long>(server, pingInMs);
                            }
                            else
                            {
                                Logger.Log($"Failed to ping the server {serverNames} ({serverIPAddress}): " +
                                    $"{Enum.GetName(typeof(IPStatus), pingReply.Status)}.");

                                return new Tuple<Server, long>(server, long.MaxValue);
                            }
                        }
                        catch (PingException ex)
                        {
                            Logger.Log($"Caught an exception when pinging {serverNames} ({serverIPAddress}) Lobby server: {ex.ToString()}");

                            return new Tuple<Server, long>(server, long.MaxValue);
                        }
                        // Not only PingException: Wine Mono throws a bare SocketException when raw ICMP sockets are not permitted.
                        catch (Exception ex)
                        {
                            Logger.Log($"Caught an exception when pinging {serverNames} ({serverIPAddress}) Lobby server: {ex.ToString()}");

                            return new Tuple<Server, long>(server, long.MaxValue);
                        }
                    }
                });

                pingTask.Start();
                pingTasks.Add(pingTask);
            }

            Task.WaitAll(pingTasks.ToArray());

            // Sort the servers by latency.
            IOrderedEnumerable<Tuple<Server, long>>
                sortedServerAndLatencyResults = pingTasks.Select(task => task.Result)              // Tuple<Server, Latency>
                                                         .OrderBy(taskResult => taskResult.Item2); // Latency

            // Do logging.
            foreach (Tuple<Server, long> serverAndLatencyResult in sortedServerAndLatencyResults)
            {
                string serverIPAddress = serverAndLatencyResult.Item1.Host;
                long serverLatencyValue = serverAndLatencyResult.Item2;
                string serverLatencyString = serverLatencyValue <= MAXIMUM_LATENCY ? serverLatencyValue.ToString() : "DNF";

                Logger.Log($"Lobby server IP: {serverIPAddress}, latency: {serverLatencyString}.");
            }

            {
                int candidateCount = sortedServerAndLatencyResults.Count();
                int closerCount = sortedServerAndLatencyResults.Count(
                    serverAndLatencyResult => serverAndLatencyResult.Item2 <= MAXIMUM_LATENCY);

                Logger.Log($"Lobby servers: {candidateCount} available, {closerCount} fast.");
                connectionManager.OnServerLatencyTested(candidateCount, closerCount);
            }

            return sortedServerAndLatencyResults.Select(taskResult => taskResult.Item1).ToList(); // Server
        }

        public void Disconnect()
        {
            disconnect = true;
            SendMessage("QUIT");

            tcpClient.Close();
            serverStream.Close();
        }

        #region Handling commands

        /// <summary>
        /// Checks if a message from the IRC server is a partial or full
        /// message, and handles it accordingly.
        /// </summary>
        /// <param name="message">The message.</param>
        private void HandleMessage(string message)
        {
            string msg = overMessage + message;
            overMessage = "";
            while (true)
            {
                int commandEndIndex = msg.IndexOf("\n");

                if (commandEndIndex == -1)
                {
                    overMessage = msg;
                    break;
                }
                else if (msg.Length != commandEndIndex + 1)
                {
                    string command = msg.Substring(0, commandEndIndex);
                    PerformCommand(command);

                    msg = msg.Remove(0, commandEndIndex + 1);
                }
                else
                {
                    string command = msg.Substring(0, msg.Length - 1);
                    PerformCommand(command);
                    break;
                }
            }
        }

        /// <summary>
        /// Tells whether a received line is written to the log.
        /// </summary>
        /// <remarks>
        /// Each log call opens and appends to the log file on the receive thread. Joining a
        /// large channel brings hundreds of user list (353 NAMES) and WHO (352) lines in one
        /// burst, so logging each of them delays the lines behind them, chat included.
        /// Those two replies are only logged when detailed logging is on. The end of each list
        /// (366 and 315) is still logged.
        /// </remarks>
        private bool ShouldLogReceivedLine(string command)
        {
            if (detailedLogging)
                return true;

            return command != "353" && command != "352";
        }

        /// <summary>
        /// Handles a specific command received from the IRC server.
        /// </summary>
        private void PerformCommand(string message)
        {
            string prefix = String.Empty;
            string command = String.Empty;
            message = message.Replace("\r", String.Empty);
            List<string> parameters = new List<string>();
            ParseIrcMessage(message, out prefix, out command, out parameters);
            if (ShouldLogReceivedLine(command))
            {
                // Same format as before: every parameter followed by a comma.
                string paramString = parameters.Count == 0 ? string.Empty : string.Join(",", parameters) + ",";
                Logger.Log("RMP: " + prefix + " " + command + " " + paramString);
            }

            try
            {
                bool success = false;
                int commandNumber = -1;
                success = Int32.TryParse(command, out commandNumber);

                if (success)
                {
                    string serverMessagePart = prefix + ": ";

                    switch (commandNumber)
                    {
                        // Command descriptions from https://www.alien.net.au/irc/irc2numerics.html

                        case 001: // Welcome message
                            message = serverMessagePart + parameters[1];
                            welcomeMessageReceived = true;
                            connectionManager.OnWelcomeMessageReceived(message);
                            reconnectCount = 0;
                            break;
                        case 002: // "Your host is x, running version y"
                        case 003: // "This server was created..."
                        case 251: // There are <int> users and <int> invisible on <int> servers
                        case 255: // I have <int> clients and <int> servers
                        case 265: // Local user count
                        case 266: // Global user count
                        case 401: // Used to indicate the nickname parameter supplied to a command is currently unused
                        case 403: // Used to indicate the given channel name is invalid, or does not exist
                        case 404: // Used to indicate that the user does not have the rights to send a message to a channel
                        case 432: // Invalid nickname on registration
                        case 461: // Returned by the server to any command which requires more parameters than the number of parameters given
                        case 465: // Returned to a client after an attempt to register on a server configured to ban connections from that client
                            StringBuilder displayedMessage = new StringBuilder(serverMessagePart);
                            for (int i = 1; i < parameters.Count; i++)
                            {
                                displayedMessage.Append(' ');
                                displayedMessage.Append(parameters[i]);
                            }
                            connectionManager.OnGenericServerMessageReceived(displayedMessage.ToString());
                            break;
                        case 439: // Attempt to send messages too fast
                            connectionManager.OnTargetChangeTooFast(parameters[1], parameters[2]);
                            break;
                        case 252: // Number of operators online
                        case 254: // Number of channels formed
                            message = serverMessagePart + parameters[1] + " " + parameters[2];
                            connectionManager.OnGenericServerMessageReceived(message);
                            break;
                        case 301: // AWAY message
                            string awayTarget = parameters[0];
                            if (awayTarget != ProgramConstants.PLAYERNAME)
                                break;
                            string awayPlayer = parameters[1];
                            string awayReason = parameters[2];
                            connectionManager.OnAwayMessageReceived(awayPlayer, awayReason);
                            break;
                        case 332: // Channel topic message
                            string _target = parameters[0];
                            if (_target != ProgramConstants.PLAYERNAME)
                                break;
                            connectionManager.OnChannelTopicReceived(parameters[1], parameters[2]);
                            break;
                        case 353: // User list (reply to NAMES)
                            string target = parameters[0];
                            if (target != ProgramConstants.PLAYERNAME)
                                break;
                            string channelName = parameters[2];
                            string[] users = parameters[3].Split(new char[1] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                            connectionManager.OnUserListReceived(channelName, users);
                            break;
                        case 352: // Reply to WHO query
                            string ident = parameters[2];
                            string host = parameters[3];
                            string wUserName = parameters[5];
                            string extraInfo = parameters[7];
                            connectionManager.OnWhoReplyReceived(ident, host, wUserName, extraInfo);
                            break;
                        case 311: // Reply to WHOIS NAME query
                            connectionManager.OnWhoReplyReceived(parameters[2], parameters[3], parameters[1], string.Empty);
                            break;
                        case 433: // Name already in use
                            message = serverMessagePart + parameters[1] + ": " + parameters[2];
                            //connectionManager.OnGenericServerMessageReceived(message);
                            connectionManager.OnNameAlreadyInUse();
                            break;
                        case 451: // Not registered
                            Register();
                            connectionManager.OnGenericServerMessageReceived(message);
                            break;
                        case 471: // Returned when attempting to join a channel that is full (basically, player limit met)
                            connectionManager.OnChannelFull(parameters[1]);
                            break;
                        case 473: // Returned when attempting to join an invite-only channel (locked games)
                            connectionManager.OnChannelInviteOnly(parameters[1]);
                            break;
                        case 474: // Returned when attempting to join a channel a user is banned from
                            connectionManager.OnBannedFromChannel(parameters[1]);
                            break;
                        case 475: // Returned when attempting to join a key-locked channel either without a key or with the wrong key
                            connectionManager.OnIncorrectChannelPassword(parameters[1]);
                            break;
                    }

                    return;
                }

                switch (command)
                {
                    case "NOTICE":
                        int noticeExclamIndex = prefix.IndexOf('!');
                        if (noticeExclamIndex > -1)
                        {
                            if (parameters.Count > 1 && parameters[1][0] == 1)//Conversions.IntFromString(parameters[1].Substring(0, 1), -1) == 1)
                            {
                                // CTCP
                                string channelName = parameters[0];
                                string ctcpMessage = parameters[1];
                                ctcpMessage = ctcpMessage.Remove(0, 1).Remove(ctcpMessage.Length - 2);
                                string ctcpSender = prefix.Substring(0, noticeExclamIndex);

                                // Record the sender's ident before the message is handled, because blocked users are recognized by ident
                                if (channelName == ProgramConstants.PLAYERNAME)
                                    connectionManager.OnUserIdentReceived(ctcpSender, GetIdentFromPrefix(prefix));

                                connectionManager.OnCTCPParsed(channelName, ctcpSender, ctcpMessage);

                                return;
                            }
                            else
                            {
                                string noticeUserName = prefix.Substring(0, noticeExclamIndex);
                                string notice = parameters[parameters.Count - 1];
                                connectionManager.OnNoticeMessageParsed(notice, noticeUserName);
                                break;
                            }
                        }
                        string noticeParamString = String.Empty;
                        foreach (string param in parameters)
                            noticeParamString = noticeParamString + param + " ";
                        connectionManager.OnGenericServerMessageReceived(prefix + " " + noticeParamString);
                        break;
                    case "JOIN":
                        string channel = parameters[0];
                        int atIndex = prefix.IndexOf('@');
                        int exclamIndex = prefix.IndexOf('!');
                        string userName = prefix.Substring(0, exclamIndex);
                        string ident = prefix.Substring(exclamIndex + 1, atIndex - (exclamIndex + 1));
                        string host = prefix.Substring(atIndex + 1);
                        connectionManager.OnUserJoinedChannel(channel, host, userName, ident);
                        break;
                    case "PART":
                        string pChannel = parameters[0];
                        string pUserName = prefix.Substring(0, prefix.IndexOf('!'));
                        connectionManager.OnUserLeftChannel(pChannel, pUserName);
                        break;
                    case "QUIT":
                        string qUserName = prefix.Substring(0, prefix.IndexOf('!'));
                        connectionManager.OnUserQuitIRC(qUserName);
                        break;
                    case "PRIVMSG":
                        if (parameters.Count > 1 && Convert.ToInt32(parameters[1][0]) == 1 && !parameters[1].Contains("ACTION"))
                        {
                            goto case "NOTICE";
                        }
                        string pmsgUserName = prefix.Substring(0, prefix.IndexOf('!'));
                        string pmsgIdent = GetIdentFromPrefix(prefix);
                        string[] recipients = new string[parameters.Count - 1];
                        for (int pid = 0; pid < parameters.Count - 1; pid++)
                            recipients[pid] = parameters[pid];
                        string privmsg = parameters[parameters.Count - 1];
                        if (parameters[1].StartsWith('\u0001'.ToString() + "ACTION"))
                            privmsg = privmsg.Substring(1).Remove(privmsg.Length - 2);
                        foreach (string recipient in recipients)
                        {
                            if (recipient.StartsWith("#"))
                                connectionManager.OnChatMessageReceived(recipient, pmsgUserName, pmsgIdent, privmsg);
                            else if (recipient == ProgramConstants.PLAYERNAME)
                            {
                                // Record the sender's ident before the message is handled, because blocked users are recognized by ident
                                connectionManager.OnUserIdentReceived(pmsgUserName, pmsgIdent);
                                connectionManager.OnPrivateMessageReceived(pmsgUserName, privmsg);
                            }
                            //else if (pmsgUserName == ProgramConstants.PLAYERNAME)
                            //{
                            //    DoPrivateMessageSent(privmsg, recipient);
                            //}
                        }
                        break;
                    case "MODE":
                        string modeUserName = prefix.Substring(0, prefix.IndexOf('!'));
                        string modeChannelName = parameters[0];
                        string modeString = parameters[1];
                        List<string> modeParameters =
                            parameters.Count > 2 ? parameters.GetRange(2, parameters.Count - 2) : new List<string>();
                        connectionManager.OnChannelModesChanged(modeUserName, modeChannelName, modeString, modeParameters);
                        break;
                    case "KICK":
                        string kickChannelName = parameters[0];
                        string kickUserName = parameters[1];
                        connectionManager.OnUserKicked(kickChannelName, kickUserName);
                        break;
                    case "ERROR":
                        if (message.Contains("throttled", StringComparison.OrdinalIgnoreCase))
                            throttledByServer = true;

                        connectionManager.OnErrorReceived(message);
                        break;
                    case "PING":
                        if (parameters.Count > 0)
                        {
                            // Answer straight away: a late PONG can get the client disconnected
                            SendMessage("PONG " + parameters[0]);
                            Logger.Log("PONG " + parameters[0]);
                        }
                        else
                        {
                            SendMessage("PONG");
                            Logger.Log("PONG");
                        }
                        break;
                    case "TOPIC":
                        if (parameters.Count < 2)
                            break;

                        connectionManager.OnChannelTopicChanged(prefix.Substring(0, prefix.IndexOf('!')),
                            parameters[0], parameters[1]);
                        break;
                    case "NICK":
                        int nickExclamIndex = prefix.IndexOf('!');
                        if (nickExclamIndex > -1 || parameters.Count < 1)
                        {
                            string oldNick = prefix.Substring(0, nickExclamIndex);
                            string newNick = parameters[0];
                            Logger.Log("Nick change - " + oldNick + " -> " + newNick);
                            connectionManager.OnUserNicknameChange(oldNick, newNick);
                        }
                        break;
                }
            }
            catch
            {
                Logger.Log("Warning: Failed to parse command " + message);
            }
        }

        private string GetIdentFromPrefix(string prefix)
        {
            int atIndex = prefix.IndexOf('@');
            int exclamIndex = prefix.IndexOf('!');

            if (exclamIndex == -1 || atIndex == -1)
                return string.Empty;

            return prefix.Substring(exclamIndex + 1, atIndex - (exclamIndex + 1));
        }

        /// <summary>
        /// Parses a single IRC message received from the server.
        /// </summary>
        /// <param name="message">The message.</param>
        /// <param name="prefix">(out) The message prefix.</param>
        /// <param name="command">(out) The command.</param>
        /// <param name="parameters">(out) The parameters of the command.</param>
        private void ParseIrcMessage(string message, out string prefix, out string command, out List<string> parameters)
        {
            int prefixEnd = -1;
            prefix = command = String.Empty;
            parameters = new List<string>();

            // Grab the prefix if it is present. If a message begins
            // with a colon, the characters following the colon until
            // the first space are the prefix.
            if (message.StartsWith(":"))
            {
                prefixEnd = message.IndexOf(" ");

                // A message consisting of only a prefix has no command
                if (prefixEnd == -1)
                {
                    prefix = message.Substring(1);
                    return;
                }

                prefix = message.Substring(1, prefixEnd - 1);
            }

            // Grab the trailing if it is present. If a message contains
            // a space immediately following a colon, all characters after
            // the colon are the trailing part.
            int trailingStart = message.IndexOf(" :", prefixEnd + 1);
            string trailing = null;
            if (trailingStart >= 0)
                trailing = message.Substring(trailingStart + 2);
            else
                trailingStart = message.Length;

            // Use the prefix end position and trailing part start
            // position to extract the command and parameters.
            var commandAndParameters = message.Substring(prefixEnd + 1, trailingStart - prefixEnd - 1).Split(new char[1] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            if (commandAndParameters.Length == 0)
            {
                command = String.Empty;
                Logger.Log("Nonexistant command!");
                return;
            }

            // The command will always be the first element of the array.
            command = commandAndParameters[0];

            // The rest of the elements are the parameters, if they exist.
            // Skip the first element because that is the command.
            if (commandAndParameters.Length > 1)
            {
                for (int id = 1; id < commandAndParameters.Length; id++)
                {
                    parameters.Add(commandAndParameters[id]);
                }
            }

            // If the trailing part is valid add the trailing part to the
            // end of the parameters.
            if (!string.IsNullOrEmpty(trailing))
                parameters.Add(trailing);
        }

        #endregion

        #region Sending commands

        /// <summary>
        /// The send thread. Takes messages off the queue in priority order and
        /// writes them to the socket.
        /// </summary>
        /// <remarks>
        /// With the flood limiter (the default), a message is sent as soon as the
        /// limiter allows it: a short burst goes out at once, then lines follow at
        /// the rate the server accepts. The next message is only chosen when it
        /// can actually be sent, so a higher-priority message queued during a wait
        /// still goes first, and queued lobby updates can still be merged.
        /// Without the limiter, the client waits a fixed SendSleep after every line,
        /// as older versions did.
        /// </remarks>
        private void RunSendQueue()
        {
            while (_isConnected)
            {
                string message = null;
                int waitMs = SEND_QUEUE_MAX_WAIT_MS;

                lock (messageQueueLocker)
                {
                    int index = FindNextSendableMessageIndex(out int msUntilDelayedMessageIsDue);

                    if (index == -1)
                    {
                        waitMs = Math.Min(waitMs, msUntilDelayedMessageIsDue);
                    }
                    else
                    {
                        TimeSpan floodDelay = TimeSpan.Zero;

                        if (floodLimiter != null)
                        {
                            // Same byte count SendMessage writes: the line plus CR LF
                            int byteCount = encoding.GetByteCount(MessageQueue[index].Command) + 2;
                            floodDelay = floodLimiter.GetDelayBeforeNextSend(byteCount);
                        }

                        if (floodDelay > TimeSpan.Zero)
                        {
                            waitMs = Math.Min(waitMs, (int)Math.Ceiling(floodDelay.TotalMilliseconds));

                            if (detailedLogging)
                                Logger.Log("Send queue: waiting " + waitMs + " ms for the server's flood limit.");
                        }
                        else
                        {
                            QueuedMessage qm = MessageQueue[index];
                            message = qm.Command;
                            MessageQueue.RemoveAt(index);

                            if (qm.Delay > 0)
                                Logger.Log("Delayed message sent: " + qm.ID);
                        }
                    }
                }

                if (message == null)
                {
                    // Wakes early when a new message is queued or the connection closes
                    sendQueueSignal.WaitOne(Math.Max(1, waitMs));
                    continue;
                }

                SendMessage(message);

                if (floodLimiter == null)
                    Thread.Sleep(MessageQueueDelay);
            }

            lock (messageQueueLocker)
            {
                MessageQueue.Clear();
            }

            sendQueueExited = true;
        }

        /// <summary>
        /// Finds the first message in the queue that can be sent now. The queue is
        /// kept in priority order, so this is the highest-priority sendable message.
        /// Must be called while holding messageQueueLocker.
        /// </summary>
        /// <param name="msUntilDelayedMessageIsDue">If no message can be sent now,
        /// how many milliseconds until the earliest delayed message is due;
        /// otherwise <see cref="int.MaxValue"/>.</param>
        /// <returns>The index of the message, or -1 if none can be sent now.</returns>
        private int FindNextSendableMessageIndex(out int msUntilDelayedMessageIsDue)
        {
            msUntilDelayedMessageIsDue = int.MaxValue;
            DateTime now = DateTime.Now;

            for (int i = 0; i < MessageQueue.Count; i++)
            {
                QueuedMessage qm = MessageQueue[i];

                if (qm.Delay <= 0 || qm.SendAt < now)
                    return i;

                double msUntilDue = Math.Ceiling((qm.SendAt - now).TotalMilliseconds);
                msUntilDelayedMessageIsDue = Math.Min(msUntilDelayedMessageIsDue, (int)Math.Min(msUntilDue, int.MaxValue));
            }

            return -1;
        }

        /// <summary>
        /// Sends a PING message to the server to indicate that we're still connected.
        /// </summary>
        /// <param name="data">Just a dummy parameter so that this matches the delegate System.Threading.TimerCallback.</param>
        private void AutoPing(object data)
        {
            SendMessage("PING LAG" + Rng.Next(100000, 999999));
        }

        /// <summary>
        /// Registers the user.
        /// </summary>
        private void Register()
        {
            if (welcomeMessageReceived)
                return;

            Logger.Log("Registering.");

            var defaultGame = ClientConfiguration.Instance.LocalGame;

            string realname = ProgramConstants.GAME_VERSION + " " + defaultGame + " CnCNet";

            SendMessage(string.Format("USER {0} 0 * :{1}", defaultGame + "." +
                systemId, realname));

            SendMessage("NICK " + ProgramConstants.PLAYERNAME);
        }

        public void ChangeNickname()
        {
            SendMessage("NICK " + ProgramConstants.PLAYERNAME);
        }

        public void QueueMessage(QueuedMessageType type, int priority, string message, bool replace = false)
        {
            QueuedMessage qm = new QueuedMessage(message, type, priority, replace);
            QueueMessage(qm);
        }

        public void QueueMessage(QueuedMessageType type, int priority, int delay, string message)
        {
            QueuedMessage qm = new QueuedMessage(message, type, priority, delay);
            QueueMessage(qm);
            Logger.Log("Setting delay to " + delay + "ms for " + qm.ID);
        }

        /// <summary>
        /// Send a message to the CnCNet server.
        /// </summary>
        /// <param name="message">The message to send.</param>
        private void SendMessage(string message)
        {
            if (serverStream == null)
                return;

            Logger.Log("SRM: " + message);

            byte[] buffer = encoding.GetBytes(message + "\r\n");

            // One writer at a time, so lines from different threads never interleave,
            // and every line is counted by the flood limiter, including lines that
            // skip the queue, because the server counts them too.
            lock (sendLocker)
            {
                if (!serverStream.CanWrite)
                    return;

                try
                {
                    serverStream.Write(buffer, 0, buffer.Length);
                    serverStream.Flush();
                    floodLimiter?.RecordSentLine(buffer.Length);
                }
                catch (IOException ex)
                {
                    Logger.Log("Sending message to the server failed! Reason: " + ex.ToString());
                }
                catch (ObjectDisposedException ex)
                {
                    Logger.Log("Sending message to the server failed because the connection was closed. Reason: " + ex.ToString());
                }
            }
        }

        private int NextQueueID { get; set; } = 0;

        /// <summary>
        /// This will attempt to replace a previously queued message of the same type.
        /// </summary>
        /// <param name="qm">The new message to replace with</param>
        /// <returns>Whether or not a replace occurred</returns>
        private bool ReplaceMessage(QueuedMessage qm)
        {
            lock (messageQueueLocker)
            {
                var previousMessageIndex = MessageQueue.FindIndex(m => m.MessageType == qm.MessageType);
                if (previousMessageIndex == -1)
                    return false;

                MessageQueue[previousMessageIndex] = qm;
                sendQueueSignal.Set();

                return true;
            }
        }

        /// <summary>
        /// Adds a message to the send queue.
        /// </summary>
        /// <param name="qm">The message to queue.</param>
        /// <param name="replace">If true, attempt to replace a previous message of the same type</param>
        public void QueueMessage(QueuedMessage qm)
        {
            if (!_isConnected)
                return;

            if (qm.Replace && ReplaceMessage(qm))
                return;

            qm.ID = NextQueueID++;

            lock (messageQueueLocker)
            {
                switch (qm.MessageType)
                {
                    case QueuedMessageType.GAME_BROADCASTING_MESSAGE:
                    case QueuedMessageType.GAME_PLAYERS_MESSAGE:
                    case QueuedMessageType.GAME_SETTINGS_MESSAGE:
                    case QueuedMessageType.GAME_PLAYERS_READY_STATUS_MESSAGE:
                    case QueuedMessageType.GAME_LOCKED_MESSAGE:
                    case QueuedMessageType.GAME_GET_READY_MESSAGE:
                    case QueuedMessageType.GAME_NOTIFICATION_MESSAGE:
                    case QueuedMessageType.GAME_HOSTING_MESSAGE:
                    case QueuedMessageType.WHOIS_MESSAGE:
                    case QueuedMessageType.GAME_CHEATER_MESSAGE:
                    case QueuedMessageType.GAME_NEGOTIATION_MESSAGE:
                    case QueuedMessageType.GAME_LOBBY_SETTINGS_MESSAGE:
                    case QueuedMessageType.GAME_ROOM_STATE_MESSAGE:
                        AddSpecialQueuedMessage(qm);
                        break;
                    case QueuedMessageType.INSTANT_MESSAGE:
                        SendMessage(qm.Command);
                        break;
                    default:
                        int placeInQueue = MessageQueue.FindIndex(m => m.Priority < qm.Priority);
                        if (detailedLogging)
                            Logger.Log("QM Undefined: " + qm.Command + " " + placeInQueue);
                        if (placeInQueue == -1)
                            MessageQueue.Add(qm);
                        else
                            MessageQueue.Insert(placeInQueue, qm);
                        break;
                }
            }

            sendQueueSignal.Set();
        }

        /// <summary>
        /// Checks whether a message of one of the given types is waiting in the send queue.
        /// </summary>
        /// <param name="messageTypes">The message types to look for.</param>
        /// <returns>True if at least one such message is queued.</returns>
        public bool IsAnyMessageQueued(params QueuedMessageType[] messageTypes)
        {
            lock (messageQueueLocker)
            {
                return MessageQueue.Exists(m => Array.IndexOf(messageTypes, m.MessageType) > -1);
            }
        }

        /// <summary>
        /// Removes every queued message of the given type.
        /// </summary>
        /// <param name="messageType">The type of the messages to remove.</param>
        /// <returns>True if at least one message was removed.</returns>
        public bool RemoveQueuedMessagesOfType(QueuedMessageType messageType)
        {
            lock (messageQueueLocker)
            {
                return MessageQueue.RemoveAll(m => m.MessageType == messageType) > 0;
            }
        }

        /// <summary>
        /// Removes every queued message that has exactly the given command text.
        /// A message that the send thread has already taken from the queue is not affected.
        /// </summary>
        /// <param name="command">The command text of the messages to remove.</param>
        /// <returns>True if at least one message was removed.</returns>
        public bool RemoveQueuedMessages(string command)
        {
            lock (messageQueueLocker)
            {
                return MessageQueue.RemoveAll(m => m.Command == command) > 0;
            }
        }

        /// <summary>
        /// Adds a "special" message to the send queue that replaces
        /// previous messages of the same type in the queue.
        /// </summary>
        /// <param name="qm">The message to queue.</param>
        private void AddSpecialQueuedMessage(QueuedMessage qm)
        {
            int broadcastingMessageIndex = MessageQueue.FindIndex(m => m.MessageType == qm.MessageType);

            qm.ID = NextQueueID++;

            if (broadcastingMessageIndex > -1)
            {
                if (detailedLogging)
                    Logger.Log("QM Replace: " + qm.Command + " " + broadcastingMessageIndex);
                MessageQueue[broadcastingMessageIndex] = qm;
            }
            else
            {
                int placeInQueue = MessageQueue.FindIndex(m => m.Priority < qm.Priority);
                if (detailedLogging)
                    Logger.Log("QM: " + qm.Command + " " + placeInQueue);
                if (placeInQueue == -1)
                    MessageQueue.Add(qm);
                else
                    MessageQueue.Insert(placeInQueue, qm);
            }
        }

        #endregion
    }
}