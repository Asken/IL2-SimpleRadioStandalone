using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Ciribob.IL2.SimpleRadio.Standalone.Common.Network;
using NetCoreServer;
using Newtonsoft.Json;
using NLog;

namespace Ciribob.IL2.SimpleRadio.Standalone.Server.Network
{
    public class SRSClientSession : TcpSession
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        /// <summary>
        /// The most characters one message (a line) may have. The largest a client sends, a radio update, is a
        /// few thousand; a connection that sends more than this without ending the line is closed.
        /// </summary>
        internal const int MaxMessageLength = 64 * 1024;

        /// <summary>
        /// The most bytes that may wait to be sent to a client. One that reads too slowly, or not at all, is
        /// disconnected when more do. The list of some hundreds of clients, the largest message, is well below it.
        /// </summary>
        internal const long MaxPendingBytes = 5 * 1024 * 1024;

        /// <summary>
        /// The system's receive buffer for a connection. It bounds what is read, and so decoded and kept, at once:
        /// the session's own buffer grows to what a read can fill.
        /// </summary>
        private const int ReceiveBufferBytes = 64 * 1024;

        /// <summary>
        /// The messages a second a connection may send over time. What it sends goes to every other client, so one
        /// that floods would leave them too far behind, and they would be disconnected instead of it. A client
        /// sends a few a second at most.
        /// </summary>
        internal const int MaxMessagesPerSecond = 500;

        /// <summary>The messages a connection may send at once, such as after its network was held up.</summary>
        internal const int MaxMessageBurst = 1000;

        private double _messageAllowance = MaxMessageBurst;
        private long _allowanceTimestamp = Stopwatch.GetTimestamp();

        private int _tooSlow;

        private readonly BanStore _banList;

        // Received data string.
        private readonly StringBuilder _receiveBuffer = new StringBuilder();

        /// <summary>The guid this connection registered; null until it has, and not changed after.</summary>
        public string SRSGuid { get; set; }

        /// <summary>
        /// Set when the client reconnected and its guid went to the new connection. This one is being closed,
        /// and what it still sends is ignored.
        /// </summary>
        internal volatile bool Replaced;

        /// <summary>
        /// The client's address, as bans see it (IPv4-mapped addresses as IPv4); set when it connects. Voice for
        /// the client's guid is accepted only from this address.
        /// </summary>
        public IPAddress RemoteAddress { get; private set; }

        /// <summary>Set once a message for another client's guid has been dropped and logged, so it is logged once.</summary>
        internal bool ReportedForeignGuid { get; set; }

        /// <summary>Set once voice for this client from another address has been dropped and logged, so it is logged once.</summary>
        internal bool ReportedVoiceFromElsewhere { get; set; }

        public SRSClientSession(ServerSync server, BanStore banList) : base(server)
        {
            _banList = banList;
        }

        /// <summary>
        /// Queues data for the client, unless too much is waiting already. Checked here and not when a send
        /// completes: to a client that doesn't read, none does.
        /// </summary>
        public override bool SendAsync(byte[] buffer, long offset, long size)
        {
            if (Volatile.Read(ref _tooSlow) != 0)
            {
                return false;
            }

            var queued = base.SendAsync(buffer, offset, size);
            if (BytesPending + BytesSending > MaxPendingBytes && Interlocked.Exchange(ref _tooSlow, 1) == 0)
            {
                Logger.Warn($"Disconnecting {RemoteAddress} ({SRSGuid ?? "not registered"}): more than {MaxPendingBytes / (1024 * 1024)} MB is waiting to be sent to it");
                // Not on this thread: it may be sending to all clients, and a disconnect sends to them too.
                ThreadPool.QueueUserWorkItem(_ => Guard("disconnecting a slow client", () => Disconnect()));
            }

            return queued;
        }

