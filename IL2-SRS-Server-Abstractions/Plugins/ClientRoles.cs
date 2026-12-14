using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Ciribob.IL2.SimpleRadio.Standalone.Server.Plugins
{
    /// <summary>What a role field holds.</summary>
    public enum ClientRoleFieldKind
    {
        /// <summary>Free text, trimmed.</summary>
        Text,

        /// <summary>A coalition, stored as "1" (Allies, Red) or "2" (Axis, Blue).</summary>
        Coalition
    }

    /// <summary>
    /// A value a role needs when it is given to a credential, such as a callsign. Checked before the credential
    /// is saved (<see cref="Check"/>).
    /// </summary>
    public sealed class ClientRoleField
    {
        public const int DefaultMaxLength = 64;

        /// <summary>Allies (Red), as a <see cref="ClientRoleFieldKind.Coalition"/> value.</summary>
        public const string Allies = "1";

        /// <summary>Axis (Blue), as a <see cref="ClientRoleFieldKind.Coalition"/> value.</summary>
        public const string Axis = "2";

        public ClientRoleField(string key, string label, ClientRoleFieldKind kind = ClientRoleFieldKind.Text)
        {
            Key = key;
            Label = label;
            Kind = kind;
        }

        /// <summary>Key of the value in <see cref="ClientRole.Fields"/>, e.g. "callsign".</summary>
        public string Key { get; }

        /// <summary>Label on the Client Access page.</summary>
        public string Label { get; }

        public ClientRoleFieldKind Kind { get; }

        /// <summary>Short help shown under the field, or null.</summary>
        public string Help { get; init; }

        /// <summary>True when the field can't be left empty (the default).</summary>
        public bool Required { get; init; } = true;

        /// <summary>Most characters a text value can have.</summary>
        public int MaxLength { get; init; } = DefaultMaxLength;

        /// <summary>
        /// Checks a value after the built-in checks passed (it is trimmed and, for a coalition, "1" or "2");
        /// returns an error message or null. Not called for an empty optional field.
        /// </summary>
        public Func<string, string> Validator { get; init; }

        /// <summary>
        /// The value as stored: trimmed; a coalition given as allies, axis, red or blue (any case) becomes "1"
        /// or "2". Null becomes an empty string.
        /// </summary>
        public string Normalize(string value)
        {
            value = (value ?? string.Empty).Trim();
            if (Kind != ClientRoleFieldKind.Coalition)
            {
                return value;
            }

            switch (value.ToLowerInvariant())
            {
                case "allies":
                case "red":
                    return Allies;
                case "axis":
                case "blue":
                    return Axis;
                default:
                    return value;
            }
        }

        /// <summary>Checks a value (normalized first); returns an error message or null.</summary>
        public string Check(string value)
        {
            value = Normalize(value);
            if (value.Length == 0)
            {
                return Required ? $"Enter {Label}." : null;
            }

            if (Kind == ClientRoleFieldKind.Coalition)
            {
                if (value != Allies && value != Axis)
                {
                    return $"{Label} must be Allies or Axis.";
                }
            }
            else if (value.Length > MaxLength)
            {
                return $"{Label} can be at most {MaxLength} characters.";
            }

            return Validator?.Invoke(value);
        }
    }

    /// <summary>
    /// A role a credential can give its client, defined by a plugin with
    /// <see cref="ClientRoleExtensions.AddClientRoles"/>. A role does nothing by itself: the plugin's rules
    /// (<see cref="IClientAdmissionRule"/>) and features read it.
    /// </summary>
    public sealed class ClientRoleDefinition
    {
        private static readonly Regex ValidId = new("^[a-z0-9][a-z0-9-]{0,39}$", RegexOptions.CultureInvariant);

        public ClientRoleDefinition(string id, string name, string description, params ClientRoleField[] fields)
        {
            if (!IsValidId(id))
            {
                throw new ArgumentException(
                    $"Role id \"{id}\" must be lowercase letters, digits and hyphens (at most 40).", nameof(id));
            }

            Id = id;
            Name = name;
            Description = description;
            Fields = (fields ?? Array.Empty<ClientRoleField>()).ToArray();
            if (Fields.Select(f => f.Key).Distinct(StringComparer.Ordinal).Count() != Fields.Count)
            {
                throw new ArgumentException($"Role \"{id}\" has two fields with the same key.", nameof(fields));
            }
        }

        /// <summary>Short lowercase id, the same pattern as plugin ids, e.g. "instructor".</summary>
        public string Id { get; }

        /// <summary>Name shown on the Client Access page.</summary>
        public string Name { get; }

        public string Description { get; }

        public IReadOnlyList<ClientRoleField> Fields { get; }

        /// <summary>
        /// True when every SRS client on the server may see that a client has this role, with its field values: the
        /// server puts it in the client's <c>Account</c>, which it sends to all clients. False (the default) keeps
        /// the role on the server, as before; only the server, its admins and plugins see it.
        /// </summary>
        public bool Visible { get; init; }

        public static bool IsValidId(string id) => id != null && ValidId.IsMatch(id);

        /// <summary>The field with this key, or null.</summary>
        public ClientRoleField FindField(string key) => Fields.FirstOrDefault(f => f.Key == key);
    }

    /// <summary>A role given to a credential: the role's id and its field values.</summary>
    public sealed class ClientRole
    {
        private static readonly IReadOnlyDictionary<string, string> NoFields = new Dictionary<string, string>();

        public ClientRole(string id, IReadOnlyDictionary<string, string> fields)
        {
            Id = id;
            Fields = fields == null
                ? NoFields
                : new Dictionary<string, string>(fields, StringComparer.Ordinal);
        }

        public string Id { get; }

        /// <summary>Field values by key; a field left empty may be missing.</summary>
        public IReadOnlyDictionary<string, string> Fields { get; }

        /// <summary>The value of a field, or null.</summary>
        public string Get(string key) => key != null && Fields.TryGetValue(key, out var value) ? value : null;
    }

    /// <summary>A client credential as plugins see it; never the token.</summary>
    public sealed record ClientCredentialInfo(long Id, string Owner, DateTime ExpiresAtUtc);

    /// <summary>Why the admission rules run.</summary>
    public enum ClientAdmissionTrigger
    {
        /// <summary>The client's first message (its SYNC), before other clients hear of it.</summary>
        Connect,

        /// <summary>The client changed its name (and maybe its coalition too), before the change is applied.</summary>
        NameChanged,

        /// <summary>The client changed coalition with the same name, before the change is applied.</summary>
        CoalitionChanged,

        /// <summary>
        /// The rules run again for a connected client with its current name and coalition (so
        /// <see cref="ClientAdmissionContext.PreviousName"/> and <see cref="ClientAdmissionContext.PreviousCoalition"/>
        /// are the current values): after an admin edits its credential's roles, or when a plugin asks with
        /// <see cref="IClientRoles.RecheckAll"/>. Refuse disconnects the client; a flag is reported once while it
        /// stays, and allow clears it.
        /// </summary>
        Recheck
    }

    /// <summary>What a client is, or is about to become, when the admission rules run.</summary>
    public sealed class ClientAdmissionContext
    {
        public string ClientGuid { get; init; }

        /// <summary>The name the client has, or asks for.</summary>
        public string Name { get; init; }

        /// <summary>The coalition the client has, or asks for: 0 spectators, 1 Allies (Red), 2 Axis (Blue).</summary>
        public int Coalition { get; init; }

        /// <summary>The client's IP address.</summary>
        public string IpAddress { get; init; }

        public ClientAdmissionTrigger Trigger { get; init; }

        /// <summary>The name before the change; null on <see cref="ClientAdmissionTrigger.Connect"/>.</summary>
        public string PreviousName { get; init; }

        /// <summary>The coalition before the change; null on <see cref="ClientAdmissionTrigger.Connect"/>.</summary>
        public int? PreviousCoalition { get; init; }

        /// <summary>The credential the client connected with, or null when it sent none.</summary>
        public ClientCredentialInfo Credential { get; init; }

        /// <summary>The credential's roles; empty without a credential.</summary>
        public IReadOnlyList<ClientRole> Roles { get; init; } = Array.Empty<ClientRole>();

        /// <summary>The role with this id, or null.</summary>
        public ClientRole FindRole(string roleId) => Roles.FirstOrDefault(r => r.Id == roleId);
    }

    public enum ClientAdmissionOutcome
    {
        Allow,
        Flag,
        Refuse
    }

    /// <summary>A rule's answer.</summary>
    public sealed class ClientAdmissionDecision
    {
        private ClientAdmissionDecision(ClientAdmissionOutcome outcome, string reason)
        {
            Outcome = outcome;
            Reason = reason;
        }

        /// <summary>Allowed, nothing to report.</summary>
        public static ClientAdmissionDecision Allow { get; } = new(ClientAdmissionOutcome.Allow, null);

        public ClientAdmissionOutcome Outcome { get; }

        /// <summary>Why the client was flagged or refused; shown in the event log.</summary>
        public string Reason { get; }

        /// <summary>Allowed, but reported (a client.flagged event, once while the flag stays).</summary>
        public static ClientAdmissionDecision Flag(string reason) => new(ClientAdmissionOutcome.Flag, reason);

        /// <summary>
        /// Disconnected: on connect before other clients hear of it; on a change without the change being applied
        /// or sent to others (a client.refused event).
        /// </summary>
        public static ClientAdmissionDecision Refuse(string reason) => new(ClientAdmissionOutcome.Refuse, reason);
    }

    /// <summary>
    /// Decides whether a client may connect, or change name or coalition, with the roles it has. Registered with
    /// <see cref="ClientRoleExtensions.AddClientAdmissionRule{T}"/>; every rule runs, and any refusal wins.
    /// </summary>
    /// <remarks>
    /// Rules run on the SRS sync path while the client waits and other clients' messages queue up: answer from
    /// memory, quickly, without I/O, locks held for long or waiting on anything. A rule that throws is logged and
    /// counts as allow.
    /// </remarks>
    public interface IClientAdmissionRule
    {
        /// <summary>Short name shown in client.flagged and client.refused events.</summary>
        string Name { get; }

        ClientAdmissionDecision Evaluate(ClientAdmissionContext context);
    }

    /// <summary>Why a connected client's roles changed.</summary>
    public enum ClientRolesChangeReason
    {
        /// <summary>The client connected with a credential.</summary>
        Connected,

        /// <summary>An admin changed the credential's roles.</summary>
        RolesEdited,

        /// <summary>The credential was revoked; the client is being disconnected.</summary>
        Revoked,

        /// <summary>The credential expired; the client is being disconnected.</summary>
        Expired,

        /// <summary>The client disconnected.</summary>
        Disconnected
    }

    /// <summary>
    /// A connected client's roles changed: <see cref="Roles"/> and <see cref="Credential"/> are what it has now
    /// (empty and null once revoked, expired or disconnected).
    /// </summary>
    public sealed record ClientRolesChange(string ClientGuid, ClientRolesChangeReason Reason,
        ClientCredentialInfo Credential, IReadOnlyList<ClientRole> Roles);

    /// <summary>The roles of connected clients, kept by the server. Injectable by plugins.</summary>
    public interface IClientRoles
    {
        /// <summary>Every role defined by the loaded plugins.</summary>
        IReadOnlyList<ClientRoleDefinition> Definitions { get; }

        /// <summary>The roles of a connected client; empty when it has none or isn't connected.</summary>
        IReadOnlyList<ClientRole> GetRoles(string clientGuid);

        /// <summary>The credential a connected client connected with, or null.</summary>
        ClientCredentialInfo GetCredential(string clientGuid);

        /// <summary>
        /// Raised when a connected client's roles change. Runs on the thread that changed them, which can be the
        /// sync server: don't block or do I/O. A handler that throws is logged and skipped.
        /// </summary>
        event Action<ClientRolesChange> RolesChanged;

        /// <summary>
        /// Runs the admission rules again for every connected client (<see cref="ClientAdmissionTrigger.Recheck"/>),
        /// for example after a plugin setting that a rule reads has changed. A client a rule now refuses is
        /// disconnected (client.refused); a new flag gives client.flagged. <paramref name="reason"/> is shown in
        /// those events (field <c>recheck</c>). Runs on the caller's thread and returns when done; it takes as long
        /// as the rules take, which is quick since they answer from memory. Don't call it from a rule or a
        /// <see cref="RolesChanged"/> handler.
        /// </summary>
        void RecheckAll(string reason);
    }

    /// <summary>Roles a plugin defines, registered with <see cref="ClientRoleExtensions.AddClientRoles"/>.</summary>
    public sealed record ClientRoleRegistration(IReadOnlyList<ClientRoleDefinition> Roles);

    /// <summary>Registers client roles and admission rules.</summary>
    public static class ClientRoleExtensions
    {
        public static IServiceCollection AddClientRoles(this IServiceCollection services,
            params ClientRoleDefinition[] roles)
        {
            return services.AddSingleton(new ClientRoleRegistration(roles));
        }

        /// <summary>Adds a rule; <typeparamref name="T"/> is also registered as itself, as one instance.</summary>
        public static IServiceCollection AddClientAdmissionRule<T>(this IServiceCollection services)
            where T : class, IClientAdmissionRule
        {
            services.TryAddSingleton<T>();
            return services.AddSingleton<IClientAdmissionRule>(provider => provider.GetRequiredService<T>());
        }
    }
}
