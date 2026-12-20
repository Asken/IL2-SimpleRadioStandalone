using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading;
using Ciribob.IL2.SimpleRadio.Standalone.Common.Network;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Admin;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Api;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Events;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Network;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Plugins;
using Microsoft.Extensions.DependencyInjection;
using NLog;

namespace Ciribob.IL2.SimpleRadio.Standalone.Server.Access
{
    /// <summary>The outcome of issuing a credential or changing one.</summary>
    public enum ClientCredentialOutcome
    {
        Done,

        /// <summary>The request has errors; see <see cref="ClientCredentialResult.Errors"/>.</summary>
        Invalid,
        NotFound,

        /// <summary>The credential is revoked, so it can't be changed or revoked again.</summary>
        Revoked
    }

    public sealed class ClientCredentialResult
    {
        private static readonly IReadOnlyDictionary<string, string> NoErrors = new Dictionary<string, string>();

        public ClientCredentialOutcome Outcome { get; init; }
        public ClientCredentialRecord Credential { get; init; }

        /// <summary>The new token, only when a credential was just issued.</summary>
        public string Token { get; init; }

        /// <summary>Problems by field: owner, durationMinutes, note, roles, roles.&lt;role&gt;.&lt;field&gt;.</summary>
        public IReadOnlyDictionary<string, string> Errors { get; init; } = NoErrors;

        public string FirstError => Errors.Values.FirstOrDefault();
    }

    /// <summary>What <see cref="ClientAccess.Admit"/> decided for a connecting client.</summary>
    internal sealed class ClientAdmission
    {
        public bool Allowed { get; init; }
        public ClientCredentialInfo Credential { get; init; }
        public IReadOnlyList<ClientRole> Roles { get; init; } = Array.Empty<ClientRole>();
        public IReadOnlyList<(string Rule, string Reason)> Flags { get; init; } = Array.Empty<(string, string)>();
    }

    /// <summary>
    /// Client credentials and roles at run time: issues, changes and revokes credentials, checks the
    /// <c>Auth</c> a client sends, runs the admission rules, and knows the roles of connected clients. Everything
    /// the sync path needs is in memory: credentials are cached by token hash and reloaded when they change, and
    /// "last used" is written by a timer.
    /// </summary>
    public sealed class ClientAccess : IClientRoles, IDisposable
    {
        public static readonly TimeSpan MinLifetime = TimeSpan.FromHours(1);
        public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(365);
        public static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(30);

        public const int MaxOwnerLength = ApiKeyStore.MaxNameLength;
        public const int MaxNoteLength = 200;

        /// <summary>The rule name in events about credential checks.</summary>
        public const string CredentialRule = "credential";

        /// <summary>
        /// Failed attempts with one credential's prefix in a minute before wrong tokens with that prefix are
        /// refused as locked.
        /// </summary>
        internal const int MaxCredentialFailures = 5;

        /// <summary>
        /// Failed attempts from one address with tokens that match no credential, in a minute, before the address
        /// is locked for such tokens. Higher, since many clients can share one address.
        /// </summary>
        internal const int MaxAddressFailures = 30;

        internal static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(1);
        internal static readonly TimeSpan BlockTime = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan LastUsedPrecision = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan TimerInterval = TimeSpan.FromSeconds(30);

        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        private readonly ClientCredentialStore _store;
        private readonly ServerEvents _events;
        private readonly IServiceProvider _services;
        private readonly Dictionary<string, ClientRoleDefinition> _definitions;
        private readonly object _lock = new object();
        // Connected clients with a credential, by credential id and by guid; changed under _lock.
        private readonly Dictionary<long, SRSClientSession> _sessionsByCredential = new();
        private readonly Dictionary<string, SRSClientSession> _sessionsByGuid = new(StringComparer.Ordinal);
        // Failed attempts by credential prefix (the prefix of an existing credential) and by address (others).
        private readonly ConcurrentDictionary<string, FailureCount> _credentialFailures = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<IPAddress, FailureCount> _addressFailures = new();
        private readonly ConcurrentDictionary<long, DateTime> _pendingLastUsed = new();
        private readonly Timer _timer;
        private IReadOnlyList<IClientAdmissionRule> _rules;
        private volatile Snapshot _snapshot;
        private Func<IEnumerable<SRClient>> _connectedClients;

        public ClientAccess(ClientCredentialStore store, ServerEvents events,
            IEnumerable<ClientRoleRegistration> registrations, IServiceProvider services)
        {
            _store = store;
            _events = events;
            _services = services;
            _definitions = new Dictionary<string, ClientRoleDefinition>(StringComparer.Ordinal);
            var ordered = new List<ClientRoleDefinition>();
            foreach (var role in registrations.SelectMany(r => r.Roles ?? Array.Empty<ClientRoleDefinition>()))
            {
                if (role == null)
                {
                    continue;
                }

                if (!_definitions.TryAdd(role.Id, role))
                {
                    Logger.Warn($"Client role {role.Id} is defined twice; the second definition is ignored");
                    continue;
                }

                ordered.Add(role);
            }

            Definitions = ordered;
            Reload();
            _timer = new Timer(_ => OnTimer(), null, TimerInterval, TimerInterval);
        }

        public IReadOnlyList<ClientRoleDefinition> Definitions { get; }

