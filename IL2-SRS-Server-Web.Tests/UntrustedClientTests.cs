using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Hosting;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Network;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ciribob.IL2.SimpleRadio.Standalone.Server.Tests
{
    /// <summary>What one client sends, or doesn't read, must not stop the server for the others.</summary>
    [Collection(ServerCollection.Name)]
    public class UntrustedClientTests : IAsyncLifetime
    {
        private const int Sync = 2;
        private const int RadioUpdate = 3;
        private const int ClientDisconnect = 5;

        private readonly TempDirectory _data = new TempDirectory();
        private WebApplication _app;
        private int _srsPort;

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

        [Theory]
        [InlineData("1e999")]
        [InlineData("-1e999")]
        [InlineData("NaN")]
        public async Task FrequenciesThatAreNotNumbersAreNotPassedOn(string frequency)
        {
            using var bad = await ConnectAsync();
            await bad.SendAsync(Message(Sync, Guid(1), frequency, radios: 50));
            await bad.ReadAsync(Sync);

            using var other = await ConnectAsync();
            await other.SendAsync(Message(Sync, Guid(2)));
            var reply = await other.ReadAsync(Sync);
            var listed = Assert.Single(reply.GetProperty("Clients").EnumerateArray(),
                client => client.GetProperty("ClientGuid").GetString() == Guid(1));
            var radios = listed.GetProperty("GameState").GetProperty("radios");
            Assert.Equal(3, radios.GetArrayLength());
            Assert.Equal(0, radios[1].GetProperty("freq").GetDouble());

            // The others are told when it leaves.
            bad.Dispose();
            var left = await other.ReadAsync(ClientDisconnect);
            Assert.Equal(Guid(1), left.GetProperty("Client").GetProperty("ClientGuid").GetString());
        }

        [Fact]
        public async Task AClientThatDoesNotReadIsDisconnected()
        {
            using var stuck = await ConnectAsync(receiveBuffer: 4096);
            await stuck.SendAsync(Message(Sync, Guid(1)));
            using var other = await ConnectAsync();
            await other.SendAsync(Message(Sync, Guid(2)));
            await other.ReadAsync(Sync);

            // More than the limit and what the system's own buffers hold.
            var session = (SRSClientSession)_app.Services.GetRequiredService<ServerState>().GetClients()
                .Single(client => client.ClientGuid == Guid(1)).ClientSession;
            var line = Encoding.UTF8.GetBytes(new string(' ', 64 * 1024 - 1) + "\n");
            for (var i = 0; i < 64 * 16 && session.SendAsync(line); i++)
            {
            }

            var left = await other.ReadAsync(ClientDisconnect);
            Assert.Equal(Guid(1), left.GetProperty("Client").GetProperty("ClientGuid").GetString());
        }

        [Fact]
        public async Task AClientThatFloodsIsDisconnectedAndNotTheOthers()
        {
            using var other = await ConnectAsync();
            await other.SendAsync(Message(Sync, Guid(1)));
            await other.ReadAsync(Sync);

            // As many as may come at once are fine.
            using var busy = await ConnectAsync();
            await busy.SendAsync(Message(Sync, Guid(2)));
            await busy.SendAsync(Updates(SRSClientSession.MaxMessageBurst - 1));
            await busy.SendAsync(Message(Sync, Guid(2)));
            await busy.ReadAsync(Sync);
            await busy.ReadAsync(Sync);

            try
            {
                await busy.SendAsync(Updates(4 * SRSClientSession.MaxMessageBurst));
            }
            catch (IOException)
            {
                // Closed by the server while still sending.
            }

            var left = await other.ReadAsync(ClientDisconnect);
            Assert.Equal(Guid(2), left.GetProperty("Client").GetProperty("ClientGuid").GetString());
            await other.SendAsync(Message(Sync, Guid(1)));
            await other.ReadAsync(Sync);

            static string Updates(int count) => string.Join("\n", Enumerable.Range(0, count)
                .Select(i => Message(RadioUpdate, Guid(2), frequency: $"{(i % 2 + 1) * 1000000}.0")));
        }

        private static string Guid(int number) => "UntrustedClientTests_" + number;

        private static string Message(int type, string guid, string frequency = "1000000.0", int radios = 3)
        {
            var radio = $"{{\"freq\":{frequency},\"modulation\":1}}";
            return $"{{\"Version\":\"1.0.6.0\",\"ServerType\":\"IL2-SRS\",\"MsgType\":{type},\"Client\":{{\"ClientGuid\":\"{guid}\"," +
                   $"\"Name\":\"{new string('n', 128)}\",\"Coalition\":2,\"GameState\":{{\"coalition\":2,\"unitId\":1,\"vehicleId\":1," +
                   $"\"radios\":[{string.Join(",", Enumerable.Repeat(radio, radios))}]}}}}}}";
        }

        private async Task<Connection> ConnectAsync(int? receiveBuffer = null)
        {
            var tcp = new TcpClient();
            if (receiveBuffer != null)
            {
                tcp.ReceiveBufferSize = receiveBuffer.Value;
            }

            await tcp.ConnectAsync(IPAddress.Loopback, _srsPort, TestContext.Current.CancellationToken);
            return new Connection(tcp);
        }

        private sealed class Connection : IDisposable
        {
            private readonly TcpClient _tcp;
            private readonly StreamReader _reader;

            public Connection(TcpClient tcp)
            {
                _tcp = tcp;
                _reader = new StreamReader(tcp.GetStream(), Encoding.UTF8);
            }

            public async Task SendAsync(string json) => await _tcp.GetStream()
                .WriteAsync(Encoding.UTF8.GetBytes(json + "\n"), TestContext.Current.CancellationToken);

            /// <summary>The next message of a type; others before it are skipped.</summary>
            public async Task<JsonElement> ReadAsync(int type, int seconds = 5)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
                while (true)
                {
                    var line = await _reader.ReadLineAsync(timeout.Token);
                    Assert.NotNull(line);
                    using var message = JsonDocument.Parse(line);
                    if (message.RootElement.GetProperty("MsgType").GetInt32() == type)
                    {
                        return message.RootElement.Clone();
                    }
                }
            }

            public void Dispose() => _tcp.Dispose();
        }
    }
}
