using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Ciribob.IL2.SimpleRadio.Standalone.Common;
using Ciribob.IL2.SimpleRadio.Standalone.Common.Network;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Network;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Plugins;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;

namespace Ciribob.IL2.SimpleRadio.Standalone.Server.Access
{
    /// <summary>
    /// The <c>AuthResult</c> a client that sent <c>Auth</c> gets: in its SYNC reply when it is accepted, or in one
    /// last line before the connection closes when it is refused or disconnected later. Clients that never sent
    /// <c>Auth</c> get none of this. The field isn't on <see cref="NetworkMessage"/> (shared with the Windows
    /// server and the stock client), so it is written into the JSON line here. Never holds the token.
    /// </summary>
    internal static class ClientAuthResult
    {
        /// <summary>The token is unknown or not a token; the same for every kind of bad token.</summary>
        public const string Invalid = "invalid";

        public const string Revoked = "revoked";
        public const string Expired = "expired";

        /// <summary>Too many failed attempts for this credential, or from this address.</summary>
        public const string Locked = "locked";

        public const string InUse = "in_use";

        /// <summary>An admission rule refused the client.</summary>
        public const string Rule = "rule";

        public const string Banned = "banned";

        /// <summary>The message type of the last line before the connection closes: CLIENT_DISCONNECT.</summary>
        public const NetworkMessage.MessageType FinalMessageType = NetworkMessage.MessageType.CLIENT_DISCONNECT;

        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        private static readonly Dictionary<string, string> Messages = new(StringComparer.Ordinal)
        {
            [Invalid] = "The credential is not valid.",
            [Revoked] = "The credential has been revoked.",
            [Expired] = "The credential has expired.",
            [Locked] = "Too many failed attempts. Try again in a minute.",
            [InUse] = "The credential is already in use by another client.",
            [Banned] = "Your address is banned from this server."
        };

        public static JObject Accepted(ClientCredentialInfo credential, IReadOnlyList<ClientRole> roles,
            IReadOnlyList<(string Rule, string Reason)> flags)
        {
            var result = new JObject
            {
                ["Accepted"] = true,
                ["Owner"] = credential?.Owner,
                ["ExpiresAt"] = credential?.ExpiresAtUtc.ToString("O", CultureInfo.InvariantCulture),
                ["Roles"] = Roles(roles)
            };

            if (flags != null && flags.Count > 0)
            {
                result["Flags"] = new JArray(flags.Select(f => new JObject { ["Rule"] = f.Rule, ["Reason"] = f.Reason }));
            }

            return result;
        }

        /// <summary>A refusal with one of the reason codes; a rule refusal also names the rule and the roles.</summary>
        public static JObject Refused(string reason, string rule = null, string ruleReason = null,
            IReadOnlyList<ClientRole> roles = null)
        {
            var result = new JObject
            {
                ["Accepted"] = false,
                ["Reason"] = reason,
                ["Message"] = reason == Rule ? ruleReason : Messages.GetValueOrDefault(reason, "Refused.")
            };

            if (reason == Rule)
            {
                result["Rule"] = rule;
                result["Roles"] = Roles(roles ?? Array.Empty<ClientRole>());
            }

            return result;
        }

        /// <summary>Adds <c>AuthResult</c> to an encoded message line (one JSON object and a newline).</summary>
        public static string AppendTo(string line, JObject result)
        {
            var end = line.LastIndexOf('}');
            if (end < 0)
            {
                return line;
            }

            return line.Substring(0, end) + ",\"AuthResult\":" + result.ToString(Formatting.None) + line.Substring(end);
        }

        /// <summary>The last line a refused client gets before its connection closes.</summary>
        public static string FinalLine(JObject result)
        {
            var message = new JObject
            {
                ["ServerType"] = "IL2-SRS",
                ["Version"] = ReleaseMetadata.Version,
                ["MsgType"] = (int)FinalMessageType,
                ["AuthResult"] = result
            };
            return message.ToString(Formatting.None) + "\n";
        }

        /// <summary>
        /// Sends the refusal to a client that sent <c>Auth</c>, once; the caller then disconnects it. Nothing is
        /// sent to clients that didn't send <c>Auth</c>.
        /// </summary>
        public static void SendFinal(SRSClientSession session, JObject result)
        {
            if (session == null || !session.SentAuth || !session.IsConnected || !session.TryClaimFinalAuthResult())
            {
                return;
            }

            try
            {
                session.Send(FinalLine(result));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Could not tell a client why it was refused");
            }
        }

        private static JArray Roles(IEnumerable<ClientRole> roles)
        {
            return new JArray(roles.Select(r => new JObject
            {
                ["Id"] = r.Id,
                ["Fields"] = new JObject(r.Fields.Select(f => new JProperty(f.Key, f.Value)))
            }));
        }
    }
}