        public event Action<ClientRolesChange> RolesChanged;

        /// <summary>The role with this id from a loaded plugin, or null.</summary>
        public ClientRoleDefinition FindDefinition(string roleId) =>
            roleId != null && _definitions.TryGetValue(roleId, out var role) ? role : null;

        public IReadOnlyList<ClientRole> GetRoles(string clientGuid)
        {
            var session = FindSession(clientGuid);
            return session?.Roles ?? Array.Empty<ClientRole>();
        }

        public ClientCredentialInfo GetCredential(string clientGuid) => FindSession(clientGuid)?.Credential;

        /// <summary>
        /// What every SRS client may see of these roles: the visible ones (<see cref="ClientRoleDefinition.Visible"/>)
        /// with their field values, as a client's <see cref="ClientAccount"/>; null when none is visible. Never the
        /// credential's token or owner.
        /// </summary>
        public ClientAccount VisibleAccount(IReadOnlyList<ClientRole> roles)
        {
            var visible = (roles ?? Array.Empty<ClientRole>())
                .Where(role => role != null && FindDefinition(role.Id)?.Visible == true)
                .Select(role => new ClientAccountRole
                {
                    Id = role.Id,
                    Fields = role.Fields
                        .Where(field => !string.IsNullOrEmpty(field.Value))
                        .ToDictionary(field => field.Key, field => field.Value, StringComparer.Ordinal)
                })
                .ToList();
            return visible.Count == 0 ? null : new ClientAccount { Roles = visible };
        }

        /// <summary>True when a loaded plugin defines this role and shows it to every client.</summary>
        public bool IsVisibleRole(string roleId) => FindDefinition(roleId)?.Visible == true;

        /// <summary>The reason given in events when an admin's role edit makes the rules run again.</summary>
        public const string RolesEditedRecheck = "roles edited";

        public void RecheckAll(string reason)
        {
            if (Rules.Count == 0)
            {
                return;
            }

            var clients = _connectedClients?.Invoke()?.Where(c => c != null).ToList() ?? new List<SRClient>();
            reason = string.IsNullOrWhiteSpace(reason) ? "recheck" : reason.Trim();
            foreach (var client in clients)
            {
                if (client.ClientSession is SRSClientSession session &&
                    string.Equals(session.SRSGuid, client.ClientGuid, StringComparison.Ordinal))
                {
                    Recheck(session, reason);
                }
            }
        }

        /// <summary>Where <see cref="RecheckAll"/> finds the connected clients; set by the server state.</summary>
        internal void UseConnectedClients(Func<IEnumerable<SRClient>> connectedClients)
        {
            _connectedClients = connectedClients;
        }

        public void Dispose()
        {
            _timer.Dispose();
            FlushLastUsed(DateTime.UtcNow, force: true);
        }

        // Credentials (admin UI and API)

        /// <summary>Every credential, newest first.</summary>
        public IReadOnlyList<ClientCredentialRecord> List() => _snapshot.All;

        public ClientCredentialRecord Find(long id) => _snapshot.ById.TryGetValue(id, out var record) ? record : null;

        /// <summary>The guid of the client connected with a credential, or null.</summary>
        public string GetConnectedClient(long credentialId)
        {
            lock (_lock)
            {
                return _sessionsByCredential.TryGetValue(credentialId, out var session) ? session.SRSGuid : null;
            }
        }

        /// <summary>Checks an owner name; returns an error message or null.</summary>
        public static string ValidateOwner(string owner)
        {
            owner = (owner ?? string.Empty).Trim();
            if (owner.Length == 0)
            {
                return "Enter who the credential is for.";
            }

            return owner.Length > MaxOwnerLength ? $"The owner can be at most {MaxOwnerLength} characters." : null;
        }

        /// <summary>Checks a lifetime; returns an error message or null.</summary>
        public static string ValidateLifetime(TimeSpan lifetime)
        {
            return lifetime < MinLifetime || lifetime > MaxLifetime
                ? "The credential must expire in 1 hour to 365 days."
                : null;
        }

        /// <summary>Checks a note; returns an error message or null.</summary>
        public static string ValidateNote(string note)
        {
            return (note ?? string.Empty).Trim().Length > MaxNoteLength
                ? $"The note can be at most {MaxNoteLength} characters."
                : null;
        }

        /// <summary>The error key of a role field, e.g. roles.instructor.callsign.</summary>
        public static string FieldErrorKey(string roleId, string fieldKey) => "roles." + roleId + "." + fieldKey;

        /// <summary>Issues a credential; the token is in the result, once.</summary>
        public ClientCredentialResult Issue(string owner, TimeSpan lifetime, string note,
            IReadOnlyList<ClientRole> roles, string actor)
        {
            var errors = new Dictionary<string, string>(StringComparer.Ordinal);
            if (ValidateOwner(owner) is { } ownerError)
            {
                errors["owner"] = ownerError;
            }

            if (ValidateLifetime(lifetime) is { } lifetimeError)
            {
                errors["durationMinutes"] = lifetimeError;
            }

            if (ValidateNote(note) is { } noteError)
            {
                errors["note"] = noteError;
            }

            var checkedRoles = CheckRoles(roles, Array.Empty<ClientRole>(), errors);
            if (errors.Count > 0)
            {
                return new ClientCredentialResult { Outcome = ClientCredentialOutcome.Invalid, Errors = errors };
            }

            note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
            var (record, token) = _store.Insert(owner.Trim(), DateTime.UtcNow + lifetime, note, checkedRoles, actor);
            Reload();
            _events.Publish(SrsEventTypes.ClientCredentialIssued, actor,
                $"Issued client credential {record.Prefix} to {record.Owner} ({DescribeRoles(record.Roles)}), " +
                $"expires {record.ExpiresAtUtc:yyyy-MM-dd HH:mm} UTC", CredentialPayload(record));
            return new ClientCredentialResult
            {
                Outcome = ClientCredentialOutcome.Done, Credential = Find(record.Id) ?? record, Token = token
            };
        }

