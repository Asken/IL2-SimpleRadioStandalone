using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Ciribob.IL2.SimpleRadio.Standalone.Common;
using Ciribob.IL2.SimpleRadio.Standalone.Common.Network;
using Ciribob.IL2.SimpleRadio.Standalone.Common.Setting;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Access;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Plugins;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Settings;
using NetCoreServer;
using NLog;

namespace Ciribob.IL2.SimpleRadio.Standalone.Server.Network
{
    public partial class ServerSync : TcpServer
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        private readonly BanStore _banList;

        private readonly ConcurrentDictionary<string, SRClient> _clients;
        private readonly ServerEvents _events;
        private readonly ClientAccess _access;
        private readonly MutedClients _muted;

        internal ServerEvents Events => _events;

        private readonly ServerSettingsStore _serverSettings;
        private readonly CombatBoxCallsignProvider _callsignProvider;
        private readonly object _callsignRefreshLock = new object();
        private bool? _lastBroadcastPilotRosterAvailability;
        private Timer _callsignRefreshTimer;

        /// <summary>A client guid is 22 characters, as voice packets carry it; a longer one is refused.</summary>
        internal const int MaxClientGuidLength = 22;

        /// <summary>A longer client name is cut to this many characters before it is used or sent on.</summary>
        internal const int MaxClientNameLength = 128;

        /// <summary>The radios in a client's state: the intercom and two radios.</summary>
        internal const int RadioCount = 3;


        internal ServerSync(ConcurrentDictionary<string, SRClient> connectedClients, BanStore banList,
            ServerEvents events, ClientAccess access, MutedClients muted, int port) : base(IPAddress.Any, port)
        {
            _muted = muted;
            _clients = connectedClients;
            _banList = banList;
            _events = events;
            _access = access;
            _serverSettings = ServerSettingsStore.Instance;
            _callsignProvider = new CombatBoxCallsignProvider(_serverSettings);

            OptionKeepAlive = true;

            if (_serverSettings.GetServerSetting(ServerSettingsKeys.UPNP_ENABLED).BoolValue)
            {
                Logger.Warn("UPNP_ENABLED is set, but UPnP is not supported by this server. Forward the SRS port (TCP and UDP) on the host or router instead.");
            }

            _events.SettingsChanged += OnSettingsChanged;
            _access.RolesChanged += OnRolesChanged;
        }

        /// <summary>
        /// A connected client's roles changed (an admin edited its credential, or it was revoked or expired): its
        /// account changes with them, and every client is told.
        /// </summary>
        private void OnRolesChanged(ClientRolesChange change)
        {
            try
            {
                if (change?.ClientGuid == null)
                {
                    return;
                }

                lock (_rosterLock)
                {
                    if (!_clients.TryGetValue(change.ClientGuid, out var client) || client == null)
                    {
                        // A client that is connecting gets its account when it registers.
                        return;
                    }

                    var account = _access.VisibleAccount(change.Roles);
                    if (ClientAccount.AreEqual(client.Account, account))
                    {
                        return;
                    }

                    client.Account = account;
                    // Its roster assignment goes only to its own side, as in every other update.
                    BroadcastPlayer(client, NetworkMessage.MessageType.UPDATE);
                }

                _events.PublishClientsChanged();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Exception sending a client's changed account");
            }
        }

        private void OnSettingsChanged()
        {
            try
            {
                HandleServerSettingsMessage();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Exception Sending Server Settings ");
            }
        }

        protected override TcpSession CreateSession() { return new SRSClientSession(this, _banList); }

        protected override void OnError(SocketError error)
        {
            Logger.Error($"TCP SERVER ERROR: {error} ");
        }

        /// <summary>Binds the TCP listener; throws if the port is unavailable.</summary>
        public void StartListening()
        {
            OptionKeepAlive = true;
            Start();
            StartCallsignRefreshTimer();
        }

