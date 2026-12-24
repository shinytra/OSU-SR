// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Extensions;
using osu.Framework.Logging;

namespace osu.Game.OsuSR.Versus
{
    public enum VersusRole
    {
        None,
        Host,
        Guest,
    }

    /// <summary>
    /// A versus game between two players, directly from PC to PC (no server): one hosts and listens on a port, the other joins by address.
    /// Both play the same series (the host picks the parts and tells the guest), start together, and see each other's score live.
    /// </summary>
    /// <remarks>
    /// Nothing here touches the osu! web services. The host's port has to be reachable by the guest (port forwarding, or a virtual network such as Tailscale or ZeroTier).
    /// Raised events come from network threads: the UI has to schedule its reaction on the game thread.
    /// </remarks>
    public sealed class VersusSession : IDisposable
    {
        public const int DEFAULT_PORT = 7270;
        public const int PROTOCOL_VERSION = 1;

        /// <summary>The most hashes accepted in the opponent's library list (a safety limit).</summary>
        private const int max_library_size = 500_000;

        private const int connect_timeout_ms = 8000;
        private const int punch_timeout_seconds = 120;

        private readonly string localName;
        private readonly ConcurrentQueue<VersusPart> incomingParts = new ConcurrentQueue<VersusPart>();
        private readonly SemaphoreSlim partsAvailable = new SemaphoreSlim(0);
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly object stateLock = new object();

        private TcpListener? listener;
        private VersusNat? nat;
        private UdpClient? udp;
        private ReliableUdpStream? punching;
        private volatile bool rendezvousWorked;
        private VersusConnection? connection;
        private IReadOnlyCollection<string> localLibrary = Array.Empty<string>();
        private volatile bool endOfSeries;

        // Start synchronisation.
        private Action? goCallback;
        private bool localReady;
        private bool opponentReady;

        private long roundTripTicks;

        public VersusRole Role { get; private set; }

        /// <summary>What is happening, in words, for the setup screen.</summary>
        public volatile string Status = string.Empty;

        /// <summary>The opponent's version doesn't match: the connection was cut for it, and the status says so.</summary>
        private volatile bool versionRefused;

        public volatile string? OpponentName;

        /// <summary>The relay server to fall back on when the PCs can't connect directly (see <see cref="VersusRelay"/>). Set before hosting or joining. Empty: no relay.</summary>
        public string RelayUrl = string.Empty;

        /// <summary>Whether the connection goes through the relay (maps are not sent then, to save the relay's free quota).</summary>
        public volatile bool IsRelayed;

        /// <summary>The host's room code, once found: what the guest pastes to join.</summary>
        public volatile string? RoomCode;

        /// <summary>The MD5 of every osu! beatmap the opponent has, once they sent it.</summary>
        public volatile IReadOnlySet<string>? OpponentLibrary;

        /// <summary>Whether the other player is connected and has introduced themselves.</summary>
        public bool IsConnected => connection?.IsOpen == true && OpponentName != null;

        /// <summary>How long a message takes there and back (ms), measured by the host. 0 until measured.</summary>
        public double RoundTripMs => Interlocked.Read(ref roundTripTicks) / (double)Stopwatch.Frequency * 1000;

        /// <summary>The opponent's latest score during the series.</summary>
        public volatile VersusScore? OpponentScore;

        /// <summary>The opponent's final score, once they finished or left.</summary>
        public volatile VersusScore? OpponentFinal;

        /// <summary>The guest only: the host chose the series and is starting it.</summary>
        public event Action<VersusConfig>? ConfigReceived;

        /// <summary>The opponent connected or disconnected, or their library arrived.</summary>
        public event Action? StateChanged;

        public event Action? OpponentFinished;

        /// <summary>The game was decided (or the draft changed): see <see cref="Verdict"/> and <see cref="Draft"/>.</summary>
        public event Action? VerdictChanged;

        public event Action? DraftChanged;