        /// <summary>
        /// Replaces a credential's roles; a connected client gets the new ones at once. A role whose plugin isn't
        /// loaded can be kept (with its stored values) but not added.
        /// </summary>
        public ClientCredentialResult SetRoles(long id, IReadOnlyList<ClientRole> roles, string actor)
        {
            var existing = Find(id);
            if (existing == null)
            {
                return new ClientCredentialResult { Outcome = ClientCredentialOutcome.NotFound };
            }

            if (existing.IsRevoked)
            {
                return new ClientCredentialResult { Outcome = ClientCredentialOutcome.Revoked, Credential = existing };
            }

            var errors = new Dictionary<string, string>(StringComparer.Ordinal);
            var checkedRoles = CheckRoles(roles, existing.Roles, errors);
            if (errors.Count > 0)
            {
                return new ClientCredentialResult { Outcome = ClientCredentialOutcome.Invalid, Errors = errors };
            }

            if (!_store.SetRoles(id, checkedRoles))
            {
                return new ClientCredentialResult { Outcome = ClientCredentialOutcome.NotFound };
            }

            Reload();
            var updated = Find(id);
            ClientRolesChange change = null;
            SRSClientSession connected = null;
            lock (_lock)
            {
                if (_sessionsByCredential.TryGetValue(id, out var session))
                {
                    session.Roles = LoadedRoles(updated.Roles);
                    connected = session;
                    change = new ClientRolesChange(session.SRSGuid, ClientRolesChangeReason.RolesEdited,
                        session.Credential, session.Roles);
                }
            }

            RaiseRolesChanged(change);
            _events.Publish(SrsEventTypes.ClientCredentialRolesChanged, actor,
                $"Changed the roles of client credential {updated.Prefix} ({updated.Owner}) from " +
                $"{DescribeRoles(existing.Roles)} to {DescribeRoles(updated.Roles)}",
                CredentialPayload(updated).With("previousRoles", RoleIds(existing.Roles)));
            if (connected != null)
            {
                // The client may have lost a role a rule needs, or gained one; refused means disconnected.
                Recheck(connected, RolesEditedRecheck);
            }

            return new ClientCredentialResult { Outcome = ClientCredentialOutcome.Done, Credential = updated };
        }

        /// <summary>Revokes a credential and disconnects the client using it.</summary>
        public ClientCredentialResult Revoke(long id, string actor)
        {
            var existing = Find(id);
            if (existing == null)
            {
                return new ClientCredentialResult { Outcome = ClientCredentialOutcome.NotFound };
            }

            if (!_store.Revoke(id, actor))
            {
                Reload();
                return Find(id) == null
                    ? new ClientCredentialResult { Outcome = ClientCredentialOutcome.NotFound }
                    : new ClientCredentialResult { Outcome = ClientCredentialOutcome.Revoked, Credential = Find(id) };
            }

            // Reloaded before looking for its client, so a client being admitted now sees it revoked.
            Reload();
            var disconnected = EndSession(id, ClientRolesChangeReason.Revoked);
            var revoked = Find(id);
            _events.Publish(SrsEventTypes.ClientCredentialRevoked, actor,
                $"Revoked client credential {revoked.Prefix} ({revoked.Owner})" +
                (disconnected != null ? $", disconnected {disconnected.Value.Name}" : string.Empty),
                CredentialPayload(revoked).With("disconnectedClient", disconnected?.Guid));
            return new ClientCredentialResult { Outcome = ClientCredentialOutcome.Done, Credential = revoked };
        }

        // The sync path