        public void HandleDisconnect(SRSClientSession state)
        {
            var guid = state?.SRSGuid;
            Logger.Info("Disconnecting Client: {0}", guid);

            if (guid != null)
            {
                // A reconnect registers on another thread while its old connection closes on this one: under the
                // roster lock the client is either removed before the new connection registers, or left to
                // the connection that took the guid over.
                lock (_rosterLock)
                {
                    // Removed only if this connection still owns the guid; a reconnect may have taken it over.
                    SRClient client = null;
                    if (_clients.TryGetValue(guid, out var registered) &&
                        ReferenceEquals(registered.ClientSession, state) &&
                        _clients.TryRemove(new KeyValuePair<string, SRClient>(guid, registered)))
                    {
                        client = registered;
                    }

                    // Its credential is free again; its roles are gone only if the client left.
                    _access.Release(state, guid, client != null);

                    if (client != null)
                    {
                        Logger.Info("Removed Disconnected Client: {0}", guid);
                        client.ClientSession = null;
                        _events.PublishClientDisconnected(client);

                        HandleClientDisconnect(state, client);
                    }
                }

                _events.PublishClientsChanged();
            }
            else
            {
                if (state != null)
                {
                    _access.Release(state, null, false);
                }

                Logger.Info("Removed Disconnected Unknown Client");
            }

        }



