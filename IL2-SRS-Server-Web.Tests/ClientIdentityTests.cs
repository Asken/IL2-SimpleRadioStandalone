using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ciribob.IL2.SimpleRadio.Standalone.Common;
using Ciribob.IL2.SimpleRadio.Standalone.Common.Network;
using Ciribob.IL2.SimpleRadio.Standalone.Common.Setting;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Hosting;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Network;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using NLog;
using NLog.Config;
using NLog.Targets;
using Xunit;

namespace Ciribob.IL2.SimpleRadio.Standalone.Server.Tests
{
    /// <summary>
    /// A guid belongs to the connection that registered it: other connections can't change that client, take its
    /// guid from another address, or send or receive voice with it from another address.
    /// </summary>
    [Collection(ServerCollection.Name)]
    public class ClientIdentityTests : IAsyncLifetime
    {
        private const string PilotGuid = "IdentityTestPilot00001";
        private const string OtherGuid = "IdentityTestOther00001";
        private const string WatcherGuid = "IdentityTestWatch00001";

        // Another loopback address, so a client can come "from elsewhere" on one machine.
        private static readonly IPAddress Elsewhere = IPAddress.Parse("127.0.0.2");

        private readonly TempDirectory _data = new TempDirectory();
        private WebApplication _app;
        private int _srsPort;

        private ServerState State => _app.Services.GetRequiredService<ServerState>();