        /// <summary>
        /// Decides whether a connecting client may register: checks its <c>Auth</c> (if any) and runs the rules.
        /// Refusals are published here; the caller disconnects. When allowed, the session already has its
        /// credential and roles, so they are known before anyone hears of the client; call
        /// <see cref="PublishAdmitted"/> once it is announced. <paramref name="takeover"/> is the connection the
        /// client replaces (the same guid from the same address), which may hold the same credential.
        /// </summary>
        internal ClientAdmission Admit(SRSClientSession session, SRClient client, SRSClientSession takeover)
        {
            var now = DateTime.UtcNow;
            var auth = session.Auth;
            // Not needed after this check; dropped so it isn't kept around.
            session.Auth = null;
            var ip = session.RemoteAddress;
            var ipText = ip?.ToString();
            session.SentAuth = !string.IsNullOrWhiteSpace(auth);

            ClientCredentialRecord credential = null;
            if (session.SentAuth)
            {
                credential = CheckToken(auth, ip, client, now, out var failure);
                if (credential == null)
                {
                    ClientAuthResult.SendFinal(session, ClientAuthResult.Refused(failure));
                    return new ClientAdmission { Allowed = false };
                }
            }

            var roles = credential == null ? Array.Empty<ClientRole>() : LoadedRoles(credential.Roles);
            var info = credential?.ToInfo();
            var context = new ClientAdmissionContext
            {
                ClientGuid = client.ClientGuid,
                Name = client.Name,
                Coalition = client.Coalition,
                IpAddress = ipText,
                Trigger = ClientAdmissionTrigger.Connect,
                Credential = info,
                Roles = roles
            };

            var (refusedBy, refusal, flags) = Evaluate(context);
            if (refusedBy != null)
            {
                PublishRefused(client, ipText, refusedBy, refusal, "connect", info, null);
                ClientAuthResult.SendFinal(session,
                    ClientAuthResult.Refused(ClientAuthResult.Rule, refusedBy, refusal, roles));
                return new ClientAdmission { Allowed = false };
            }

            ClientRolesChange change = null;
            lock (_lock)
            {
                if (credential != null)
                {
                    // Checked again here: an admin may have revoked it while the rules ran.
                    var current = Find(credential.Id);
                    if (current == null || !current.IsActive(DateTime.UtcNow))
                    {
                        var revoked = current == null || current.IsRevoked;
                        PublishRefused(client, ipText, CredentialRule,
                            revoked ? "credential revoked" : "credential expired", "connect", info, null);
                        ClientAuthResult.SendFinal(session,
                            ClientAuthResult.Refused(revoked ? ClientAuthResult.Revoked : ClientAuthResult.Expired));
                        return new ClientAdmission { Allowed = false };
                    }

                    if (_sessionsByCredential.TryGetValue(credential.Id, out var other) &&
                        !ReferenceEquals(other, session) && !ReferenceEquals(other, takeover) && other.IsConnected)
                    {
                        PublishRefused(client, ipText, CredentialRule,
                            "credential already in use by another client", "connect", info, null);
                        ClientAuthResult.SendFinal(session, ClientAuthResult.Refused(ClientAuthResult.InUse));
                        return new ClientAdmission { Allowed = false };
                    }

                    roles = LoadedRoles(current.Roles);
                    info = current.ToInfo();
                    _sessionsByCredential[credential.Id] = session;
                    _sessionsByGuid[client.ClientGuid] = session;
                    change = new ClientRolesChange(client.ClientGuid, ClientRolesChangeReason.Connected, info, roles);
                }
                else if (_sessionsByGuid.TryGetValue(client.ClientGuid, out var previous) &&
                         ReferenceEquals(previous, takeover))
                {
                    // Taken over by a connection without a credential: the client no longer has roles.
                    _sessionsByGuid.Remove(client.ClientGuid);
                    change = new ClientRolesChange(client.ClientGuid, ClientRolesChangeReason.Connected, null,
                        Array.Empty<ClientRole>());
                }

                session.Credential = info;
                session.Roles = roles;
                session.ActiveFlags = flags.Select(FlagKey).ToList();
                if (session.SentAuth)
                {
                    // Sent with the SYNC reply.
                    session.PendingAuthResult = ClientAuthResult.Accepted(info, roles, flags);
                }
            }

            if (credential != null)
            {
                _pendingLastUsed[credential.Id] = now;
            }

            RaiseRolesChanged(change);
            return new ClientAdmission { Allowed = true, Credential = info, Roles = roles, Flags = flags };
        }

        /// <summary>Publishes client.authenticated and client.flagged for a client that was just announced.</summary>
        internal void PublishAdmitted(SRClient client, string ipAddress, ClientAdmission admission)
        {
            if (admission.Credential != null)
            {
                _events.Publish(SrsEventTypes.ClientAuthenticated, "system",
                    $"{ServerAdminService.Describe(client)} authenticated as {admission.Credential.Owner} " +
                    $"({DescribeRoles(admission.Roles)})",
                    EventPayload.Client(client, ipAddress)
                        .With(CredentialPayload(Find(admission.Credential.Id), admission.Roles)));
            }

            foreach (var (rule, reason) in admission.Flags)
            {
                PublishFlagged(client, ipAddress, rule, reason, "connect", null);
            }
        }

        /// <summary>
        /// Runs the rules before a connected client's name or coalition change is applied. False when a rule
        /// refused it (published here); the caller disconnects without applying or sending the change.
        /// </summary>
        internal bool AdmitChange(SRSClientSession session, SRClient client, string name, int coalition)
        {
            var nameChanged = !string.Equals(client.Name, name, StringComparison.Ordinal);
            if (!nameChanged && client.Coalition == coalition)
            {
                return true;
            }

            var rules = Rules;
            if (rules.Count == 0)
            {
                return true;
            }

            var ipText = session.RemoteAddress?.ToString();
            var trigger = nameChanged ? ClientAdmissionTrigger.NameChanged : ClientAdmissionTrigger.CoalitionChanged;
            var triggerText = nameChanged ? "name_changed" : "coalition_changed";
            var context = new ClientAdmissionContext
            {
                ClientGuid = client.ClientGuid,
                Name = name,
                Coalition = coalition,
                IpAddress = ipText,
                Trigger = trigger,
                PreviousName = client.Name,
                PreviousCoalition = client.Coalition,
                Credential = session.Credential,
                Roles = session.Roles ?? Array.Empty<ClientRole>()
            };

            lock (session.AdmissionLock)
            {
                var requested = new JsonObject { ["requestedName"] = name, ["requestedCoalition"] = coalition };
                var (refusedBy, refusal, flags) = Evaluate(context);
                if (refusedBy != null)
                {
                    PublishRefused(client, ipText, refusedBy, refusal, triggerText, session.Credential, requested);
                    ClientAuthResult.SendFinal(session,
                        ClientAuthResult.Refused(ClientAuthResult.Rule, refusedBy, refusal, context.Roles));
                    return false;
                }

                PublishNewFlags(session, client, ipText, flags, triggerText,
                    () => new JsonObject { ["requestedName"] = name, ["requestedCoalition"] = coalition });
                return true;
            }
        }