        public void HandleMessage(SRSClientSession state, NetworkMessage message)
        {
            try
            {
                Logger.Trace($"Received:  Msg - {message.MsgType} from {state.SRSGuid}");

                // What a connection still sends after the client reconnected on another one is not the client's
                // latest word.
                if (state.Replaced)
                {
                    return;
                }

                if (message.Client == null)
                {
                    Logger.Warn($"Ignoring {message.MsgType} message without client data from {state.SRSGuid}");
                    return;
                }

                // Only this server sets accounts: whatever a client sends in one is dropped before it is read.
                ClientAccount.RemoveClaims(message);

                // Every client is sent every other client's name: one client can't make that arbitrarily large.
                if (message.Client.Name != null && message.Client.Name.Length > MaxClientNameLength)
                {
                    message.Client.Name = message.Client.Name.Substring(0, MaxClientNameLength);
                }

                // The voice router reads every client's radios for every packet, and clients read the radios of
                // everyone they are sent without checking: a state without all of them gets the ones a client
                // starts with.
                if (message.Client.GameState != null && !HasAllRadios(message.Client.GameState.radios))
                {
                    message.Client.GameState.radios = new PlayerGameState().radios;
                }

                MakeRadiosSafe(message.Client.GameState?.radios);
                if (message.Client.GameState?.radios.Length > RadioCount)
                {
                    message.Client.GameState.radios = message.Client.GameState.radios[..RadioCount];
                }

                // A connection speaks only for the guid it registered; anything about another client is dropped.
                if (state.SRSGuid != null &&
                    !string.Equals(message.Client.ClientGuid, state.SRSGuid, StringComparison.Ordinal))
                {
                    if (!state.ReportedForeignGuid)
                    {
                        state.ReportedForeignGuid = true;
                        Logger.Warn($"Ignoring {message.MsgType} for client {message.Client.ClientGuid} from the connection of {state.SRSGuid} ({state.RemoteAddress}); further ones are dropped without logging");
                    }

                    return;
                }

                // The admission rules run before the roster lock is taken: they have a lock of their own, and a
                // refusal sent under that one may disconnect, which takes the roster lock.
                if (state.SRSGuid != null && (message.MsgType == NetworkMessage.MessageType.UPDATE ||
                                              message.MsgType == NetworkMessage.MessageType.RADIO_UPDATE) &&
                    !AdmitChange(state, message))
                {
                    return;
                }

                lock (_rosterLock)
                {
                    if (!state.IsConnected || !HandleConnectedClient(state, message))
                        return;

                    switch (message.MsgType)
                    {
                        case NetworkMessage.MessageType.PING:
                            break;
                        case NetworkMessage.MessageType.SYNC:
                            KeepRegisteredState(state, message);
                            HandlePlayerMessage(state, message);
                            break;
                        case NetworkMessage.MessageType.UPDATE:
                        case NetworkMessage.MessageType.RADIO_UPDATE:
                            HandlePlayerMessage(state, message);
                            break;
                        case NetworkMessage.MessageType.SERVER_SETTINGS:
                            HandleServerSettingsMessage();
                            break;
                        default:
                            Logger.Warn("Received unknown message type");
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Exception Handling Message " + ex.Message);
            }
        }

        /// <summary>True for the radios a client sends: the intercom and two radios, none of them missing.</summary>
        internal static bool HasAllRadios(RadioInformation[] radios)
        {
            return radios != null && radios.Length >= RadioCount && Array.TrueForAll(radios, radio => radio != null);
        }

        /// <summary>
        /// A frequency such as 1e999 is read as infinity, which isn't a JSON number: it is not passed on to the
        /// other clients, but becomes 0.
        /// </summary>
        private static void MakeRadiosSafe(RadioInformation[] radios)
        {
            foreach (var radio in radios ?? Array.Empty<RadioInformation>())
            {
                if (!double.IsFinite(radio.freq))
                {
                    radio.freq = 0;
                }
            }
        }

        private bool HandleConnectedClient(SRSClientSession state, NetworkMessage message)
        {
            if (state.SRSGuid != null)
            {
                return !state.Replaced && _clients.TryGetValue(state.SRSGuid, out var registered) &&
                       ReferenceEquals(registered.ClientSession, state);
            }

            return RegisterClient(state, message);
        }

        /// <summary>
        /// Registers the guid of a connection's first message to that connection. A guid already connected is
        /// taken over from a connection at the same address (the client reconnected before the server noticed the
        /// old connection had gone) and refused from any other address. The client's credential and the admission
        /// rules are checked before anyone hears of it.
        /// </summary>
        private bool RegisterClient(SRSClientSession state, NetworkMessage message)
        {
            var srClient = message.Client;
            if (string.IsNullOrEmpty(srClient.ClientGuid))
            {
                Logger.Warn($"Ignoring {message.MsgType} message without a client guid from {state.RemoteAddress}");
                state.Auth = null;
                return false;
            }

            if (srClient.ClientGuid.Length > MaxClientGuidLength)
            {
                Logger.Warn($"Disconnecting {state.RemoteAddress}: its client guid has {srClient.ClientGuid.Length} characters");
                _events.PublishConnectionRejected(state.RemoteAddress?.ToString(), "client id too long");
                state.Auth = null;
                state.Disconnect();
                return false;
            }

            SRSClientSession takeover = null;
            if (_clients.TryGetValue(srClient.ClientGuid, out var existing) &&
                existing.ClientSession is SRSClientSession owner && !ReferenceEquals(owner, state))
            {
                if (!Equals(owner.RemoteAddress, state.RemoteAddress))
                {
                    Logger.Warn($"Disconnecting {state.RemoteAddress}: client {srClient.ClientGuid} is already connected from another address");
                    _events.PublishConnectionRejected(state.RemoteAddress?.ToString(),
                        "client id already connected from another address");
                    state.Auth = null;
                    state.Disconnect();
                    return false;
                }

                // The same client again; its old connection is closed once this one is admitted.
                takeover = owner;
            }

            {
                var clientIp = (IPEndPoint)state.Socket.RemoteEndPoint;
                if (message.Version == null)
                {
                    Logger.Warn("Disconnecting Unversioned Client -  " + clientIp.Address + " " +
                                clientIp.Port);
                    _events.PublishConnectionRejected(clientIp.Address.ToString(), "no client version");
                    state.Disconnect();
                    return false;
                }

                //check server version and type
                if (message.ServerType == null || message.ServerType != "IL2-SRS")
                {
                    Logger.Warn("Disconnecting non IL2-SRS Client -  " + clientIp.Address + " " +
                                clientIp.Port);
                    _events.PublishConnectionRejected(clientIp.Address.ToString(), "not an IL2-SRS client");
                    state.Disconnect();
                    return false;

                }

                var clientVersion = Version.Parse(message.Version);
                var protocolVersion = Version.Parse(ReleaseMetadata.MinimumProtocolVersion);

                if (clientVersion < protocolVersion)
                {
                    Logger.Warn(
                        $"Disconnecting Unsupported  Client Version - Version {clientVersion} IP {clientIp.Address} Port {clientIp.Port}");
                    _events.PublishConnectionRejected(clientIp.Address.ToString(),
                        $"client version {clientVersion} is older than the minimum {protocolVersion}");
                    HandleVersionMismatch(state);

                    //close socket after
                    state.Disconnect();

                    return false;
                }

                // Credential and admission rules: a refused client is disconnected before the SYNC reply and
                // before other clients are told about it.
                var admission = _access.Admit(state, srClient, takeover);
                if (!admission.Allowed)
                {
                    state.Disconnect();
                    return false;
                }

                srClient.ClientSession = state;
                // A mute outlasts the connection it was set on.
                srClient.Muted = _muted.IsMuted(srClient.ClientGuid, state.RemoteAddress, srClient.Name);
                srClient.Account = _access.VisibleAccount(admission.Roles);
                UpdateAssignment(srClient);

                // add to proper list
                _clients[srClient.ClientGuid] = srClient;

                state.SRSGuid = srClient.ClientGuid;
                state.Client = srClient;
                Logger.Debug($"Client connected: {state.SRSGuid} ({srClient.Name}) from {clientIp}");

                if (takeover != null)
                {
                    // The old connection is closed now that the guid belongs to this one, so its disconnect
                    // finds nothing to remove or announce: the client stays connected.
                    Logger.Info($"Client {srClient.ClientGuid} reconnected from {state.RemoteAddress}; closing its previous connection");
                    takeover.Replaced = true;
                    takeover.Disconnect();
                }

                _events.PublishClientConnected(srClient, clientIp.Address.ToString());
                _access.PublishAdmitted(srClient, state.RemoteAddress?.ToString(), admission);
                _events.PublishClientsChanged();
            }

            return true;
        }

        /// <summary>
        /// Runs the admission rules on an UPDATE or RADIO_UPDATE that changes the client's name or coalition,
        /// before it is applied. A refused change disconnects the client without being applied or sent to others.
        /// </summary>
        private bool AdmitChange(SRSClientSession state, NetworkMessage message)
        {
            if (!_clients.TryGetValue(message.Client.ClientGuid, out var client) || client == null ||
                ReferenceEquals(client, message.Client))
            {
                return true;
            }

            if (_access.AdmitChange(state, client, message.Client.Name, message.Client.Coalition))
            {
                return true;
            }

            state.Disconnect();
            return false;
        }

        /// <summary>
        /// A SYNC after the first asks for the roster and changes nothing: a name or coalition changes only by an
        /// UPDATE or RADIO_UPDATE, which the admission rules check.
        /// </summary>
        private void KeepRegisteredState(SRSClientSession state, NetworkMessage message)
        {
            if (!_clients.TryGetValue(state.SRSGuid, out var client) || ReferenceEquals(client, message.Client))
            {
                return;
            }

            message.Client.Name = client.Name;
            message.Client.Coalition = client.Coalition;
            message.Client.Seat = client.Seat;
            message.Client.GameState = null;
        }

        /// <summary>A client that sent Auth learns what came of it in its first SYNC; others get it unchanged.</summary>
        partial void CompleteRoster(SRSClientSession session, ref string roster)
        {
            var authResult = session.TakePendingAuthResult();
            if (authResult != null)
            {
                roster = ClientAuthResult.AppendTo(roster, authResult);
            }
        }

        private void HandleServerSettingsMessage()
        {
            //send server settings
            var replyMessage = new NetworkMessage
            {
                MsgType = NetworkMessage.MessageType.SERVER_SETTINGS,
                ServerSettings = GetSyncedServerSettings()
            };

            Multicast(replyMessage.Encode());
            _lastBroadcastPilotRosterAvailability = _callsignProvider.IsAvailable;

        }

        private Dictionary<string, string> GetSyncedServerSettings()
        {
            var settings = _serverSettings.ToDictionary();
            SyncedServerSettingsFilter.RemoveServerOnlySettings(settings);
            settings[ServerSettingsKeys.PILOT_ROSTER_DATA_AVAILABLE.ToString()] =
                _callsignProvider.IsAvailable.ToString();
            // Clients show their RCI status bar when this server vouches for RCI controllers.
            settings[ServerSettingsKeys.RCI_AVAILABLE.ToString()] =
                _access.IsVisibleRole(ClientAccount.RciRoleId).ToString();
            settings[ServerSettingsKeys.RADIO_COLLISION_EFFECTS.ToString()] = _serverSettings
                .GetGeneralSetting(ServerSettingsKeys.RADIO_COLLISION_EFFECTS)
                .StringValue;
            // Shared names plus the Allied and Axis names; each client shows its own coalition's names.
            _serverSettings.GetChannelNameSet().AddSyncedSettings(settings);
            return settings;
        }

        private void HandleVersionMismatch(SRSClientSession session)
        {
            //send server settings
            var replyMessage = new NetworkMessage
            {
                MsgType = NetworkMessage.MessageType.VERSION_MISMATCH,
            };
            session.Send(replyMessage.Encode());
        }

        private void NotifyPlayerChanged(SRClient client, string previousName, int previousCoalition, PlayerGameState previousState)
        {
            _events.PublishClientUpdated(client, previousName, previousCoalition, previousState);
            if (previousName != client.Name || previousCoalition != client.Coalition)
                _events.PublishClientsChanged();
        }

        private void HandleClientDisconnect(SRSClientSession srsSession, SRClient client)
        {
            var message = new NetworkMessage()
            {
                Client = new SRClient { ClientGuid = client.ClientGuid },
                MsgType = NetworkMessage.MessageType.CLIENT_DISCONNECT
            };

            MulticastAllExeceptOne(message.Encode(), srsSession.Id);
            try
            {
                srsSession.Dispose();
            }
            catch (Exception) { }
          
        }


        private void StartCallsignRefreshTimer()
        {
            _callsignRefreshTimer?.Dispose();
            _callsignRefreshTimer = new Timer(
                RefreshAssignedCallsignsAndBroadcastChanges,
                null,
                TimeSpan.Zero,
                TimeSpan.FromSeconds(1));
        }

        private void RefreshAssignedCallsignsAndBroadcastChanges(object state)
        {
            if (!Monitor.TryEnter(_callsignRefreshLock))
                return;
            try
            {
                _callsignProvider.RefreshIfNeeded();
                lock (_rosterLock)
                {
                    var changed = 0;
                    foreach (var entry in _clients)
                    {
                        if (!UpdateAssignment(entry.Value))
                            continue;

                        BroadcastPlayer(entry.Value, NetworkMessage.MessageType.UPDATE, assignmentOnly: true);
                        changed++;
                    }

                    if (changed > 0)
                    {
                        Logger.Info($"Updated roster assignments for {changed} client(s)");
                        _events.PublishClientsChanged();
                    }

                    if (_lastBroadcastPilotRosterAvailability != _callsignProvider.IsAvailable)
                    {
                        HandleServerSettingsMessage();
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Exception refreshing assigned callsigns");
            }
            finally
            {
                Monitor.Exit(_callsignRefreshLock);
            }
        }

        public void RequestStop()
        {
            try
            {
                _callsignRefreshTimer?.Dispose();
                _callsignRefreshTimer = null;
                _events.SettingsChanged -= OnSettingsChanged;
                _access.RolesChanged -= OnRolesChanged;
            }
            catch
            {
            }

            try
            {
                DisconnectAll();
                Stop();
                _clients.Clear();
                _access.ReleaseAll();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Exception stopping the TCP server");
            }
        }
    }
}