        public async ValueTask InitializeAsync()
        {
            _srsPort = ServerEndToEndTests.FindFreePort();
            ServerPaths.UseDataDirectory(_data.Path);
            _app = Program.BuildApp(StartupArguments.Parse(new[]
            {
                "--urls=http://127.0.0.1:0",
                "--SRS_ADMIN_PASSWORD=correct-horse",
                "--SRS_SERVER_PORT=" + _srsPort
            }));
            await _app.StartAsync(TestContext.Current.CancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            if (_app != null)
            {
                await _app.StopAsync();
                await _app.DisposeAsync();
            }

            _data.Dispose();
        }

        [Fact]
        public async Task RosterAssignmentsArePrivateOnSyncAndLiveUpdates()
        {
            var settings = ServerSettingsStore.Instance;
            Assert.Null(settings.Set(ServerSettingsKeys.ALLOW_LOCAL_STATUS_API, "false"));
            Assert.Null(settings.Set(ServerSettingsKeys.COALITION_AUDIO_SECURITY, "false"));
            Assert.Null(settings.Set(ServerSettingsKeys.ASSIGNED_CALLSIGNS_JSON_FILE, "pilots.json"));
            var file = _data.File("pilots.json");
            const string roster = """
                {"players":[
                  {"name":"Pilot","coalitionCode":1,"callsign":"EAGLE","Vehicle":"Mosquito","Airfield":"Bierset"},
                  {"name":"Other","coalitionCode":1,"callsign":"OWL","Vehicle":"Tempest","Airfield":"Arnhem"},
                  {"name":"Other","coalitionCode":2,"callsign":"RAVEN","Vehicle":"Ju 88","Airfield":"Bonn"}
                ]}
                """;
            File.WriteAllText(file, roster);
            using var pilot = await Connect(PilotGuid, "Pilot", 1);
            using var other = await Connect(OtherGuid, "Other", 2);
            await WaitFor(() => Client(PilotGuid)?.AssignedAirfield == "Bierset" &&
                                Client(OtherGuid)?.AssignedAirfield == "Bonn");

            using var observer = await Open(IPAddress.Loopback);
            await observer.Send(Sync(WatcherGuid, "Observer", 0));
            var neutral = await observer.ReadType(2);
            AssertPrivate(FindPlayer(neutral, PilotGuid));
            AssertPrivate(FindPlayer(neutral, OtherGuid));

            await observer.Send(Update(0, WatcherGuid, "Observer", 1));
            var allied = await observer.ReadType(2);
            AssertAssignment(FindPlayer(allied, PilotGuid), "EAGLE", "Mosquito", "Bierset");
            AssertPrivate(FindPlayer(allied, OtherGuid));

            await pilot.Send(RadioUpdate(PilotGuid, "Pilot", 1, TunedState));
            var radio = (await observer.ReadType(3)).GetProperty("Client");
            AssertAssignment(radio, "EAGLE", "Mosquito", "Bierset");
            var enemyRadio = (await other.ReadType(3)).GetProperty("Client");
            AssertPrivate(enemyRadio);
            Assert.Equal("Pilot", enemyRadio.GetProperty("Name").GetString());
            Assert.Equal(1, enemyRadio.GetProperty("Coalition").GetInt32());
            Assert.True(enemyRadio.TryGetProperty("GameState", out _));

            // A side change replaces cached entries even when radio updates are disabled.
            Assert.Null(settings.Set(ServerSettingsKeys.SHOW_TUNED_COUNT, "false"));
            await observer.Send(RadioUpdate(WatcherGuid, "Observer", 2, TunedState));
            var axis = await observer.ReadType(2);
            AssertPrivate(FindPlayer(axis, PilotGuid));
            AssertAssignment(FindPlayer(axis, OtherGuid), "RAVEN", "Ju 88", "Bonn");

            await other.Send(Update(0, OtherGuid, "Other", 2));
            AssertAssignment(await observer.ReadPlayer(OtherGuid), "RAVEN", "Ju 88", "Bonn");
            File.WriteAllText(file, roster.Replace("Bonn", "Koblenz"));
            AssertAssignment(await observer.ReadPlayer(OtherGuid), "RAVEN", "Ju 88", "Koblenz");
            Assert.Equal("Koblenz", Client(OtherGuid).AssignedAirfield);
            foreach (var update in await pilot.ReadAvailable())
                if (update.TryGetProperty("Client", out var player) && player.GetProperty("ClientGuid").GetString() == OtherGuid)
                    AssertPrivate(player);

            File.WriteAllText(file, """{"players":[]}""");
            AssertAssignment(await observer.ReadPlayer(OtherGuid), "", "", "");
            File.WriteAllText(file, roster);
            AssertAssignment(await observer.ReadPlayer(OtherGuid), "RAVEN", "Ju 88", "Bonn");

            // The subject changes side. Its former teammates must receive a clearing update,
            // not the new side's assignment, even when the radio state itself hasn't changed.
            await other.Send(Update(0, OtherGuid, "Other", 1));
            var formerTeammate = await observer.ReadPlayer(OtherGuid);
            Assert.Equal(1, formerTeammate.GetProperty("Coalition").GetInt32());
            AssertPrivate(formerTeammate);
            AssertAssignment(await pilot.ReadPlayer(OtherGuid), "OWL", "Tempest", "Arnhem");
            await observer.Send(Update(0, WatcherGuid, "Observer", 0));
            AssertPrivate(FindPlayer(await observer.ReadType(2), OtherGuid));
            other.Dispose();
            AssertPrivate((await observer.ReadType(5)).GetProperty("Client"));
        }

        private static JsonElement FindPlayer(JsonElement sync, string guid) =>
            sync.GetProperty("Clients").EnumerateArray().Single(p => p.GetProperty("ClientGuid").GetString() == guid);

        private static void AssertPrivate(JsonElement player)
        {
            Assert.False(player.TryGetProperty("AssignedCallsign", out _));
            Assert.False(player.TryGetProperty("AssignedVehicle", out _));
            Assert.False(player.TryGetProperty("AssignedAirfield", out _));
        }

        private static void AssertAssignment(JsonElement player, string callsign, string vehicle, string airfield)
        {
            Assert.Equal(callsign, player.GetProperty("AssignedCallsign").GetString());
            Assert.Equal(vehicle, player.GetProperty("AssignedVehicle").GetString());
            Assert.Equal(airfield, player.GetProperty("AssignedAirfield").GetString());
        }

        [Fact]
        public async Task AConnectionCannotChangeAnotherClient()
        {
            using var pilot = await Connect(PilotGuid, "Pilot", 1);
            using var other = await Connect(OtherGuid, "Other", 2);

            await other.Send(Update(0, PilotGuid, "Hijacked", 2));
            await other.Send(Update(3, PilotGuid, "Hijacked", 2));
            // The other connection's own update still works, and arrives after the dropped ones.
            await other.Send(Update(0, OtherGuid, "Other renamed", 2));

            await WaitFor(() => Client(OtherGuid)?.Name == "Other renamed");
            var client = Client(PilotGuid);
            Assert.Equal("Pilot", client.Name);
            Assert.Equal(1, client.Coalition);
            Assert.Equal(2, State.GetClients().Count);
        }

        [Fact]
        public async Task AConnectedGuidIsRefusedFromAnotherAddress()
        {
            using var pilot = await Connect(PilotGuid, "Pilot", 1);

            using var impostor = await Open(Elsewhere);
            await impostor.Send(Sync(PilotGuid, "Impostor", 2));

            Assert.True(await impostor.IsClosed());
            Assert.Equal("Pilot", Client(PilotGuid).Name);
            Assert.False(await pilot.IsClosed(TimeSpan.FromMilliseconds(300)));
        }

        [Fact]
        public async Task AReconnectFromTheSameAddressTakesOverTheGuid()
        {
            using var watcher = await Connect(OtherGuid, "Watcher", 1);
            using var first = await Connect(PilotGuid, "Pilot", 1);

            using var second = await Connect(PilotGuid, "Pilot", 1);

            Assert.True(await first.IsClosed());
            var client = Client(PilotGuid);
            Assert.Same(client.ClientSession, State.GetClients().Single(c => c.ClientGuid == PilotGuid).ClientSession);
            await second.Send(Update(0, PilotGuid, "Pilot again", 1));
            await WaitFor(() => Client(PilotGuid)?.Name == "Pilot again");

            // The old connection closing doesn't remove the client, nor tell others it left.
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.NotNull(Client(PilotGuid));
            Assert.DoesNotContain(await watcher.ReadAvailable(), m => m.GetProperty("MsgType").GetInt32() == 5);
        }

        [Fact]
        public async Task UdpForAGuidIsOnlyAcceptedFromItsConnectionsAddress()
        {
            using var pilot = await Connect(PilotGuid, "Pilot", 1);
            var server = new IPEndPoint(IPAddress.Loopback, _srsPort);
            var token = TestContext.Current.CancellationToken;

            using (var elsewhere = new UdpClient(new IPEndPoint(Elsewhere, 0)))
            {
                await elsewhere.SendAsync(Encoding.ASCII.GetBytes(PilotGuid), server, token);
                Assert.Null(await Receive(elsewhere, TimeSpan.FromMilliseconds(500)));
                Assert.Null(Client(PilotGuid).VoipPort);

                // Voice also tells the server where to send the client's voice; from elsewhere it is ignored.
                await elsewhere.SendAsync(VoicePacket(PilotGuid), server, token);
                await Task.Delay(300, token);
                Assert.Null(Client(PilotGuid).VoipPort);
            }

            using (var own = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                await own.SendAsync(VoicePacket(PilotGuid), server, token);
                await WaitFor(() => Client(PilotGuid).VoipPort != null);

                await own.SendAsync(Encoding.ASCII.GetBytes(PilotGuid), server, token);
                Assert.Equal(PilotGuid, Encoding.ASCII.GetString(await Receive(own, TimeSpan.FromSeconds(5))));
            }
        }

        [Fact]
        public async Task VoiceFromAnotherAddressThanTheConnectionIsLoggedOnce()
        {
            using var pilot = await Connect(PilotGuid, "Pilot", 1);
            var server = new IPEndPoint(IPAddress.Loopback, _srsPort);
            var token = TestContext.Current.CancellationToken;

            var log = new MemoryTarget("voice-from-elsewhere") { Layout = "${level}|${message}" };
            var rule = new LoggingRule("*", NLog.LogLevel.Warn, log);
            var previous = LogManager.Configuration;
            var configuration = previous ?? new LoggingConfiguration();
            configuration.LoggingRules.Add(rule);
            LogManager.Configuration = configuration;
            try
            {
                using var elsewhere = new UdpClient(new IPEndPoint(Elsewhere, 0));
                await elsewhere.SendAsync(Encoding.ASCII.GetBytes(PilotGuid), server, token);
                await elsewhere.SendAsync(VoicePacket(PilotGuid), server, token);
                await elsewhere.SendAsync(VoicePacket(PilotGuid), server, token);

                // Voice from the connection's own address is handled after the ones above.
                using var own = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                await own.SendAsync(VoicePacket(PilotGuid), server, token);
                await WaitFor(() => Client(PilotGuid).VoipPort != null);

                var warning = Assert.Single(log.Logs, line => line.Contains("Dropping voice", StringComparison.Ordinal));
                Assert.StartsWith("Warn|", warning);
                Assert.Contains(PilotGuid, warning);
                Assert.Contains(Elsewhere.ToString(), warning);
            }
            finally
            {
                configuration.LoggingRules.Remove(rule);
                LogManager.Configuration = previous;
            }
        }

        [Fact]
        public async Task ReconnectingWhileTheOldConnectionClosesLeavesTheClientConnected()
        {
            using var watcher = await Connect(OtherGuid, "Watcher", 1);

            // Each connection registers the guid while the one before it is still sending and then closes, so the
            // server handles the takeover, the old connection's messages and its disconnect at the same time, on
            // different threads. Other clients doing the same keep those threads busy.
            async Task<SrsConnection> Reconnect(string guid, int times)
            {
                var connection = await Connect(guid, "Pilot", 1);
                for (var i = 0; i < times; i++)
                {
                    var previous = connection;
                    var closing = Task.Run(async () =>
                    {
                        try
                        {
                            for (var sent = 0; sent < 20; sent++)
                            {
                                await previous.Send(Update(1, guid, "Pilot", 1));
                            }
                        }
                        catch (IOException)
                        {
                            // The server closed it first.
                        }

                        previous.Dispose();
                    }, TestContext.Current.CancellationToken);
                    connection = await Connect(guid, "Pilot", 1);
                    await closing;
                }

                return connection;
            }

            var others = Enumerable.Range(0, 3)
                .Select(n => Reconnect("IdentityTestRacer0000" + n, 300))
                .ToArray();
            var current = await Reconnect(PilotGuid, 300);
            foreach (var other in await Task.WhenAll(others))
            {
                other.Dispose();
            }

            await WaitFor(() => State.GetClients().Count == 2);

            using (current)
            {
                // The guid ends up with the last connection, which is the one the server listens to.
                await current.Send(Update(0, PilotGuid, "Pilot after reconnecting", 1));
                await WaitFor(() => Client(PilotGuid)?.Name == "Pilot after reconnecting");
                Assert.Equal(2, State.GetClients().Count);
            }

            // And it leaves with that connection.
            await WaitFor(() => Client(PilotGuid) == null);
            Assert.Single(State.GetClients());
        }

        private SRClient Client(string guid) => State.GetClients().SingleOrDefault(c => c.ClientGuid == guid);

        private static string Sync(string guid, string name, int coalition) =>
            "{\"ServerType\":\"IL2-SRS\",\"Version\":\"1.0.5.1\",\"MsgType\":2,\"Client\":{\"ClientGuid\":\"" + guid +
            "\",\"Name\":\"" + name + "\",\"Coalition\":" + coalition + "}}";

        /// <summary>An UPDATE (0), PING (1) or RADIO_UPDATE (3) about <paramref name="guid"/>.</summary>
        private static string Update(int type, string guid, string name, int coalition) =>
            "{\"ServerType\":\"IL2-SRS\",\"Version\":\"1.0.5.1\",\"MsgType\":" + type + ",\"Client\":{\"ClientGuid\":\"" +
            guid + "\",\"Name\":\"" + name + "\",\"Coalition\":" + coalition + "}}";

        /// <summary>A game state with the intercom, radio 1 on 251 MHz (AM) and radio 2 off.</summary>
        private const string TunedState =
            "{\"radios\":[{\"freq\":10000.0,\"modulation\":2},{\"freq\":251000000.0,\"modulation\":0}," +
            "{\"freq\":252000000.0,\"modulation\":3}],\"unitId\":1}";

        /// <summary>A RADIO_UPDATE (3) about <paramref name="guid"/> with a game state.</summary>
        private static string RadioUpdate(string guid, string name, int coalition, string gameState) =>
            Update(3, guid, name, coalition).Replace("\"Coalition\":" + coalition + "}",
                "\"Coalition\":" + coalition + ",\"GameState\":" + gameState + "}");

        private static byte[] VoicePacket(string guid)
        {
            var guidBytes = Encoding.ASCII.GetBytes(guid);
            return new UDPVoicePacket
            {
                AudioPart1Bytes = new byte[] { 1, 2, 3, 4 },
                AudioPart1Length = 4,
                Frequencies = new[] { 251e6 },
                Modulations = new[] { (byte)RadioInformation.Modulation.AM },
                UnitId = 1,
                GuidBytes = guidBytes,
                OriginalClientGuidBytes = guidBytes,
                PacketNumber = 1
            }.EncodePacket();
        }

        private static async Task<byte[]> Receive(UdpClient udp, TimeSpan wait)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(wait);
            try
            {
                return (await udp.ReceiveAsync(timeout.Token)).Buffer;
            }
            catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        private static async Task WaitFor(Func<bool> condition)
        {
            for (var i = 0; i < 100 && !condition(); i++)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            Assert.True(condition());
        }

        private async Task<SrsConnection> Open(IPAddress from)
        {
            var tcp = new TcpClient(new IPEndPoint(from, 0));
            await tcp.ConnectAsync(IPAddress.Loopback, _srsPort, TestContext.Current.CancellationToken);
            return new SrsConnection(tcp);
        }

        /// <summary>Connects from 127.0.0.1 and waits for the server's SYNC reply.</summary>
        private async Task<SrsConnection> Connect(string guid, string name, int coalition)
        {
            var connection = await Open(IPAddress.Loopback);
            await connection.Send(Sync(guid, name, coalition));
            JsonElement message;
            do
            {
                message = await connection.Read(TimeSpan.FromSeconds(5));
            } while (message.GetProperty("MsgType").GetInt32() != 2);

            await WaitFor(() => State.GetClients().Any(c => c.ClientGuid == guid && ReferenceEquals(
                c.ClientSession, State.GetClients().Single(x => x.ClientGuid == guid).ClientSession)));
            return connection;
        }

        private sealed class SrsConnection : IDisposable
        {
            private readonly TcpClient _tcp;
            private readonly StreamReader _reader;
            private Task<string> _pending;

            public SrsConnection(TcpClient tcp)
            {
                _tcp = tcp;
                _reader = new StreamReader(tcp.GetStream(), Encoding.UTF8);
            }

            public async Task Send(string json)
            {
                var bytes = Encoding.UTF8.GetBytes(json + "\n");
                await _tcp.GetStream().WriteAsync(bytes, TestContext.Current.CancellationToken);
            }

            private async Task<(bool Done, string Line)> ReadLine(TimeSpan wait)
            {
                _pending ??= _reader.ReadLineAsync();
                var finished = await Task.WhenAny(_pending, Task.Delay(wait, TestContext.Current.CancellationToken));
                if (finished != _pending)
                {
                    return (false, null);
                }

                string line;
                try
                {
                    line = await _pending;
                }
                catch (IOException)
                {
                    line = null;
                }

                _pending = null;
                return (true, line);
            }

            public async Task<JsonElement> Read(TimeSpan wait)
            {
                var (done, line) = await ReadLine(wait);
                Assert.True(done, "No message arrived.");
                Assert.NotNull(line);
                return JsonDocument.Parse(line).RootElement.Clone();
            }

            public async Task<JsonElement> ReadType(int type)
            {
                JsonElement message;
                do
                {
                    message = await Read(TimeSpan.FromSeconds(5));
                } while (message.GetProperty("MsgType").GetInt32() != type);
                return message;
            }

            public async Task<JsonElement> ReadPlayer(string guid)
            {
                JsonElement player;
                do
                {
                    player = (await ReadType(0)).GetProperty("Client");
                } while (player.GetProperty("ClientGuid").GetString() != guid);
                return player;
            }

            /// <summary>The messages that arrive within a short time.</summary>
            public async Task<JsonElement[]> ReadAvailable()
            {
                var messages = new System.Collections.Generic.List<JsonElement>();
                while (true)
                {
                    var (done, line) = await ReadLine(TimeSpan.FromMilliseconds(200));
                    if (!done || line == null)
                    {
                        return messages.ToArray();
                    }

                    messages.Add(JsonDocument.Parse(line).RootElement.Clone());
                }
            }

            /// <summary>True when the server closes the connection within the wait (default 5 s).</summary>
            public async Task<bool> IsClosed(TimeSpan? wait = null)
            {
                var until = DateTime.UtcNow + (wait ?? TimeSpan.FromSeconds(5));
                while (DateTime.UtcNow < until)
                {
                    var (done, line) = await ReadLine(until - DateTime.UtcNow);
                    if (done && line == null)
                    {
                        return true;
                    }
                }

                return false;
            }

            public void Dispose()
            {
                _tcp.Dispose();
            }
        }
    }
}