        /// <summary>
        /// Runs the rules again for a connected client with its current name and coalition
        /// (<see cref="ClientAdmissionTrigger.Recheck"/>). Refused: published and disconnected. New flags are
        /// published; flags that no longer apply are cleared.
        /// </summary>
        internal void Recheck(SRSClientSession session, string reason)
        {
            var client = session.Client;
            if (client == null || session.SRSGuid == null || !session.IsConnected || Rules.Count == 0)
            {
                return;
            }

            var ipText = session.RemoteAddress?.ToString();
            bool refused;
            lock (session.AdmissionLock)
            {
                var context = new ClientAdmissionContext
                {
                    ClientGuid = client.ClientGuid,
                    Name = client.Name,
                    Coalition = client.Coalition,
                    IpAddress = ipText,
                    Trigger = ClientAdmissionTrigger.Recheck,
                    PreviousName = client.Name,
                    PreviousCoalition = client.Coalition,
                    Credential = session.Credential,
                    Roles = session.Roles ?? Array.Empty<ClientRole>()
                };

                var (refusedBy, refusal, flags) = Evaluate(context);
                refused = refusedBy != null;
                if (refused)
                {
                    PublishRefused(client, ipText, refusedBy, refusal, "recheck", session.Credential,
                        new JsonObject { ["recheck"] = reason });
                    ClientAuthResult.SendFinal(session,
                        ClientAuthResult.Refused(ClientAuthResult.Rule, refusedBy, refusal, context.Roles));
                }
                else
                {
                    PublishNewFlags(session, client, ipText, flags, "recheck",
                        () => new JsonObject { ["recheck"] = reason });
                }
            }

            if (!refused)
            {
                return;
            }

            try
            {
                session.Disconnect();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Could not disconnect a client");
            }
        }

        /// <summary>Remembers the client's flags and publishes the new ones; call under its admission lock.</summary>
        private void PublishNewFlags(SRSClientSession session, SRClient client, string ipText,
            IReadOnlyList<(string Rule, string Reason)> flags, string trigger, Func<JsonObject> extra)
        {
            var previous = new HashSet<string>(session.ActiveFlags ?? Array.Empty<string>(), StringComparer.Ordinal);
            session.ActiveFlags = flags.Select(FlagKey).ToList();
            foreach (var flag in flags.Where(f => !previous.Contains(FlagKey(f))))
            {
                PublishFlagged(client, ipText, flag.Rule, flag.Reason, trigger, extra());
            }
        }

        /// <summary>
        /// A connection closed: frees its credential. <paramref name="clientLeft"/> is false when another
        /// connection took the client over, so its roles didn't go.
        /// </summary>
        internal void Release(SRSClientSession session, string clientGuid, bool clientLeft)
        {
            ClientRolesChange change = null;
            lock (_lock)
            {
                var credential = session.Credential;
                if (credential != null && _sessionsByCredential.TryGetValue(credential.Id, out var owner) &&
                    ReferenceEquals(owner, session))
                {
                    _sessionsByCredential.Remove(credential.Id);
                }

                if (clientGuid != null && _sessionsByGuid.TryGetValue(clientGuid, out var byGuid) &&
                    ReferenceEquals(byGuid, session))
                {
                    _sessionsByGuid.Remove(clientGuid);
                    if (clientLeft)
                    {
                        change = new ClientRolesChange(clientGuid, ClientRolesChangeReason.Disconnected, null,
                            Array.Empty<ClientRole>());
                    }
                }
            }

            RaiseRolesChanged(change);
        }

        /// <summary>The server stopped: every client with a credential is gone.</summary>
        internal void ReleaseAll()
        {
            List<ClientRolesChange> changes;
            lock (_lock)
            {
                changes = _sessionsByGuid.Keys
                    .Select(guid => new ClientRolesChange(guid, ClientRolesChangeReason.Disconnected, null,
                        Array.Empty<ClientRole>()))
                    .ToList();
                _sessionsByGuid.Clear();
                _sessionsByCredential.Clear();
            }

            foreach (var change in changes)
            {
                RaiseRolesChanged(change);
            }
        }

        /// <summary>Disconnects clients whose credential expired; runs every 30 seconds.</summary>
        internal void CheckExpiry(DateTime nowUtc)
        {
            List<long> expired;
            lock (_lock)
            {
                expired = _sessionsByCredential
                    .Where(entry => entry.Value.Credential != null && entry.Value.Credential.ExpiresAtUtc <= nowUtc)
                    .Select(entry => entry.Key)
                    .ToList();
            }

            foreach (var id in expired)
            {
                EndSession(id, ClientRolesChangeReason.Expired);
            }
        }