        /// <summary>
        /// Runs a handler of this connection. They are called on threads of the pool, where an exception nobody
        /// catches ends the whole server; here it costs this connection at most. True when there was none.
        /// </summary>
        private bool Guard(string what, Action handler)
        {
            try
            {
                handler();
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"Exception {what} ({RemoteAddress}, {SRSGuid ?? "not registered"})");
                return false;
            }
        }

        protected override void OnConnected()
        {
            if (!Guard("accepting a connection", HandleConnected))
            {
                Disconnect();
            }
        }

        private void HandleConnected()
        {
            Socket.ReceiveBufferSize = ReceiveBufferBytes;
            var clientIp = (IPEndPoint)Socket.RemoteEndPoint;
            RemoteAddress = BanStore.Normalize(clientIp.Address);

            if (_banList.Contains(clientIp.Address))
            {
                Logger.Warn("Disconnecting Banned Client -  " + clientIp.Address + " " + clientIp.Port);
                ((ServerSync)Server).Events.PublishConnectionRejected(clientIp.Address.ToString(), "banned");

                Disconnect();
            }
        }

        protected override void OnDisconnected()
        {
            // The buffer is left alone: a reconnect closes this connection from another thread, while this one
            // may still be reading into it.
            Guard("closing a connection", () => ((ServerSync)Server).HandleDisconnect(this));
        }

        /// <summary>Counts one message; false when the connection sends more than it may.</summary>
        private bool TryUseMessageAllowance()
        {
            var now = Stopwatch.GetTimestamp();
            _messageAllowance = Math.Min(MaxMessageBurst, _messageAllowance +
                Stopwatch.GetElapsedTime(_allowanceTimestamp, now).TotalSeconds * MaxMessagesPerSecond);
            _allowanceTimestamp = now;
            if (_messageAllowance < 1)
            {
                return false;
            }

            _messageAllowance--;
            return true;
        }

        /// <summary>
        /// The complete messages in the buffer, which keeps only the unfinished line after them. When the
        /// connection is to be closed, <paramref name="refusal"/> says why: a line longer than
        /// <see cref="MaxMessageLength"/>, or too many of them.
        /// </summary>
        private void TakeMessages(out List<NetworkMessage> messages, out string refusal)
        {
            refusal = null;
            messages = new List<NetworkMessage>();
            var content = _receiveBuffer.ToString();
            var start = 0;
            int end;
            while ((end = content.IndexOf('\n', start)) >= 0)
            {
                var length = end - start;
                if (length > MaxMessageLength)
                {
                    refusal = "message too long";
                    return;
                }

                if (!TryUseMessageAllowance())
                {
                    refusal = "too many messages";
                    return;
                }

                var json = content.Substring(start, length).Trim();
                start = end + 1;
                if (json.Length == 0)
                {
                    continue;
                }

                try
                {
                    var networkMessage = JsonConvert.DeserializeObject<NetworkMessage>(json);
                    if (networkMessage != null)
                    {
                        messages.Add(networkMessage);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, $"Unable to process JSON: \n {json}");
                }
            }

            _receiveBuffer.Remove(0, start);
            if (_receiveBuffer.Length > MaxMessageLength)
            {
                refusal = "message too long";
            }
        }

        protected override void OnReceived(byte[] buffer, long offset, long size)
        {
            if (!Guard("reading from a connection", () => HandleReceived(buffer, offset, size)))
            {
                Disconnect();
            }
        }

        private void HandleReceived(byte[] buffer, long offset, long size)
        {
            _receiveBuffer.Append(Encoding.UTF8.GetString(buffer, (int)offset, (int)size));

            TakeMessages(out var messages, out var refusal);
            foreach (var message in messages)
            {
                ((ServerSync)Server).HandleMessage(this, message);
            }

            if (refusal != null && IsConnected)
            {
                Logger.Warn($"Disconnecting {RemoteAddress} ({SRSGuid ?? "not registered"}): {refusal} (at most {MaxMessageLength} characters in one, and {MaxMessagesPerSecond} a second)");
                _receiveBuffer.Clear();
                if (SRSGuid == null)
                {
                    ((ServerSync)Server).Events.PublishConnectionRejected(RemoteAddress?.ToString(), refusal);
                }

                Disconnect();
            }
        }

        protected override void OnTrySendException(Exception ex)
        {
            Logger.Error(ex, $"Caught Client Session Exception");
        }

        protected override void OnError(SocketError error)
        {
            Logger.Error($"Caught Socket Error: {error}");
        }
    }
}
