using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Ciribob.IL2.SimpleRadio.Standalone.Common.Network;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Plugins;
using NetCoreServer;
using Newtonsoft.Json;
using NLog;

namespace Ciribob.IL2.SimpleRadio.Standalone.Server.Network
{
    public class SRSClientSession : TcpSession
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        // An Auth value, or anything that looks like a client credential token, in text that is logged.
        private static readonly Regex AuthValue = new(@"(""Auth""\s*:\s*)""(?:[^""\\]|\\.)*""",
            RegexOptions.CultureInvariant);
        private static readonly Regex Token = new(@"srsc_[A-Za-z0-9_\-]+", RegexOptions.CultureInvariant);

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

        /// <summary>
        /// The <c>Auth</c> of the message that is registering this connection (a client credential token), until
        /// it has been checked. Never log it.
        /// </summary>
        internal string Auth { get; set; }

        /// <summary>
        /// True when the message that registered this connection had an <c>Auth</c>; only then does the client get
        /// an <c>AuthResult</c>.
        /// </summary>
        internal bool SentAuth { get; set; }

        private Newtonsoft.Json.Linq.JObject _pendingAuthResult;
        private int _finalAuthResultSent;

        /// <summary>The <c>AuthResult</c> for the SYNC reply, once; null when there is none (or it was taken).</summary>
        internal Newtonsoft.Json.Linq.JObject PendingAuthResult
        {
            set => Interlocked.Exchange(ref _pendingAuthResult, value);
        }

        internal Newtonsoft.Json.Linq.JObject TakePendingAuthResult() => Interlocked.Exchange(ref _pendingAuthResult, null);

        /// <summary>True the first time it is called: a refused client gets one last <c>AuthResult</c> at most.</summary>
        internal bool TryClaimFinalAuthResult() => Interlocked.Exchange(ref _finalAuthResultSent, 1) == 0;

        /// <summary>The client this connection registered, once it has.</summary>
        internal SRClient Client { get; set; }

        /// <summary>The credential the client connected with, or null; cleared when it is revoked or expires.</summary>
        internal ClientCredentialInfo Credential { get; set; }

        /// <summary>The roles the credential gives (those of loaded plugins); empty without one.</summary>
        internal IReadOnlyList<ClientRole> Roles { get; set; } = Array.Empty<ClientRole>();

        /// <summary>The admission flags last raised for the client (rule and reason), so each is reported once.</summary>
        internal IReadOnlyCollection<string> ActiveFlags { get; set; } = Array.Empty<string>();

        /// <summary>Held while the admission rules run for this client, so changes and rechecks don't interleave.</summary>
        internal object AdmissionLock { get; } = new object();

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
        private void TakeMessages(out List<(NetworkMessage Message, string Auth)> messages, out string refusal)
        {
            refusal = null;
            messages = new List<(NetworkMessage Message, string Auth)>();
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
                        // Only a message that can still register the connection carries a credential.
                        messages.Add((networkMessage, SRSGuid == null ? ReadAuth(json) : null));
                    }
                }
                catch (Exception ex)
                {
                    // Without the exception's stack and with any credential blanked: the line may carry Auth.
                    Logger.Error($"Unable to process JSON from {RemoteAddress}: {Redact(ex.Message)}\n {Redact(json)}");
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
            foreach (var (message, auth) in messages)
            {
                // A refused client is disconnected; the rest of what it sent is dropped.
                if (!IsConnected)
                {
                    break;
                }

                if (SRSGuid == null)
                {
                    Auth = auth;
                }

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

        /// <summary>The top-level <c>Auth</c> string of a JSON message, or null.</summary>
        internal static string ReadAuth(string json)
        {
            if (json.IndexOf("\"Auth\"", StringComparison.Ordinal) < 0)
            {
                return null;
            }

            try
            {
                using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
                if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                {
                    return null;
                }

                while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
                {
                    var name = (string)reader.Value;
                    if (!reader.Read())
                    {
                        return null;
                    }

                    if (name == "Auth")
                    {
                        return reader.TokenType == JsonToken.String ? (string)reader.Value : null;
                    }

                    reader.Skip();
                }
            }
            catch (JsonException)
            {
            }

            return null;
        }

        /// <summary>Blanks credentials in text that is about to be logged.</summary>
        internal static string Redact(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }

            return Token.Replace(AuthValue.Replace(text, "$1\"(redacted)\""), "srsc_(redacted)");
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