        /// <summary>Writes "last used" of credentials used since the last write, at most once a minute each.</summary>
        internal void FlushLastUsed(DateTime nowUtc, bool force = false)
        {
            var due = new Dictionary<long, DateTime>();
            foreach (var entry in _pendingLastUsed)
            {
                var stored = Find(entry.Key)?.LastUsedAtUtc;
                if (force || stored == null || entry.Value - stored.Value >= LastUsedPrecision)
                {
                    due[entry.Key] = entry.Value;
                }
            }

            if (due.Count == 0)
            {
                return;
            }

            try
            {
                _store.SetLastUsed(due);
                foreach (var entry in due)
                {
                    _pendingLastUsed.TryRemove(new KeyValuePair<long, DateTime>(entry.Key, entry.Value));
                }

                Reload();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Could not record when client credentials were last used");
            }
        }

        private IReadOnlyList<IClientAdmissionRule> Rules => _rules ??= ResolveRules();

        /// <summary>The registered rules; when one can't be made, the server runs without rules (logged).</summary>
        private IReadOnlyList<IClientAdmissionRule> ResolveRules()
        {
            try
            {
                return _services.GetServices<IClientAdmissionRule>().Where(r => r != null).ToList();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Could not create the client admission rules; clients are admitted without them");
                return Array.Empty<IClientAdmissionRule>();
            }
        }