        /// <summary>The settings of the series being played.</summary>
        public VersusConfig? Config { get; private set; }

        /// <summary>Follows the series and decides who wins.</summary>
        public VersusReferee? Referee { get; private set; }

        public volatile VersusVerdict? Verdict;

        /// <summary>The skillset draft before the series, if there is one.</summary>
        public volatile VersusDraft? Draft;

        /// <summary>The file messages, which <see cref="VersusMapTransfer"/> deals with.</summary>
        public event Action<VersusMessage>? FileMessageReceived;

        public VersusSession(string localName)
        {
            this.localName = string.IsNullOrWhiteSpace(localName) ? "Joueur" : localName.Trim();
        }

        /// <summary>The MD5 of the beatmaps of this player's library, sent to the opponent so the series can use maps both have.</summary>
        public void SetLocalLibrary(IReadOnlyCollection<string> hashes) => localLibrary = hashes;

        public IReadOnlyCollection<string> LocalLibrary => localLibrary;

        /// <summary>The number of maps both players have (host only knows it once the guest's list arrived).</summary>
        public int CommonCount => OpponentLibrary is { } theirs ? localLibrary.Count(theirs.Contains) : 0;

        public void Host(int port)
        {
            Role = VersusRole.Host;

            try
            {
                listener = new TcpListener(IPAddress.Any, port);
                listener.Start(1);
                udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            }
            catch (Exception ex)
            {
                listener?.Stop();
                Status = $"Impossible d'ouvrir le port {port} ({ex.Message}).";
                Role = VersusRole.None;
                StateChanged?.Invoke();
                return;
            }

            Status = $"En attente d'un adversaire sur le port {port}… (recherche du code du salon)";
            StateChanged?.Invoke();

            nat = new VersusNat(port, udp);
            var natTask = nat.OpenAsync(lifetime.Token);

            natTask.ContinueWith(t =>
            {
                if (lifetime.IsCancellationRequested || connection != null)
                    return;

                var (endpoint, opened) = t.IsCompletedSuccessfully ? t.GetResultSafely() : (null, false);

                if (endpoint == null)
                {
                    Status = $"En attente d'un adversaire sur le port {port}. Adresse publique introuvable (pas d'internet ?) : l'adversaire doit te joindre par réseau privé (Tailscale, ZeroTier, réseau local).";
                }
                else
                {
                    RoomCode = VersusRoomCode.Encode(endpoint.Address, port, endpoint.Port, RandomNumberGenerator.GetBytes(VersusRoomCode.ROOM_SECRET_BYTES));
                    Status = $"Code du salon : {RoomCode} (à envoyer à l'adversaire). "
                             + (opened
                                 ? "Port ouvert automatiquement (UPnP)."
                                 : "Ton routeur n'ouvre pas les ports tout seul (UPnP absent, ce n'est pas une erreur) : la connexion se fera à travers les routeurs, automatiquement. "
                                   + "Si elle n'aboutit pas, l'invité verra son propre code : il te l'envoie et tu le colles dans « Code de l'invité » plus bas.");

                    // The guest says where they are, in a room only the two of you know, and both then send packets to each other.
                    string topic = VersusRendezvous.TopicFor(RoomCode![^8..]);
                    Task.Run(() => VersusRendezvous.ListenForGuestAsync(topic, onGuestAddress, lifetime.Token));

                    // The relay room is open from the start, so the guest finds the host there whenever they need it.
                    Task.Run(() => relayLoop(RoomCode![^8..], true));
                }

                StateChanged?.Invoke();
            });

            new Thread(() => acceptLoop(port)) { Name = "OSU SR versus listener", IsBackground = true }.Start();
        }