        private void OnTimer()
        {
            try
            {
                var now = DateTime.UtcNow;
                CheckExpiry(now);
                FlushLastUsed(now);
                foreach (var entry in _credentialFailures)
                {
                    if (entry.Value.IsIdle(now))
                    {
                        _credentialFailures.TryRemove(entry);
                    }
                }

                foreach (var entry in _addressFailures)
                {
                    if (entry.Value.IsIdle(now))
                    {
                        _addressFailures.TryRemove(entry);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Client access check failed");
            }
        }

        /// <summary>
        /// The active credential for a token, or null after publishing why not; <paramref name="failure"/> is then
        /// the reason code for the client. Failures are counted per credential when the token has the prefix of
        /// one, so a lockout doesn't reach others behind the same address, and per address otherwise. A lockout
        /// refuses further wrong tokens; the right one is still accepted.
        /// </summary>
        private ClientCredentialRecord CheckToken(string auth, IPAddress ip, SRClient client, DateTime now,
            out string failure)
        {
            var snapshot = _snapshot;
            var prefix = ClientCredentialStore.ReadPrefix(auth);
            var owner = prefix != null && snapshot.ByPrefix.TryGetValue(prefix, out var known) ? known : null;
            var failures = owner != null
                ? _credentialFailures.GetOrAdd(owner.Prefix, _ => new FailureCount(MaxCredentialFailures))
                : ip != null
                    ? _addressFailures.GetOrAdd(ip, _ => new FailureCount(MaxAddressFailures))
                    : null;
            ClientCredentialRecord credential = null;
            if (owner != null)
            {
                snapshot.ByHash.TryGetValue(Convert.ToHexString(ClientCredentialStore.Hash(auth)), out credential);
            }

            // A lock refuses wrong secrets, not the right one: a prefix is no secret (the admin UI and events
            // show it), so whoever knows one could otherwise keep its owner out by guessing. The secret is 32
            // random bytes, so answering the right one while locked gives a guesser nothing.
            if (credential == null && failures != null && failures.IsBlocked(now))
            {
                failure = ClientAuthResult.Locked;
                PublishCredentialFailed(client, ip, "too many failed attempts", owner);
                return null;
            }

            // Revoked and expired are only told once the secret matched; a wrong secret is just invalid.
            (failure, var reason) = credential == null ? (ClientAuthResult.Invalid, "unknown credential")
                : credential.IsRevoked ? (ClientAuthResult.Revoked, "credential revoked")
                : credential.IsExpired(now) ? (ClientAuthResult.Expired, "credential expired")
                : (null, null);
            if (failure == null)
            {
                return credential;
            }

            // Only guesses count: a revoked or expired credential that keeps reconnecting doesn't lock itself.
            if (credential == null && failures != null && failures.Add(now))
            {
                Logger.Warn(owner != null
                    ? $"Client credential {owner.Prefix}: {MaxCredentialFailures} failed attempts in a minute; refusing it for a minute"
                    : $"{ip}: {MaxAddressFailures} unknown client credentials in a minute; refusing unknown credentials from it for a minute");
            }

            PublishCredentialFailed(client, ip, reason, credential);
            return null;
        }

        private (string Rule, string Reason, IReadOnlyList<(string Rule, string Reason)> Flags) Evaluate(
            ClientAdmissionContext context)
        {
            var flags = new List<(string Rule, string Reason)>();
            foreach (var rule in Rules)
            {
                string name;
                ClientAdmissionDecision decision;
                try
                {
                    name = string.IsNullOrWhiteSpace(rule.Name) ? rule.GetType().Name : rule.Name;
                    decision = rule.Evaluate(context);
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, $"Client admission rule {rule.GetType().FullName} failed; counted as allow");
                    continue;
                }

                if (decision == null || decision.Outcome == ClientAdmissionOutcome.Allow)
                {
                    continue;
                }

                var reason = string.IsNullOrWhiteSpace(decision.Reason) ? "no reason given" : decision.Reason;
                if (decision.Outcome == ClientAdmissionOutcome.Refuse)
                {
                    return (name, reason, flags);
                }

                flags.Add((name, reason));
            }

            return (null, null, flags);
        }

        /// <summary>Ends the session of a revoked or expired credential and disconnects it.</summary>
        private (string Guid, string Name)? EndSession(long credentialId, ClientRolesChangeReason reason)
        {
            SRSClientSession session;
            ClientRolesChange change = null;
            ClientCredentialInfo credential;
            lock (_lock)
            {
                if (!_sessionsByCredential.TryGetValue(credentialId, out session))
                {
                    return null;
                }

                _sessionsByCredential.Remove(credentialId);
                credential = session.Credential;
                var guid = session.SRSGuid;
                if (guid != null && _sessionsByGuid.TryGetValue(guid, out var byGuid) && ReferenceEquals(byGuid, session))
                {
                    _sessionsByGuid.Remove(guid);
                    change = new ClientRolesChange(guid, reason, null, Array.Empty<ClientRole>());
                }

                session.Credential = null;
                session.Roles = Array.Empty<ClientRole>();
            }

            RaiseRolesChanged(change);
            var client = session.Client;
            if (reason == ClientRolesChangeReason.Expired && client != null)
            {
                PublishRefused(client, session.RemoteAddress?.ToString(), CredentialRule, "credential expired",
                    "expired", credential, null);
            }

            ClientAuthResult.SendFinal(session, ClientAuthResult.Refused(
                reason == ClientRolesChangeReason.Expired ? ClientAuthResult.Expired : ClientAuthResult.Revoked));
            Logger.Info($"Disconnecting client {session.SRSGuid}: its credential {credentialId} was {(reason == ClientRolesChangeReason.Expired ? "expired" : "revoked")}");
            try
            {
                session.Disconnect();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Could not disconnect a client");
            }

            return (session.SRSGuid ?? client?.ClientGuid, client?.Name);
        }

        /// <summary>
        /// Checks requested roles against their definitions; returns them normalized (fields trimmed, a coalition
        /// as 1 or 2, empty optional fields left out). A role whose plugin isn't loaded is kept from
        /// <paramref name="existing"/> as stored, and refused when it is new.
        /// </summary>
        private List<ClientRole> CheckRoles(IReadOnlyList<ClientRole> requested, IReadOnlyList<ClientRole> existing,
            Dictionary<string, string> errors)
        {
            var result = new List<ClientRole>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var role in requested ?? Array.Empty<ClientRole>())
            {
                if (role == null || string.IsNullOrWhiteSpace(role.Id))
                {
                    errors.TryAdd("roles", "Every role needs an id.");
                    continue;
                }

                if (!seen.Add(role.Id))
                {
                    errors.TryAdd("roles", $"Role {role.Id} is given twice.");
                    continue;
                }

                var definition = FindDefinition(role.Id);
                if (definition == null)
                {
                    var stored = existing.FirstOrDefault(r => r.Id == role.Id);
                    if (stored != null)
                    {
                        result.Add(stored);
                    }
                    else
                    {
                        errors.TryAdd("roles", $"Unknown role {role.Id}.");
                    }

                    continue;
                }

                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var key in role.Fields.Keys.Where(k => definition.FindField(k) == null))
                {
                    errors.TryAdd(FieldErrorKey(definition.Id, key), $"{definition.Name} has no field {key}.");
                }

                foreach (var field in definition.Fields)
                {
                    var value = field.Normalize(role.Get(field.Key));
                    string error;
                    try
                    {
                        error = field.Check(value);
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex, $"The check of {definition.Id}.{field.Key} failed");
                        error = $"{field.Label} could not be checked.";
                    }

                    if (error != null)
                    {
                        errors.TryAdd(FieldErrorKey(definition.Id, field.Key), error);
                    }
                    else if (value.Length > 0)
                    {
                        fields[field.Key] = value;
                    }
                }

                result.Add(new ClientRole(definition.Id, fields));
            }

            if (result.Count == 0 && !errors.ContainsKey("roles"))
            {
                errors["roles"] = Definitions.Count == 0
                    ? "No roles are defined: a plugin that defines roles must be loaded."
                    : "Choose at least one role.";
            }

            return result;
        }

        /// <summary>The roles a loaded plugin defines; the others do nothing.</summary>
        private IReadOnlyList<ClientRole> LoadedRoles(IReadOnlyList<ClientRole> roles)
        {
            return roles.Where(r => _definitions.ContainsKey(r.Id)).ToList();
        }

        private SRSClientSession FindSession(string clientGuid)
        {
            if (clientGuid == null)
            {
                return null;
            }

            lock (_lock)
            {
                return _sessionsByGuid.TryGetValue(clientGuid, out var session) ? session : null;
            }
        }

        /// <summary>Reads the credentials into memory again; done after every change made here.</summary>
        internal void Reload()
        {
            var all = _store.List();
            _snapshot = new Snapshot(all);
        }

        private void RaiseRolesChanged(ClientRolesChange change)
        {
            var handlers = RolesChanged;
            if (change == null || handlers == null)
            {
                return;
            }

            foreach (Action<ClientRolesChange> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(change);
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "Client roles handler failed");
                }
            }
        }

        private void PublishRefused(SRClient client, string ipAddress, string rule, string reason, string trigger,
            ClientCredentialInfo credential, JsonObject requested)
        {
            Logger.Info($"Refusing client {client.ClientGuid} ({client.Name}) from {ipAddress}: {rule}: {reason}");
            var payload = EventPayload.Client(client, ipAddress)
                .With("rule", rule)
                .With("reason", reason)
                .With("trigger", trigger);
            if (requested != null)
            {
                payload.With(requested);
            }

            if (credential != null)
            {
                payload.With("credential", new JsonObject { ["id"] = credential.Id });
            }

            _events.Publish(SrsEventTypes.ClientRefused, "system",
                $"Refused {ServerAdminService.Describe(client)}: {reason} ({rule})", payload);
        }

        private void PublishFlagged(SRClient client, string ipAddress, string rule, string reason, string trigger,
            JsonObject requested)
        {
            var payload = EventPayload.Client(client, ipAddress)
                .With("rule", rule)
                .With("reason", reason)
                .With("trigger", trigger);
            if (requested != null)
            {
                payload.With(requested);
            }

            _events.Publish(SrsEventTypes.ClientFlagged, "system",
                $"Flagged {ServerAdminService.Describe(client)}: {reason} ({rule})", payload);
        }

        private void PublishCredentialFailed(SRClient client, IPAddress ip, string reason,
            ClientCredentialRecord credential)
        {
            Logger.Warn($"Refusing client {client.ClientGuid} from {ip}: {reason}");
            var payload = EventPayload.Remote(ip?.ToString())
                .With(EventPayload.Client(client, ip?.ToString()))
                .With("reason", reason);
            if (credential != null)
            {
                payload.With("credential", new JsonObject { ["id"] = credential.Id, ["owner"] = credential.Owner });
            }

            _events.Publish(SrsEventTypes.ClientCredentialFailed, "system",
                $"Refused client credential from {ip}: {reason}", payload);
        }

        private static JsonObject CredentialPayload(ClientCredentialRecord record,
            IReadOnlyList<ClientRole> roles = null)
        {
            return new JsonObject
            {
                ["credential"] = new JsonObject
                {
                    ["id"] = record.Id,
                    ["owner"] = record.Owner,
                    ["prefix"] = record.Prefix,
                    ["expiresAt"] = record.ExpiresAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    ["roles"] = RoleIds(roles ?? record.Roles)
                }
            };
        }

        private static JsonArray RoleIds(IReadOnlyList<ClientRole> roles)
        {
            return new JsonArray(roles.Select(r => (JsonNode)JsonValue.Create(r.Id)).ToArray());
        }

        private static string DescribeRoles(IReadOnlyList<ClientRole> roles)
        {
            return roles.Count == 0 ? "no roles" : string.Join(", ", roles.Select(r => r.Id));
        }

        private static string FlagKey((string Rule, string Reason) flag) => flag.Rule + "\n" + flag.Reason;

        private sealed class Snapshot
        {
            public Snapshot(IReadOnlyList<ClientCredentialRecord> all)
            {
                All = all;
                ById = all.ToDictionary(r => r.Id);
                ByHash = new Dictionary<string, ClientCredentialRecord>(StringComparer.Ordinal);
                ByPrefix = new Dictionary<string, ClientCredentialRecord>(StringComparer.Ordinal);
                foreach (var record in all.Where(r => r.Prefix != null))
                {
                    ByPrefix[record.Prefix] = record;
                }

                foreach (var record in all.Where(r => r.TokenHash != null))
                {
                    ByHash[Convert.ToHexString(record.TokenHash)] = record;
                }
            }

            public IReadOnlyList<ClientCredentialRecord> All { get; }
            public Dictionary<long, ClientCredentialRecord> ById { get; }
            public Dictionary<string, ClientCredentialRecord> ByHash { get; }
            public Dictionary<string, ClientCredentialRecord> ByPrefix { get; }
        }

        /// <summary>Failed attempts with one credential, or from one address, in the last minute.</summary>
        private sealed class FailureCount
        {
            private readonly Queue<DateTime> _times = new();
            private readonly int _limit;
            private DateTime _blockedUntil;

            public FailureCount(int limit)
            {
                _limit = limit;
            }

            public bool IsBlocked(DateTime now)
            {
                lock (_times)
                {
                    return now < _blockedUntil;
                }
            }

            /// <summary>Counts a failure; true when it starts a block.</summary>
            public bool Add(DateTime now)
            {
                lock (_times)
                {
                    Trim(now);
                    _times.Enqueue(now);
                    if (_times.Count < _limit)
                    {
                        return false;
                    }

                    _times.Clear();
                    _blockedUntil = now + BlockTime;
                    return true;
                }
            }

            public bool IsIdle(DateTime now)
            {
                lock (_times)
                {
                    Trim(now);
                    return _times.Count == 0 && now >= _blockedUntil;
                }
            }

            private void Trim(DateTime now)
            {
                while (_times.Count > 0 && now - _times.Peek() > FailureWindow)
                {
                    _times.Dequeue();
                }
            }
        }
    }
}