        /// <summary>Connects to the relay's room (retrying) and uses it if nothing else connected the two players first.</summary>
        private async Task relayLoop(string roomSecret, bool host, TimeSpan? delay = null, Action? onGaveUp = null)
        {
            if (VersusRelay.BuildUri(RelayUrl, roomSecret, host) == null)
            {
                onGaveUp?.Invoke();
                return;
            }

            try
            {
                if (delay is TimeSpan wait)
                    await Task.Delay(wait, lifetime.Token).ConfigureAwait(false);

                // The host waits as long as needed, the guest tries a few times.
                for (int attempt = 0; host || attempt < 3; attempt++)
                {
                    if (connection != null || lifetime.IsCancellationRequested)
                        return;

                    if (!host)
                    {
                        Status = "Connexion directe impossible, essai par le relais…";
                        StateChanged?.Invoke();
                    }

                    var stream = await VersusRelay.ConnectAsync(RelayUrl, roomSecret, host, TimeSpan.FromSeconds(host ? 300 : 20), lifetime.Token).ConfigureAwait(false);

                    if (stream != null)
                    {
                        attach(stream, true);
                        return;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(5), lifetime.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }

            onGaveUp?.Invoke();
        }

        private void acceptLoop(int port)
        {
            try
            {
                var tcp = listener!.AcceptTcpClient();
                listener.Stop();
                listener = null;
                attach(wrap(tcp));
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // Closed before anybody joined.
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "OSU SR: versus listener failed");
            }
        }

        private static Stream wrap(TcpClient tcp)
        {
            tcp.NoDelay = true;
            return tcp.GetStream();
        }

        /// <summary>
        /// Host: the guest could not connect directly and sent their code: tries to connect through both routers by sending packets to each other at the same time.
        /// </summary>
        public void ConnectWithGuestCode(string code)
        {
            if (Role != VersusRole.Host || connection != null || udp == null)
                return;

            if (!VersusRoomCode.TryDecode(code, DEFAULT_PORT, out string host, out _, out int udpPort, out _) || udpPort == 0 || !IPAddress.TryParse(host, out var address))
            {
                Status = "Ce n'est pas un code d'invité valide.";
                StateChanged?.Invoke();
                return;
            }

            punchToGuest(address, udpPort);
        }

        /// <summary>The guest's address came through the rendezvous service.</summary>
        private void onGuestAddress(string address, int port)
        {
            if (Role == VersusRole.Host && connection == null && punching == null && IPAddress.TryParse(address, out var parsed))
                punchToGuest(parsed, port);
        }

        private void punchToGuest(IPAddress address, int udpPort)
        {
            if (udp == null || punching != null)
                return;

            Status = "Traversée de NAT avec l'adversaire… (jusqu'à 2 minutes)";
            StateChanged?.Invoke();

            punch(udp, new IPEndPoint(address, udpPort), () =>
            {
                if (connection == null)
                {
                    Status = "La traversée de NAT a échoué : un des deux routeurs (ou une connexion 4G / box en CGNAT) ne l'accepte pas. Il faut un réseau privé (Tailscale, ZeroTier) ou ouvrir le port à la main.";
                    StateChanged?.Invoke();
                }
            });
        }

        private void punch(UdpClient socket, IPEndPoint peer, Action onFailed)
        {
            var stream = new ReliableUdpStream(socket, peer);
            punching = stream;

            Task.Run(() =>
            {
                if (stream.WaitConnected(TimeSpan.FromSeconds(punch_timeout_seconds), lifetime.Token))
                    attach(stream);
                else
                {
                    stream.Dispose();
                    onFailed();
                }
            });
        }

        /// <summary>Guest: joins the host with the room code (or a plain address): directly if the host's port is open, and by hole punching if the code allows it.</summary>
        public void Join(string host, int tcpPort, int udpPort, string? roomSecret = null)
        {
            Role = VersusRole.Guest;
            Status = $"Connexion à {host}…";
            StateChanged?.Invoke();

            bool tcpFailed = tcpPort == 0;
            bool udpFailed = udpPort == 0;
            bool relayFailed = roomSecret == null || VersusRelay.BuildUri(RelayUrl, roomSecret, false) == null;

            void failIfNothingLeft()
            {
                if (connection != null || lifetime.IsCancellationRequested || !tcpFailed || !udpFailed || !relayFailed)
                    return;

                Status = "Connexion impossible : le port de l'hôte est fermé, la traversée de NAT n'a pas marché (CGNAT, 4G, NAT strict)"
                         + (roomSecret != null && VersusRelay.BuildUri(RelayUrl, roomSecret, false) != null ? " et le relais n'a pas répondu (l'hôte l'a-t-il configuré aussi ?)." : ". Configure un relais (champ « Relais ») des deux côtés, ou utilise un réseau privé (Tailscale, ZeroTier).");
                Role = VersusRole.None;
                StateChanged?.Invoke();
            }

            // The relay is the last resort: it only starts if the direct ways haven't worked after a few seconds.
            if (!relayFailed)
            {
                Task.Run(() => relayLoop(roomSecret!, false, TimeSpan.FromSeconds(connect_timeout_ms / 1000 + 2), () =>
                {
                    relayFailed = true;
                    failIfNothingLeft();
                }));
            }

            if (tcpPort > 0)
            {
                Task.Run(async () =>
                {
                    try
                    {
                        var tcp = new TcpClient();
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        timeout.CancelAfter(connect_timeout_ms);
                        await tcp.ConnectAsync(host, tcpPort, timeout.Token).ConfigureAwait(false);
                        attach(wrap(tcp));
                    }
                    catch (Exception)
                    {
                        tcpFailed = true;

                        if (connection == null && !lifetime.IsCancellationRequested && !udpFailed)
                        {
                            Status = rendezvousWorked
                                ? "Connexion directe impossible, traversée de NAT automatique en cours…"
                                : "Connexion directe impossible, traversée de NAT en cours. " + (RoomCode != null ? $"Envoie ton code à l'hôte : {RoomCode}" : string.Empty);
                            StateChanged?.Invoke();
                        }

                        failIfNothingLeft();
                    }
                });
            }

            if (udpPort > 0 && IPAddress.TryParse(host, out var address))
            {
                Task.Run(() =>
                {
                    try
                    {
                        var socket = udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
                        var mine = VersusNat.FindPublicEndpoint(socket, lifetime.Token);

                        if (mine == null)
                            throw new InvalidOperationException("public address not found");

                        RoomCode = VersusRoomCode.Encode(mine.Address, 0, mine.Port);

                        Status = tcpFailed
                            ? $"Connexion directe impossible. Envoie ton code à l'hôte : {RoomCode}. Il doit le coller dans son jeu (traversée de NAT, 2 minutes)."
                            : $"Connexion à {host}… Si ça ne vient pas, envoie ton code à l'hôte : {RoomCode}";
                        StateChanged?.Invoke();

                        // Says to the host where to send packets, through the rendezvous service, while this side already sends its own: nothing to do by hand when that works.
                        if (roomSecret != null)
                        {
                            Task.Run(async () =>
                            {
                                bool told = await VersusRendezvous.PublishGuestAddressAsync(VersusRendezvous.TopicFor(roomSecret), mine.Address.ToString(), mine.Port, lifetime.Token).ConfigureAwait(false);

                                rendezvousWorked = told;

                                if (told && connection == null && !lifetime.IsCancellationRequested)
                                {
                                    Status = $"Connexion à {host}… (traversée de NAT automatique, jusqu'à 2 minutes). Si ça n'aboutit pas, envoie ton code à l'hôte : {RoomCode}";
                                    StateChanged?.Invoke();
                                }
                            });
                        }

                        punch(socket, new IPEndPoint(address, udpPort), () =>
                        {
                            udpFailed = true;
                            failIfNothingLeft();
                        });
                    }
                    catch (Exception)
                    {
                        udpFailed = true;
                        failIfNothingLeft();
                    }
                });
            }
            else
                udpFailed = true;
        }

        private void attach(Stream stream, bool relayed = false)
        {
            VersusConnection created;

            lock (stateLock)
            {
                if (connection != null || lifetime.IsCancellationRequested)
                {
                    stream.Dispose();
                    return;
                }

                created = new VersusConnection(stream);
                connection = created;
                IsRelayed = relayed;
            }

            // Whichever way connected first wins: the others are given up.
            try
            {
                listener?.Stop();

                if (!ReferenceEquals(punching, stream))
                    punching?.Dispose();
            }
            catch
            {
            }

            versionRefused = false;
            created.Received += onReceived;
            created.Closed += onClosed;
            created.Start();

            Status = relayed ? "Connecté par le relais (pas d'envoi de maps), présentation…" : "Connecté, présentation…";
            created.Send(new VersusMessage { Type = VersusMessage.HELLO, Version = PROTOCOL_VERSION, Name = localName });

            if (Role == VersusRole.Host)
                new Thread(pingLoop) { Name = "OSU SR versus ping", IsBackground = true }.Start();
        }

        private void onClosed()
        {
            if (lifetime.IsCancellationRequested)
                return;

            OpponentName = null;

            // The reason it was cut is more useful than the fact that it was.
            if (!versionRefused)
                Status = "Connexion perdue.";

            partsAvailable.Release();
            StateChanged?.Invoke();
        }

        private void pingLoop()
        {
            var token = lifetime.Token;

            while (!token.IsCancellationRequested && connection?.IsOpen == true)
            {
                connection.Send(new VersusMessage { Type = VersusMessage.PING, Stamp = Stopwatch.GetTimestamp() });

                if (token.WaitHandle.WaitOne(2000))
                    break;
            }
        }

        private void onReceived(VersusMessage message)
        {
            switch (message.Type)
            {
                case VersusMessage.HELLO:
                    if (message.Version != PROTOCOL_VERSION)
                    {
                        Status = $"Version incompatible (adversaire : {message.Version}, toi : {PROTOCOL_VERSION}).";
                        versionRefused = true;
                        connection?.Dispose();
                        return;
                    }

                    OpponentName = string.IsNullOrWhiteSpace(message.Name) ? "Adversaire" : message.Name.Trim();
                    Status = $"Connecté à {OpponentName}. Échange des bibliothèques…";
                    connection?.Send(new VersusMessage { Type = VersusMessage.LIBRARY, Hashes = localLibrary.ToList() });
                    StateChanged?.Invoke();
                    break;

                case VersusMessage.LIBRARY:
                    if (message.Hashes is { } hashes)
                    {
                        OpponentLibrary = new HashSet<string>(hashes.Take(max_library_size), StringComparer.OrdinalIgnoreCase);
                        Status = Role == VersusRole.Host
                            ? $"{OpponentName} est connecté : {CommonCount} maps en commun. Tu peux commencer."
                            : $"Connecté à {OpponentName} : {CommonCount} maps en commun. L'hôte lance la partie.";
                        StateChanged?.Invoke();
                    }

                    break;

                case VersusMessage.PING:
                    connection?.Send(new VersusMessage { Type = VersusMessage.PONG, Stamp = message.Stamp });
                    break;

                case VersusMessage.PONG:
                    long elapsed = Stopwatch.GetTimestamp() - message.Stamp;

                    // Smoothed, since one measure can be off.
                    long previous = Interlocked.Read(ref roundTripTicks);
                    Interlocked.Exchange(ref roundTripTicks, previous == 0 ? elapsed : (previous * 3 + elapsed) / 4);
                    break;

                case VersusMessage.CONFIG when Role == VersusRole.Guest && message.Config != null:
                    resetSeries();
                    beginReferee(message.Config);
                    ConfigReceived?.Invoke(message.Config);
                    break;

                case VersusMessage.ROUND when message.Result != null:
                    Referee?.OpponentPartDone(message.Result);
                    break;

                case VersusMessage.DIED:
                    Referee?.Died(false);
                    break;

                case VersusMessage.VERDICT when Role == VersusRole.Guest && message.Verdict != null:
                    Referee?.Accept(message.Verdict);
                    Verdict ??= message.Verdict;
                    VerdictChanged?.Invoke();
                    break;

                case VersusMessage.DRAFT_START when Role == VersusRole.Guest && message.Names != null:
                    Draft = new VersusDraft(message.Names);
                    DraftChanged?.Invoke();
                    break;

                case VersusMessage.DRAFT_BAN when message.Names is { Count: 1 }:
                    if (Draft?.TryBan(message.Names[0], Role != VersusRole.Host) == true)
                        DraftChanged?.Invoke();

                    break;

                case VersusMessage.PART when Role == VersusRole.Guest && message.Part?.Segment != null:
                    incomingParts.Enqueue(message.Part);
                    partsAvailable.Release();
                    break;

                case VersusMessage.END_OF_SERIES when Role == VersusRole.Guest:
                    endOfSeries = true;
                    partsAvailable.Release();
                    break;

                case VersusMessage.READY when Role == VersusRole.Host:
                    lock (stateLock)
                        opponentReady = true;

                    tryGo();
                    break;

                case VersusMessage.GO when Role == VersusRole.Guest:
                    Action? go;

                    lock (stateLock)
                    {
                        go = goCallback;
                        goCallback = null;
                    }

                    go?.Invoke();
                    break;

                case VersusMessage.SCORE when message.Score != null:
                    OpponentScore = message.Score;
                    break;

                case VersusMessage.FINAL when message.Score != null:
                    OpponentScore = OpponentFinal = message.Score;

                    // Left before the end: the other player wins by forfeit.
                    if (!message.Score.Completed && Verdict == null && Referee != null)
                    {
                        if (Role == VersusRole.Host)
                            Referee.OpponentForfeited();
                        else
                        {
                            Verdict = new VersusVerdict { Winner = "guest", Reason = "l'adversaire a abandonné" };
                            VerdictChanged?.Invoke();
                        }
                    }

                    OpponentFinished?.Invoke();
                    break;

                case VersusMessage.FILE_START:
                case VersusMessage.FILE_CHUNK:
                case VersusMessage.FILE_DONE:
                case VersusMessage.FILE_ACK:
                    FileMessageReceived?.Invoke(message);
                    break;

                case VersusMessage.BYE:
                    connection?.Dispose();
                    break;
            }
        }

        public void Send(VersusMessage message) => connection?.Send(message);

        private void beginReferee(VersusConfig config)
        {
            Config = config;
            Verdict = null;
            Draft = null;

            var created = Referee = new VersusReferee(config, Role == VersusRole.Host);

            created.VerdictReached += verdict =>
            {
                Verdict = verdict;

                if (Role == VersusRole.Host)
                    Send(new VersusMessage { Type = VersusMessage.VERDICT, Verdict = verdict });

                VerdictChanged?.Invoke();
            };
        }

        /// <summary>Tells the opponent how a part went, and counts it.</summary>
        public void SendPartResult(PartResult result)
        {
            Referee?.LocalPartDone(result);
            Send(new VersusMessage { Type = VersusMessage.ROUND, Result = result });
        }

        /// <summary>Survival: this player's health reached zero.</summary>
        public void SendDied()
        {
            Referee?.Died(true);
            Send(new VersusMessage { Type = VersusMessage.DIED });
        }

        /// <summary>Host: both players played the series to its end, so it can be decided. Does nothing if it is not the case, or already decided.</summary>
        public void TryConclude(long localTotal)
        {
            if (Role == VersusRole.Host && Referee != null && Verdict == null && OpponentFinal is { Completed: true } final)
                Referee.Conclude(localTotal, final.Score);
        }

        /// <summary>Host: starts the draft of skillsets.</summary>
        public void StartDraft(IReadOnlyCollection<string> pool)
        {
            Draft = new VersusDraft(pool);
            Send(new VersusMessage { Type = VersusMessage.DRAFT_START, Names = pool.ToList() });
            DraftChanged?.Invoke();
        }

        /// <summary>Bans a skillset in the draft, on this player's turn.</summary>
        public bool Ban(string skillset)
        {
            if (Draft?.TryBan(skillset, Role == VersusRole.Host) != true)
                return false;

            Send(new VersusMessage { Type = VersusMessage.DRAFT_BAN, Names = new List<string> { skillset } });
            DraftChanged?.Invoke();
            return true;
        }

        private void resetSeries()
        {
            while (incomingParts.TryDequeue(out _))
            {
            }

            while (partsAvailable.CurrentCount > 0 && partsAvailable.Wait(0))
            {
            }

            endOfSeries = false;
            OpponentScore = null;
            OpponentFinal = null;

            lock (stateLock)
            {
                localReady = opponentReady = false;
                goCallback = null;
            }
        }

        #region Host side

        /// <summary>Host: tells the guest that a series starts, with these settings.</summary>
        public void StartSeries(VersusConfig config)
        {
            resetSeries();
            beginReferee(config);
            Send(new VersusMessage { Type = VersusMessage.CONFIG, Config = config });
        }

        /// <summary>Host: tells the guest about the next part of the series.</summary>
        public void SendPart(VersusPart part) => Send(new VersusMessage { Type = VersusMessage.PART, Part = part });

        /// <summary>Host: tells the guest that the series has no more parts.</summary>
        public void SendEndOfSeries() => Send(new VersusMessage { Type = VersusMessage.END_OF_SERIES });

        #endregion

        #region Guest side

        /// <summary>
        /// Guest: waits for the next part the host chose. Null when the series is over, the connection is lost, or the token is cancelled.
        /// </summary>
        public VersusPart? WaitForPart(CancellationToken token)
        {
            while (true)
            {
                try
                {
                    partsAvailable.Wait(token);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }

                if (incomingParts.TryDequeue(out var part))
                    return part;

                if (endOfSeries || connection?.IsOpen != true)
                    return null;
            }
        }

        #endregion

        /// <summary>
        /// Says this player's first part is loaded. <paramref name="go"/> is called (from a network or timer thread) when both players are ready, at the same moment for both.
        /// </summary>
        public void SignalReady(Action go)
        {
            lock (stateLock)
            {
                localReady = true;
                goCallback = go;
            }

            if (Role == VersusRole.Guest)
                Send(new VersusMessage { Type = VersusMessage.READY });
            else
                tryGo();
        }

        private void tryGo()
        {
            Action? go;

            lock (stateLock)
            {
                if (!localReady || !opponentReady || goCallback == null)
                    return;

                go = goCallback;
                goCallback = null;
                localReady = opponentReady = false;
            }

            // The guest gets the message half a round trip later: wait that long so both start together.
            Send(new VersusMessage { Type = VersusMessage.GO });
            Task.Delay(TimeSpan.FromMilliseconds(Math.Min(RoundTripMs / 2, 1000))).ContinueWith(_ => go());
        }

        public void SendScore(VersusScore score) => Send(new VersusMessage { Type = VersusMessage.SCORE, Score = score });

        public void SendFinal(VersusScore score) => Send(new VersusMessage { Type = VersusMessage.FINAL, Score = score });

        public void Dispose()
        {
            lifetime.Cancel();
            nat?.Dispose();
            punching?.Dispose();
            udp?.Close();

            try
            {
                listener?.Stop();
            }
            catch
            {
            }

            connection?.Send(new VersusMessage { Type = VersusMessage.BYE });
            connection?.Dispose();
            partsAvailable.Release();
            Role = VersusRole.None;
        }
    }
}
