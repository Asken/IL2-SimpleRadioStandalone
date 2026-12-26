using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Ciribob.IL2.SimpleRadio.Standalone.Common.Network;
using Ciribob.IL2.SimpleRadio.Standalone.Common.Setting;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Access;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Api;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Audit;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Data;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Events;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Hosting;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Network;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Plugins;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ciribob.IL2.SimpleRadio.Standalone.Server.Tests
{
    /// <summary>Roles the credential tests define, like a plugin would.</summary>
    internal static class TestRoles
    {
        public static readonly ClientRoleDefinition Instructor = new("instructor", "Instructor",
            "Talks to pilots as an instructor.",
            new ClientRoleField("squadron", "Squadron")
            {
                MaxLength = 12,
                Validator = value => value.All(char.IsLetter) ? null : "Squadron can only have letters."
            },
            new ClientRoleField("coalition", "Coalition", ClientRoleFieldKind.Coalition),
            new ClientRoleField("callsign", "Callsign") { Required = false });

        public static readonly ClientRoleDefinition Observer = new("observer", "Observer", "Watches.");

        /// <summary>Shown to every client, like the RCI plugin's controller role.</summary>
        public static readonly ClientRoleDefinition Rci = new("rci", "RCI controller", "Controls a coalition.",
            new ClientRoleField("codename", "Codename"),
            new ClientRoleField("coalition", "Coalition", ClientRoleFieldKind.Coalition))
        {
            Visible = true
        };

        public static ClientRole RciRole(string codename = "RUDY", string coalition = "1") =>
            new("rci", new Dictionary<string, string> { ["codename"] = codename, ["coalition"] = coalition });

        public static ClientRole InstructorRole(string squadron = "Kenway", string coalition = "1") =>
            new("instructor", new Dictionary<string, string> { ["squadron"] = squadron, ["coalition"] = coalition });

        public static ClientRole ObserverRole() => new("observer", null);
    }

    /// <summary>Refuses names starting with REFUSE, flags names containing FLAG, throws on THROW.</summary>
    internal sealed class NameRule : IClientAdmissionRule
    {
        public string Name => "names";

        public ClientAdmissionDecision Evaluate(ClientAdmissionContext context)
        {
            if (context.Name.StartsWith("REFUSE", StringComparison.Ordinal))
            {
                return ClientAdmissionDecision.Refuse("refused name");
            }

            if (context.Name.Contains("THROW", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("rule bug");
            }

            return context.Name.Contains("FLAG", StringComparison.Ordinal)
                ? ClientAdmissionDecision.Flag("flagged name")
                : ClientAdmissionDecision.Allow;
        }
    }

    /// <summary>
    /// A name starting with INST needs the instructor role; without it the rule answers <see cref="Without"/>,
    /// which a test changes the way a plugin setting would (then asks for a recheck).
    /// </summary>
    internal sealed class InstructorNameRule : IClientAdmissionRule
    {
        public string Name => "instructor names";

        public ClientAdmissionOutcome Without { get; set; } = ClientAdmissionOutcome.Refuse;

        public ConcurrentQueue<ClientAdmissionContext> Seen { get; } = new ConcurrentQueue<ClientAdmissionContext>();

        public ClientAdmissionDecision Evaluate(ClientAdmissionContext context)
        {
            Seen.Enqueue(context);
            if (!context.Name.StartsWith("INST", StringComparison.Ordinal) || context.FindRole("instructor") != null)
            {
                return ClientAdmissionDecision.Allow;
            }

            return Without switch
            {
                ClientAdmissionOutcome.Refuse => ClientAdmissionDecision.Refuse("instructor name without the role"),
                ClientAdmissionOutcome.Flag => ClientAdmissionDecision.Flag("instructor name without the role"),
                _ => ClientAdmissionDecision.Allow
            };
        }
    }

    public class ClientCredentialStoreTests : IDisposable
    {
        private readonly TempDirectory _temp = new TempDirectory();
        private readonly SrsDatabase _database;
        private readonly ServerEvents _events = new ServerEvents();
        private readonly List<SrsEvent> _published = new List<SrsEvent>();
        private readonly List<ClientAccess> _accesses = new List<ClientAccess>();

        public ClientCredentialStoreTests()
        {
            _database = _temp.CreateDatabase();
            _events.EventPublished += e => _published.Add(e);
        }

        public void Dispose()
        {
            foreach (var access in _accesses)
            {
                access.Dispose();
            }

            _temp.Dispose();
        }

        private ClientAccess Access(params ClientRoleDefinition[] roles)
        {
            var access = new ClientAccess(new ClientCredentialStore(_database), _events,
                new[] { new ClientRoleRegistration(roles) }, new ServiceCollection().BuildServiceProvider());
            _accesses.Add(access);
            return access;
        }

        [Fact]
        public void IssuesATokenShownOnceAndStoresOnlyItsHash()
        {
            var access = Access(TestRoles.Instructor, TestRoles.Observer);

            var result = access.Issue("  Kenway ", TimeSpan.FromDays(30), " Tuesday ops ",
                new[] { TestRoles.InstructorRole(coalition: "axis") }, "admin");

            Assert.Equal(ClientCredentialOutcome.Done, result.Outcome);
            Assert.StartsWith("srsc_" + result.Credential.Prefix + "_", result.Token);
            Assert.Equal("Kenway", result.Credential.Owner);
            Assert.Equal("Tuesday ops", result.Credential.Note);
            Assert.Equal("admin", result.Credential.CreatedBy);
            var role = Assert.Single(result.Credential.Roles);
            Assert.Equal("2", role.Get("coalition"));
            Assert.Null(role.Get("callsign"));
            Assert.InRange(result.Credential.ExpiresAtUtc, DateTime.UtcNow.AddDays(29.9), DateTime.UtcNow.AddDays(30));

            // Read back by a new instance: the token is nowhere, only its hash.
            var listed = Assert.Single(Access(TestRoles.Instructor).List());
            Assert.Equal(result.Credential.Id, listed.Id);
            Assert.Equal("Kenway", listed.Roles.Single().Get("squadron"));
            using var connection = _database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT owner, prefix, note, hex(token_hash) FROM client_credentials;";
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(Convert.ToHexString(ClientCredentialStore.Hash(result.Token)), reader.GetString(3));
            var secret = result.Token.Substring(result.Token.LastIndexOf('_') + 1);
            for (var i = 0; i < 3; i++)
            {
                Assert.DoesNotContain(secret, reader.GetString(i));
            }

            var issued = Assert.Single(_published, e => e.Type == "admin.client_credential_issued");
            Assert.DoesNotContain(secret, issued.Message + issued.Payload.GetRawText());
        }

        [Theory]
        [InlineData("", 30 * 24, null, "owner", "Enter who the credential is for.")]
        [InlineData("Kenway", 0, null, "durationMinutes", "The credential must expire in 1 hour to 365 days.")]
        [InlineData("Kenway", 366 * 24, null, "durationMinutes", "The credential must expire in 1 hour to 365 days.")]
        [InlineData("Kenway", 24, "x", "note", null)]
        public void ChecksOwnerExpiryAndNote(string owner, int hours, string note, string key, string message)
        {
            var access = Access(TestRoles.Observer);
            if (note != null)
            {
                note = new string('n', ClientAccess.MaxNoteLength + 1);
                message = "The note can be at most 200 characters.";
            }

            var result = access.Issue(owner, TimeSpan.FromHours(hours), note, new[] { TestRoles.ObserverRole() }, "admin");

            Assert.Equal(ClientCredentialOutcome.Invalid, result.Outcome);
            Assert.Equal(message, result.Errors[key]);
            Assert.Null(result.Token);
            Assert.Empty(access.List());
        }

        [Fact]
        public void AcceptsExpiriesFromAnHourToAYear()
        {
            var access = Access(TestRoles.Observer);
            Assert.Equal(ClientCredentialOutcome.Done,
                access.Issue("a", TimeSpan.FromHours(1), null, new[] { TestRoles.ObserverRole() }, "admin").Outcome);
            Assert.Equal(ClientCredentialOutcome.Done,
                access.Issue("b", TimeSpan.FromDays(365), null, new[] { TestRoles.ObserverRole() }, "admin").Outcome);
            Assert.Equal("The owner can be at most 64 characters.", ClientAccess.ValidateOwner(new string('o', 65)));
        }

        [Theory]
        [InlineData("", "1", "roles.instructor.squadron", "Enter Squadron.")]
        [InlineData("Kenwaykenwayk", "1", "roles.instructor.squadron", "Squadron can be at most 12 characters.")]
        [InlineData("Ken way", "1", "roles.instructor.squadron", "Squadron can only have letters.")]
        [InlineData("Kenway", "3", "roles.instructor.coalition", "Coalition must be Allies or Axis.")]
        [InlineData("Kenway", "", "roles.instructor.coalition", "Enter Coalition.")]
        public void ChecksRoleFieldsAgainstTheRole(string squadron, string coalition, string key, string message)
        {
            var access = Access(TestRoles.Instructor);

            var result = access.Issue("Kenway", TimeSpan.FromDays(1), null,
                new[] { TestRoles.InstructorRole(squadron, coalition) }, "admin");

            Assert.Equal(ClientCredentialOutcome.Invalid, result.Outcome);
            Assert.Equal(message, result.Errors[key]);
            Assert.Empty(access.List());
        }

        [Fact]
        public void RefusesUnknownRolesFieldsAndCredentialsWithoutRoles()
        {
            var access = Access(TestRoles.Instructor);

            var unknown = access.Issue("Kenway", TimeSpan.FromDays(1), null,
                new[] { new ClientRole("marshal", null) }, "admin");
            Assert.Equal("Unknown role marshal.", unknown.Errors["roles"]);

            var field = access.Issue("Kenway", TimeSpan.FromDays(1), null, new[]
            {
                new ClientRole("instructor", new Dictionary<string, string>
                {
                    ["squadron"] = "Kenway", ["coalition"] = "1", ["rank"] = "Major"
                })
            }, "admin");
            Assert.Equal("Instructor has no field rank.", field.Errors["roles.instructor.rank"]);

            var none = access.Issue("Kenway", TimeSpan.FromDays(1), null, Array.Empty<ClientRole>(), "admin");
            Assert.Equal("Choose at least one role.", none.Errors["roles"]);
            Assert.Empty(access.List());
        }

        [Fact]
        public void KeepsARoleWhosePluginIsNotLoadedButDoesNotAddOne()
        {
            var issued = Access(TestRoles.Instructor, TestRoles.Observer).Issue("Kenway", TimeSpan.FromDays(1), null,
                new[] { TestRoles.InstructorRole(), TestRoles.ObserverRole() }, "admin");

            // The instructor role's plugin is gone.
            var access = Access(TestRoles.Observer);
            Assert.Null(access.FindDefinition("instructor"));
            Assert.Equal(2, access.Find(issued.Credential.Id).Roles.Count);

            var kept = access.SetRoles(issued.Credential.Id,
                new[] { new ClientRole("instructor", null), TestRoles.ObserverRole() }, "admin");
            Assert.Equal(ClientCredentialOutcome.Done, kept.Outcome);
            Assert.Equal("Kenway", kept.Credential.Roles.Single(r => r.Id == "instructor").Get("squadron"));

            var added = access.SetRoles(issued.Credential.Id,
                new[] { TestRoles.ObserverRole(), new ClientRole("marshal", null) }, "admin");
            Assert.Equal(ClientCredentialOutcome.Invalid, added.Outcome);
            Assert.Equal("Unknown role marshal.", added.Errors["roles"]);

            var dropped = access.SetRoles(issued.Credential.Id, new[] { TestRoles.ObserverRole() }, "admin");
            Assert.Equal("observer", Assert.Single(dropped.Credential.Roles).Id);
            Assert.Contains(_published, e => e.Type == "admin.client_credential_roles_changed");
        }

        [Fact]
        public void RevokesOnce()
        {
            var access = Access(TestRoles.Observer);
            var issued = access.Issue("Kenway", TimeSpan.FromDays(1), null, new[] { TestRoles.ObserverRole() }, "admin");

            var revoked = access.Revoke(issued.Credential.Id, "api:writer");
            Assert.Equal(ClientCredentialOutcome.Done, revoked.Outcome);
            Assert.True(revoked.Credential.IsRevoked);
            Assert.Equal("api:writer", revoked.Credential.RevokedBy);
            Assert.Equal("revoked", revoked.Credential.Status(DateTime.UtcNow));

            Assert.Equal(ClientCredentialOutcome.Revoked, access.Revoke(issued.Credential.Id, "admin").Outcome);
            Assert.Equal(ClientCredentialOutcome.Revoked,
                access.SetRoles(issued.Credential.Id, new[] { TestRoles.ObserverRole() }, "admin").Outcome);
            Assert.Equal(ClientCredentialOutcome.NotFound, access.Revoke(999, "admin").Outcome);
            Assert.Single(_published, e => e.Type == "admin.client_credential_revoked");
        }

        [Fact]
        public void ACredentialExpires()
        {
            var access = Access(TestRoles.Observer);
            var issued = access.Issue("Kenway", TimeSpan.FromHours(2), null, new[] { TestRoles.ObserverRole() }, "admin");

            Assert.True(issued.Credential.IsActive(DateTime.UtcNow));
            Assert.False(issued.Credential.IsActive(DateTime.UtcNow.AddHours(2)));
            Assert.Equal("expired", issued.Credential.Status(DateTime.UtcNow.AddHours(3)));
        }

        [Fact]
        public void RoleIdsFollowThePluginIdPattern()
        {
            Assert.Throws<ArgumentException>(() => new ClientRoleDefinition("MARSHAL", "Marshal", null));
            Assert.Throws<ArgumentException>(() => new ClientRoleDefinition("-marshal", "Marshal", null));
            Assert.Throws<ArgumentException>(() => new ClientRoleDefinition("marshal", "Marshal", null,
                new ClientRoleField("a", "A"), new ClientRoleField("a", "B")));
            Assert.Equal("marshal-2", new ClientRoleDefinition("marshal-2", "Marshal", null).Id);
        }

        [Theory]
        [InlineData("{\"Auth\":\"srsc_a_b\",\"MsgType\":2}", "srsc_a_b")]
        [InlineData("{\"MsgType\":2,\"Client\":{\"Auth\":\"nested\"},\"Auth\":\"top\"}", "top")]
        [InlineData("{\"MsgType\":2,\"Client\":{\"Auth\":\"nested\"}}", null)]
        [InlineData("{\"Auth\":5}", null)]
        [InlineData("{\"Auth\":", null)]
        public void ReadsOnlyTheTopLevelAuthString(string json, string expected)
        {
            Assert.Equal(expected, SRSClientSession.ReadAuth(json));
        }

        [Fact]
        public void BlanksCredentialsInLoggedText()
        {
            var line = "{\"Auth\":\"srsc_abcd_secretsecret\",\"MsgType\":2,\"Client\":{\"Name\":\"x\"";
            var redacted = SRSClientSession.Redact(line);
            Assert.DoesNotContain("secretsecret", redacted);
            Assert.Contains("\"Auth\":\"(redacted)\"", redacted);
            Assert.DoesNotContain("secret", SRSClientSession.Redact("Error converting value srsc_ab-x_secret to type"));
        }
    }

    /// <summary>
    /// The real server with two roles and a rule (as a plugin would add them), and raw SRS clients: credentials
    /// on connect, refusals before anyone hears of the client, revoking, expiry and the API.
    /// </summary>
    [Collection(ServerCollection.Name)]
    public class ClientCredentialServerTests : IAsyncLifetime
    {
        private const string PilotGuid = "CredentialTestPilot001";
        private const string OtherGuid = "CredentialTestOther001";
        private const string WatcherGuid = "CredentialTestWatch001";

        private readonly TempDirectory _data = new TempDirectory();
        private readonly ConcurrentQueue<SrsEvent> _events = new ConcurrentQueue<SrsEvent>();
        private readonly ConcurrentQueue<ClientRolesChange> _roleChanges = new ConcurrentQueue<ClientRolesChange>();
        private WebApplication _app;
        private HttpClient _http;
        private string _writeKey;
        private int _srsPort;

        private ServerState State => _app.Services.GetRequiredService<ServerState>();
        private ClientAccess Access => _app.Services.GetRequiredService<ClientAccess>();
        private InstructorNameRule InstructorRule => _app.Services.GetRequiredService<InstructorNameRule>();

        public async ValueTask InitializeAsync()
        {
            _srsPort = ServerEndToEndTests.FindFreePort();
            ServerPaths.UseDataDirectory(_data.Path);
            _app = Program.BuildApp(StartupArguments.Parse(new[]
            {
                "--urls=http://127.0.0.1:0",
                "--SRS_ADMIN_PASSWORD=correct-horse",
                "--SRS_SERVER_PORT=" + _srsPort
            }), builder =>
            {
                builder.Services.AddClientRoles(TestRoles.Instructor, TestRoles.Observer, TestRoles.Rci);
                builder.Services.AddClientAdmissionRule<NameRule>();
                builder.Services.AddClientAdmissionRule<InstructorNameRule>();
            });
            await _app.StartAsync(TestContext.Current.CancellationToken);
            _app.Services.GetRequiredService<ServerEvents>().EventPublished += e => _events.Enqueue(e);
            _app.Services.GetRequiredService<IClientRoles>().RolesChanged += c => _roleChanges.Enqueue(c);

            _writeKey = _app.Services.GetRequiredService<ApiKeyStore>().Create("writer", ApiScope.Write).Key;
            _http = new HttpClient
            {
                BaseAddress = new Uri(_app.Services.GetRequiredService<IServer>().Features
                    .Get<IServerAddressesFeature>().Addresses.First())
            };
        }

        public async ValueTask DisposeAsync()
        {
            _http?.Dispose();
            if (_app != null)
            {
                await _app.StopAsync();
                await _app.DisposeAsync();
            }

            _data.Dispose();
        }

        [Fact]
        public async Task AValidCredentialGivesTheClientItsRoles()
        {
            var token = Issue("Kenway", TestRoles.InstructorRole(), TestRoles.ObserverRole());

            using var pilot = await Connect(PilotGuid, "Kenway", 1, token);

            var roles = _app.Services.GetRequiredService<IClientRoles>();
            Assert.Equal(new[] { "instructor", "observer" }, roles.GetRoles(PilotGuid).Select(r => r.Id));
            Assert.Equal("Kenway", roles.GetRoles(PilotGuid)[0].Get("squadron"));
            Assert.Equal("Kenway", roles.GetCredential(PilotGuid).Owner);
            Assert.Empty(roles.GetRoles(OtherGuid));
            var change = Assert.Single(_roleChanges);
            Assert.Equal(ClientRolesChangeReason.Connected, change.Reason);
            Assert.Equal(PilotGuid, change.ClientGuid);

            var client = (await Get("/api/v1/clients")).EnumerateArray().Single();
            Assert.Equal("Kenway", client.GetProperty("credentialOwner").GetString());
            Assert.Equal(new[] { "instructor", "observer" },
                client.GetProperty("roles").EnumerateArray().Select(r => r.GetString()));

            var authenticated = Assert.Single(_events, e => e.Type == "client.authenticated");
            Assert.Equal(PilotGuid, authenticated.ClientGuid);
            Assert.Equal("Kenway", authenticated.Payload.GetProperty("credential").GetProperty("owner").GetString());
            Assert.Equal(new[] { "instructor", "observer" }, authenticated.Payload.GetProperty("credential")
                .GetProperty("roles").EnumerateArray().Select(r => r.GetString()));

            // Last used is written later, off the sync path.
            Assert.Null(Access.List().Single().LastUsedAtUtc);
            Access.FlushLastUsed(DateTime.UtcNow);
            Assert.NotNull(Access.List().Single().LastUsedAtUtc);
        }

        [Fact]
        public async Task OnlyVisibleRolesAreInTheAccountEveryClientSees()
        {
            var token = Issue("Kenway", TestRoles.InstructorRole(), TestRoles.RciRole());
            using var watcher = await Connect(WatcherGuid, "Watcher", 1);

            using var pilot = await Connect(PilotGuid, "RUDY", 1, token);

            var account = Client(PilotGuid).Account;
            var role = Assert.Single(account.Roles);
            Assert.Equal("rci", role.Id);
            Assert.Equal("RUDY", role.Get("codename"));
            Assert.Equal("1", role.Get("coalition"));

            // Other clients hear of it with the client; the hidden instructor role, the owner and the token never go.
            var update = (await watcher.ReadAvailable()).Last(m => Mentions(m, PilotGuid));
            var sent = update.GetProperty("Client").GetProperty("Account").GetProperty("Roles");
            Assert.Equal("rci", Assert.Single(sent.EnumerateArray()).GetProperty("Id").GetString());
            Assert.DoesNotContain(watcher.Raw, line => line.Contains("instructor", StringComparison.Ordinal) ||
                                                       line.Contains("Kenway", StringComparison.Ordinal) ||
                                                       line.Contains(token, StringComparison.Ordinal));

            // A client connecting later gets it in its SYNC reply.
            using var other = await Connect(OtherGuid, "Hartmann", 2);
            var listed = other.SyncReply.GetProperty("Clients").EnumerateArray()
                .Single(c => c.GetProperty("ClientGuid").GetString() == PilotGuid);
            Assert.Equal("RUDY", listed.GetProperty("Account").GetProperty("Roles")[0].GetProperty("Fields")
                .GetProperty("codename").GetString());

            // And the RCI bar is shown on this server.
            Assert.Equal("True", other.SyncReply.GetProperty("ServerSettings").GetProperty("RCI_AVAILABLE").GetString());
        }

        [Fact]
        public async Task AnAccountAClientSendsIsNeverKeptOrPassedOn()
        {
            const string claim = ",\"Account\":{\"Roles\":[{\"Id\":\"rci\",\"Fields\":{\"codename\":\"FAKE\",\"coalition\":\"1\"}}]}";
            using var watcher = await Connect(WatcherGuid, "Watcher", 1);

            // Without a credential: claimed in the SYNC, in an UPDATE and in a RADIO_UPDATE.
            var pilot = await Open();
            await pilot.Send(Sync(PilotGuid, "FAKE___RCI", 1).Replace("\"Coalition\":1}", "\"Coalition\":1" + claim + "}"));
            await WaitFor(() => Client(PilotGuid) != null);
            Assert.Null(Client(PilotGuid).Account);
            await pilot.Send(Update(0, PilotGuid, "FAKE___RCI", 1).Replace("\"Coalition\":1}", "\"Coalition\":1" + claim + "}"));
            await pilot.Send(Update(3, PilotGuid, "FAKE___RCI two", 1).Replace("\"Coalition\":1}", "\"Coalition\":1" + claim + "}"));
            await WaitFor(() => Client(PilotGuid)?.Name == "FAKE___RCI two");
            Assert.Null(Client(PilotGuid).Account);

            // With a credential: the server's account stays, whatever the client claims.
            using var rudy = await Connect(OtherGuid, "RUDY", 1, Issue("Rudy", TestRoles.RciRole()));
            await rudy.Send(Update(0, OtherGuid, "RUDY renamed", 1).Replace("\"Coalition\":1}", "\"Coalition\":1" + claim + "}"));
            await WaitFor(() => Client(OtherGuid)?.Name == "RUDY renamed");
            Assert.Equal("RUDY", Assert.Single(Client(OtherGuid).Account.Roles).Get("codename"));

            Assert.DoesNotContain(watcher.Raw, line => line.Contains("FAKE\"", StringComparison.Ordinal) &&
                                                       line.Contains("codename", StringComparison.Ordinal));
            pilot.Dispose();
        }

        [Fact]
        public async Task EditingRolesSendsTheChangedAccount()
        {
            var token = Issue("Rudy", TestRoles.RciRole(), TestRoles.ObserverRole());
            var id = Access.List().Single().Id;
            using var watcher = await Connect(WatcherGuid, "Watcher", 1);
            using var pilot = await Connect(PilotGuid, "RUDY", 1, token);
            await watcher.ReadAvailable();

            // A hidden role changing sends nothing.
            Assert.Equal(ClientCredentialOutcome.Done,
                Access.SetRoles(id, new[] { TestRoles.RciRole() }, "admin").Outcome);
            Assert.DoesNotContain(await watcher.ReadAvailable(), m => Mentions(m, PilotGuid));

            Assert.Equal(ClientCredentialOutcome.Done,
                Access.SetRoles(id, new[] { TestRoles.RciRole("BLAZE") }, "admin").Outcome);
            var renamed = (await watcher.ReadAvailable()).Single(m => Mentions(m, PilotGuid));
            Assert.Equal("BLAZE", renamed.GetProperty("Client").GetProperty("Account").GetProperty("Roles")[0]
                .GetProperty("Fields").GetProperty("codename").GetString());

            Assert.Equal(ClientCredentialOutcome.Done,
                Access.SetRoles(id, new[] { TestRoles.ObserverRole() }, "admin").Outcome);
            var gone = (await watcher.ReadAvailable()).Single(m => Mentions(m, PilotGuid));
            Assert.False(gone.GetProperty("Client").TryGetProperty("Account", out _));
            Assert.Null(Client(PilotGuid).Account);
        }

        [Fact]
        public async Task ClientsWithoutAuthHaveNoRoles()
        {
            Issue("Kenway", TestRoles.ObserverRole());
            using var pilot = await Connect(PilotGuid, "Pilot", 1);

            var client = (await Get("/api/v1/clients")).EnumerateArray().Single();
            Assert.Equal(JsonValueKind.Null, client.GetProperty("credentialOwner").ValueKind);
            Assert.Empty(client.GetProperty("roles").EnumerateArray());
            Assert.DoesNotContain(_events, e => e.Type == "client.authenticated");
            Assert.Empty(_roleChanges);
        }

        [Fact]
        public async Task ABadCredentialIsRefusedAndRepeatedFailuresAreRateLimited()
        {
            var valid = Issue("Kenway", TestRoles.ObserverRole());
            var revoked = Issue("Hartmann", TestRoles.ObserverRole());
            Access.Revoke(Access.List().Single(c => c.Owner == "Hartmann").Id, "admin");

            foreach (var bad in new[] { "srsc_nope_nope", "not a token", revoked, valid + "x" })
            {
                using var connection = await Open();
                await connection.Send(Sync(PilotGuid, "Pilot", 1, bad));
                Assert.True(await connection.IsClosed());
                Assert.DoesNotContain(await connection.ReadAvailable(), m => m.GetProperty("MsgType").GetInt32() == 2);
            }

            Assert.Empty(State.GetClients());
            var failures = _events.Where(e => e.Type == "auth.client_credential_failed").ToList();
            Assert.Equal(new[] { "unknown credential", "unknown credential", "credential revoked", "unknown credential" },
                failures.Select(e => e.Payload.GetProperty("reason").GetString()));
            Assert.Equal("Hartmann", failures[2].Payload.GetProperty("credential").GetProperty("owner").GetString());

            // Three failures don't lock anything: the valid token still gets in.
            using (var good = await Connect(PilotGuid, "Pilot", 1, valid))
            {
                Assert.Equal("Kenway", Access.GetCredential(PilotGuid).Owner);
            }

            await WaitFor(() => Client(PilotGuid) == null);

            // Clients without Auth are not affected.
            using var plain = await Connect(OtherGuid, "Plain", 1);
            Assert.Single(State.GetClients());
        }

        [Fact]
        public async Task ARefusedClientIsNeverAnnouncedAndGetsNoSync()
        {
            using var watcher = await Connect(WatcherGuid, "Watcher", 1);

            using var refused = await Open();
            await refused.Send(Sync(PilotGuid, "REFUSE me", 1));

            Assert.True(await refused.IsClosed());
            Assert.DoesNotContain(await refused.ReadAvailable(), m => m.GetProperty("MsgType").GetInt32() == 2);
            Assert.DoesNotContain(await watcher.ReadAvailable(), m => Mentions(m, PilotGuid));
            Assert.DoesNotContain(State.GetClients(), c => c.ClientGuid == PilotGuid);
            var refusal = Assert.Single(_events, e => e.Type == "client.refused");
            Assert.Equal("names", refusal.Payload.GetProperty("rule").GetString());
            Assert.Equal("refused name", refusal.Payload.GetProperty("reason").GetString());
            Assert.Equal("connect", refusal.Payload.GetProperty("trigger").GetString());
            Assert.DoesNotContain(_events, e => e.Type == "client.connected" && e.ClientGuid == PilotGuid);
        }

        [Fact]
        public async Task ARefusedRenameDisconnectsWithoutBeingSent()
        {
            using var watcher = await Connect(WatcherGuid, "Watcher", 1);
            using var pilot = await Connect(PilotGuid, "Pilot", 1);
            await watcher.ReadAvailable();

            await pilot.Send(Update(0, PilotGuid, "REFUSE renamed", 1));

            Assert.True(await pilot.IsClosed());
            var seen = await watcher.ReadAvailable();
            Assert.DoesNotContain(seen, m => m.ToString().Contains("REFUSE renamed", StringComparison.Ordinal));
            Assert.DoesNotContain(State.GetClients(), c => c.ClientGuid == PilotGuid);
            var refusal = Assert.Single(_events, e => e.Type == "client.refused");
            Assert.Equal("name_changed", refusal.Payload.GetProperty("trigger").GetString());
            Assert.Equal("REFUSE renamed", refusal.Payload.GetProperty("requestedName").GetString());
            Assert.Equal("Pilot", refusal.Payload.GetProperty("client").GetProperty("name").GetString());
            Assert.DoesNotContain(_events, e => e.Type == "client.name_changed");
        }

        [Fact]
        public async Task ASecondSyncDoesNotChangeTheClientOrGetPastTheRules()
        {
            using var watcher = await Connect(WatcherGuid, "Watcher", 1);
            using var pilot = await Connect(PilotGuid, "Pilot", 1);
            await watcher.ReadAvailable();

            // A name the rules refuse, and another coalition, in a SYNC after the first.
            await pilot.Send(Sync(PilotGuid, "REFUSE renamed", 2));

            var seen = await watcher.ReadAvailable();
            var update = Assert.Single(seen, m => Mentions(m, PilotGuid));
            Assert.Equal("Pilot", update.GetProperty("Client").GetProperty("Name").GetString());
            Assert.Equal(1, update.GetProperty("Client").GetProperty("Coalition").GetInt32());
            Assert.DoesNotContain(watcher.Raw, line => line.Contains("REFUSE renamed", StringComparison.Ordinal));
            Assert.Equal("Pilot", Client(PilotGuid).Name);
            Assert.Equal(1, Client(PilotGuid).Coalition);
        }

        /// <summary>Gives Pilot, on either side, a roster assignment, and waits until the server has it.</summary>
        private async Task UseRoster()
        {
            File.WriteAllText(_data.File("pilots.json"), """
                {"players":[
                  {"name":"Pilot","coalitionCode":1,"callsign":"EAGLE","Vehicle":"Mosquito","Airfield":"Bierset"},
                  {"name":"Pilot","coalitionCode":2,"callsign":"RAVEN","Vehicle":"Ju 88","Airfield":"Bonn"}
                ]}
                """);
            Assert.Null(ServerSettingsStore.Instance.Set(ServerSettingsKeys.ASSIGNED_CALLSIGNS_JSON_FILE, "pilots.json"));
            await WaitFor(() => Client(PilotGuid)?.AssignedCallsign == "EAGLE");
        }

        [Fact]
        public async Task AChangedAccountShowsTheRosterAssignmentOnlyToItsOwnSide()
        {
            var token = Issue("Rudy", TestRoles.RciRole());
            var id = Access.List().Single().Id;
            using var ally = await Connect(WatcherGuid, "Ally", 1);
            using var enemy = await Connect(OtherGuid, "Enemy", 2);
            using var pilot = await Connect(PilotGuid, "Pilot", 1, token);
            await UseRoster();
            await ally.ReadAvailable();
            await enemy.ReadAvailable();

            Assert.Equal(ClientCredentialOutcome.Done,
                Access.SetRoles(id, new[] { TestRoles.RciRole("BLAZE") }, "admin").Outcome);

            // Both sides hear of the account; only the client's own side gets its assignment with it.
            var toAlly = (await ally.ReadAvailable()).Single(m => Mentions(m, PilotGuid)).GetProperty("Client");
            var toEnemy = (await enemy.ReadAvailable()).Single(m => Mentions(m, PilotGuid)).GetProperty("Client");
            Assert.Contains("BLAZE", toAlly.ToString(), StringComparison.Ordinal);
            Assert.Contains("BLAZE", toEnemy.ToString(), StringComparison.Ordinal);
            Assert.Equal("EAGLE", toAlly.GetProperty("AssignedCallsign").GetString());
            Assert.Equal("Bierset", toAlly.GetProperty("AssignedAirfield").GetString());
            Assert.DoesNotContain(enemy.Raw, line => line.Contains("EAGLE", StringComparison.Ordinal) ||
                                                     line.Contains("Mosquito", StringComparison.Ordinal) ||
                                                     line.Contains("Bierset", StringComparison.Ordinal));
        }

        [Fact]
        public async Task ASecondSyncDoesNotShowTheOtherSidesRoster()
        {
            using var pilot = await Connect(PilotGuid, "Pilot", 1);
            using var enemy = await Connect(OtherGuid, "Enemy", 2);
            await UseRoster();
            await enemy.ReadAvailable();

            // Claims the pilot's side, which only an UPDATE that the rules check can change to.
            await enemy.Send(Sync(OtherGuid, "Enemy", 1));

            Assert.Contains(await enemy.ReadAvailable(), m => m.GetProperty("MsgType").GetInt32() == 2);
            Assert.DoesNotContain(enemy.Raw, line => line.Contains("EAGLE", StringComparison.Ordinal));
            Assert.Equal(2, Client(OtherGuid).Coalition);
        }

        [Fact]
        public async Task AConnectionThatNeverEndsItsMessageIsClosed()
        {
            using var endless = await Open();
            var chunk = new string('x', 8 * 1024);
            for (var sent = 0; sent <= SRSClientSession.MaxMessageLength; sent += chunk.Length)
            {
                await endless.SendRaw(chunk);
            }

            Assert.True(await endless.IsClosed());
            await WaitFor(() => _events.Any(e => e.Message.EndsWith(": message too long", StringComparison.Ordinal)));

            // A long line that does end is refused the same way, and the server goes on serving others.
            using var oversized = await Open();
            await oversized.Send(Sync(PilotGuid, new string('n', SRSClientSession.MaxMessageLength), 1));
            Assert.True(await oversized.IsClosed());
            using var pilot = await Connect(PilotGuid, "Pilot", 1);
            Assert.Single(State.GetClients());
        }

        [Fact]
        public async Task LongNamesAreCutAndLongClientIdsRefused()
        {
            using var watcher = await Connect(WatcherGuid, "Watcher", 1);
            var longName = new string('n', ServerSync.MaxClientNameLength + 50);

            using var pilot = await Connect(PilotGuid, longName, 1);
            Assert.Equal(ServerSync.MaxClientNameLength, Client(PilotGuid).Name.Length);
            await pilot.Send(Update(0, PilotGuid, "r" + longName, 1));
            await WaitFor(() => Client(PilotGuid).Name.StartsWith('r'));
            Assert.Equal(ServerSync.MaxClientNameLength, Client(PilotGuid).Name.Length);
            await watcher.ReadAvailable();
            Assert.DoesNotContain(watcher.Raw, line => line.Contains(longName, StringComparison.Ordinal));

            using var refused = await Open();
            await refused.Send(Sync(OtherGuid + "x", "Other", 1));
            Assert.True(await refused.IsClosed());
            Assert.Equal(2, State.GetClients().Count);
        }

        [Fact]
        public async Task AClientWithoutRadiosDoesNotStopVoiceForOthers()
        {
            using var speaker = await Connect(PilotGuid, "Speaker", 1);
            using var listener = await Connect(OtherGuid, "Listener", 1);
            using var listenerVoice = await OpenVoice(OtherGuid);
            await listener.Send(RadioUpdate(OtherGuid, "Listener", 1, TunedState));
            await WaitFor(() => Client(OtherGuid).GameState != null);

            // A third client with a voice link, whose state has no radios, or radios that are null.
            using var broken = await Connect(WatcherGuid, "Broken", 1);
            using var brokenVoice = await OpenVoice(WatcherGuid);
            await broken.Send(RadioUpdate(WatcherGuid, "Broken", 1, "{\"radios\":null}"));
            await WaitFor(() => Client(WatcherGuid).GameState != null);
            await SendVoice(PilotGuid, PilotGuid);
            Assert.Equal(PilotGuid, (await ReceiveVoice(listenerVoice)).Guid);

            // Other clients read radios 1 and 2 of everyone without checking, so what the server keeps and sends
            // on always has all three: no list, an empty or short one, or one with a radio missing is replaced.
            var unitId = 7;
            foreach (var radios in new[]
                     {
                         "null", "[]", "[null,null]", "[{\"freq\":251000000.0,\"modulation\":0}]",
                         "[{\"freq\":10000.0,\"modulation\":2},null,{\"freq\":252000000.0,\"modulation\":3}]"
                     })
            {
                var sent = unitId++;
                await broken.Send(RadioUpdate(WatcherGuid, "Broken", 1, "{\"radios\":" + radios + ",\"unitId\":" + sent + "}"));
                await WaitFor(() => Client(WatcherGuid).GameState.unitId == sent);
                Assert.True(ServerSync.HasAllRadios(Client(WatcherGuid).GameState.radios), radios + " was kept");
                await SendVoice(PilotGuid, PilotGuid);
                Assert.Equal(PilotGuid, (await ReceiveVoice(listenerVoice)).Guid);
            }

            // A complete list is kept as it was sent.
            await broken.Send(RadioUpdate(WatcherGuid, "Broken", 1, TunedState.Replace("252000000.0", "253000000.0")));
            await WaitFor(() => Client(WatcherGuid).GameState.radios[2].freq == 253000000.0);
        }

        [Fact]
        public async Task VoiceIsAlwaysHeardAsTheClientThatSentIt()
        {
            using var speaker = await Connect(PilotGuid, "Speaker", 1);
            using var listener = await Connect(OtherGuid, "Listener", 1);
            using var bystander = await Connect(WatcherGuid, "Bystander", 1);
            using var listenerVoice = await OpenVoice(OtherGuid);
            await listener.Send(RadioUpdate(OtherGuid, "Listener", 1, TunedState));
            await WaitFor(() => Client(OtherGuid).GameState != null);

            // The speaker names another client as the one speaking.
            await SendVoice(PilotGuid, WatcherGuid);

            var heard = await ReceiveVoice(listenerVoice);
            Assert.Equal(PilotGuid, heard.Guid);
            Assert.Equal(PilotGuid, heard.OriginalClientGuid);

            // Something too short to be voice, ending in the speaker's guid, is dropped.
            using (var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                await udp.SendAsync(Encoding.ASCII.GetBytes("x" + PilotGuid), new IPEndPoint(IPAddress.Loopback, _srsPort),
                    TestContext.Current.CancellationToken);
            }

            await SendVoice(PilotGuid, PilotGuid);
            Assert.Equal(PilotGuid, (await ReceiveVoice(listenerVoice)).OriginalClientGuid);
        }

        [Fact]
        public async Task AMutedClientStaysMutedWhenItReconnects()
        {
            var first = await Connect(PilotGuid, "Pilot", 1);
            Assert.True(State.SetClientMuted(PilotGuid, true));

            // The same client again before the server noticed the old connection had gone.
            var second = await Connect(PilotGuid, "Pilot", 1);
            Assert.True(await first.IsClosed());
            Assert.True(Client(PilotGuid).Muted);
            first.Dispose();

            // After a restart the SRS client has a new guid: the same name from the same address is still muted.
            second.Dispose();
            await WaitFor(() => Client(PilotGuid) == null);
            using var restarted = await Connect(OtherGuid, "pilot", 1);
            Assert.True(Client(OtherGuid).Muted);
            using var neighbour = await Connect(WatcherGuid, "Neighbour", 1);
            Assert.False(Client(WatcherGuid).Muted);

            // Unmuted is remembered as well.
            Assert.True(State.SetClientMuted(OtherGuid, false));
            restarted.Dispose();
            await WaitFor(() => Client(OtherGuid) == null);
            using var again = await Connect(PilotGuid, "Pilot", 1);
            Assert.False(Client(PilotGuid).Muted);
        }

        [Fact]
        public async Task AFlagIsReportedOnceWhileItApplies()
        {
            using var pilot = await Connect(PilotGuid, "FLAG pilot", 1);
            await pilot.Send(Update(0, PilotGuid, "FLAG pilot", 2));
            await pilot.Send(Update(3, PilotGuid, "FLAG pilot", 1));
            await pilot.Send(Update(0, PilotGuid, "FLAG pilot again", 1));
            await WaitFor(() => Client(PilotGuid)?.Name == "FLAG pilot again");

            var flag = Assert.Single(_events, e => e.Type == "client.flagged");
            Assert.Equal("flagged name", flag.Payload.GetProperty("reason").GetString());
            Assert.Equal("connect", flag.Payload.GetProperty("trigger").GetString());

            // Once the flag is gone, it is new again when it comes back.
            await pilot.Send(Update(0, PilotGuid, "Pilot", 1));
            await pilot.Send(Update(0, PilotGuid, "FLAG pilot", 1));
            await WaitFor(() => Client(PilotGuid)?.Name == "FLAG pilot");
            Assert.Equal(2, _events.Count(e => e.Type == "client.flagged"));
        }

        [Fact]
        public async Task ARuleThatThrowsAllows()
        {
            using var pilot = await Connect(PilotGuid, "THROW pilot", 1);
            Assert.NotNull(Client(PilotGuid));
        }

        [Fact]
        public async Task RevokingDisconnectsTheClient()
        {
            var token = Issue("Kenway", TestRoles.InstructorRole());
            var id = Access.List().Single().Id;
            using var pilot = await Connect(PilotGuid, "Kenway", 1, token);

            using (var request = ServerEndToEndTests.Authorized(HttpMethod.Delete, $"/api/v1/client-credentials/{id}", _writeKey))
            using (var response = await _http.SendAsync(request, TestContext.Current.CancellationToken))
            {
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            }

            Assert.True(await pilot.IsClosed());
            await WaitFor(() => Client(PilotGuid) == null);
            Assert.Contains(_roleChanges, c => c.Reason == ClientRolesChangeReason.Revoked && c.ClientGuid == PilotGuid);
            Assert.DoesNotContain(_roleChanges, c => c.Reason == ClientRolesChangeReason.Disconnected);
            var revoked = Assert.Single(_events, e => e.Type == "admin.client_credential_revoked");
            Assert.Equal("api:writer", revoked.Actor);
            Assert.Equal(PilotGuid, revoked.Payload.GetProperty("disconnectedClient").GetString());

            using (var again = ServerEndToEndTests.Authorized(HttpMethod.Delete, $"/api/v1/client-credentials/{id}", _writeKey))
            using (var response = await _http.SendAsync(again, TestContext.Current.CancellationToken))
            {
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            }

            using (var missing = ServerEndToEndTests.Authorized(HttpMethod.Delete, "/api/v1/client-credentials/999", _writeKey))
            using (var response = await _http.SendAsync(missing, TestContext.Current.CancellationToken))
            {
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }

            // The revoked token no longer gets in.
            using var retry = await Open();
            await retry.Send(Sync(PilotGuid, "Kenway", 1, token));
            Assert.True(await retry.IsClosed());
        }

        [Fact]
        public async Task EditingRolesRunsTheRulesAgainAndRefusesWhatTheyNowRefuse()
        {
            var token = Issue("Kenway", TestRoles.InstructorRole());
            var id = Access.List().Single().Id;
            using var watcher = await Connect(WatcherGuid, "Watcher", 1);
            using var pilot = await Connect(PilotGuid, "INST Kenway", 1, token);
            Assert.DoesNotContain(_events, e => e.Type == "client.refused");

            // Keeping the role changes nothing.
            Assert.Equal(ClientCredentialOutcome.Done,
                Access.SetRoles(id, new[] { TestRoles.InstructorRole(), TestRoles.ObserverRole() }, "admin").Outcome);
            Assert.False(await pilot.IsClosed(TimeSpan.FromMilliseconds(300)));
            var recheck = InstructorRule.Seen.Last();
            Assert.Equal(ClientAdmissionTrigger.Recheck, recheck.Trigger);
            Assert.Equal("INST Kenway", recheck.Name);
            Assert.Equal("INST Kenway", recheck.PreviousName);
            Assert.Equal(1, recheck.PreviousCoalition);
            Assert.Equal(new[] { "instructor", "observer" }, recheck.Roles.Select(r => r.Id));

            // Losing the role the rule needs disconnects the client.
            using (var request = ServerEndToEndTests.Authorized(HttpMethod.Put, $"/api/v1/client-credentials/{id}/roles", _writeKey))
            {
                request.Content = JsonContent.Create(new { roles = new object[] { new { id = "observer" } } });
                using var response = await _http.SendAsync(request, TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            Assert.True(await pilot.IsClosed());
            await WaitFor(() => Client(PilotGuid) == null);
            Assert.NotNull(Client(WatcherGuid));
            var refusal = Assert.Single(_events, e => e.Type == "client.refused");
            Assert.Equal("instructor names", refusal.Payload.GetProperty("rule").GetString());
            Assert.Equal("recheck", refusal.Payload.GetProperty("trigger").GetString());
            Assert.Equal(ClientAccess.RolesEditedRecheck, refusal.Payload.GetProperty("recheck").GetString());
            Assert.Equal(id, refusal.Payload.GetProperty("credential").GetProperty("id").GetInt64());
        }

        [Fact]
        public async Task EditingRolesFlagsOnceAndClearsTheFlag()
        {
            InstructorRule.Without = ClientAdmissionOutcome.Flag;
            var token = Issue("Kenway", TestRoles.InstructorRole());
            var id = Access.List().Single().Id;
            using var pilot = await Connect(PilotGuid, "INST Kenway", 1, token);

            Access.SetRoles(id, new[] { TestRoles.ObserverRole() }, "admin");
            var flag = Assert.Single(_events, e => e.Type == "client.flagged");
            Assert.Equal("recheck", flag.Payload.GetProperty("trigger").GetString());
            Assert.Equal("instructor name without the role", flag.Payload.GetProperty("reason").GetString());

            // Still flagged: not reported again.
            Access.SetRoles(id, new[] { TestRoles.ObserverRole() }, "admin");
            Assert.Single(_events, e => e.Type == "client.flagged");

            // Allowed clears the flag, so it is new again when it comes back.
            Access.SetRoles(id, new[] { TestRoles.InstructorRole() }, "admin");
            Access.SetRoles(id, new[] { TestRoles.ObserverRole() }, "admin");
            Assert.Equal(2, _events.Count(e => e.Type == "client.flagged"));
            Assert.False(await pilot.IsClosed(TimeSpan.FromMilliseconds(300)));
        }

        [Fact]
        public async Task RecheckAllAppliesARuleThatChanged()
        {
            InstructorRule.Without = ClientAdmissionOutcome.Flag;
            using var honest = await Connect(OtherGuid, "Pilot", 1);
            using var pilot = await Connect(PilotGuid, "INST Bob", 2);
            var flag = Assert.Single(_events, e => e.Type == "client.flagged");
            Assert.Equal("connect", flag.Payload.GetProperty("trigger").GetString());

            var roles = _app.Services.GetRequiredService<IClientRoles>();
            roles.RecheckAll("test setting changed");
            Assert.Single(_events, e => e.Type == "client.flagged");
            Assert.Contains(InstructorRule.Seen, c => c.Trigger == ClientAdmissionTrigger.Recheck &&
                                                      c.ClientGuid == OtherGuid && c.PreviousName == "Pilot");

            InstructorRule.Without = ClientAdmissionOutcome.Refuse;
            roles.RecheckAll("test setting changed");

            Assert.True(await pilot.IsClosed());
            await WaitFor(() => Client(PilotGuid) == null);
            Assert.NotNull(Client(OtherGuid));
            Assert.False(await honest.IsClosed(TimeSpan.FromMilliseconds(300)));
            var refusal = Assert.Single(_events, e => e.Type == "client.refused");
            Assert.Equal("recheck", refusal.Payload.GetProperty("trigger").GetString());
            Assert.Equal("test setting changed", refusal.Payload.GetProperty("recheck").GetString());
            Assert.Equal("INST Bob", refusal.Payload.GetProperty("client").GetProperty("name").GetString());
        }

        [Fact]
        public async Task CredentialsCanBeListedByRole()
        {
            Issue("Kenway", TestRoles.InstructorRole());
            Issue("Hartmann", TestRoles.ObserverRole());
            Issue("Both", TestRoles.InstructorRole(), TestRoles.ObserverRole());

            var all = await Get("/api/v1/client-credentials");
            Assert.Equal(3, all.GetArrayLength());
            var instructors = await Get("/api/v1/client-credentials?role=instructor");
            Assert.Equal(new[] { "Both", "Kenway" },
                instructors.EnumerateArray().Select(c => c.GetProperty("owner").GetString()).OrderBy(o => o));
            Assert.Equal(0, (await Get("/api/v1/client-credentials?role=nobody")).GetArrayLength());
        }

        [Fact]
        public async Task OneClientAtATimePerCredential()
        {
            var token = Issue("Kenway", TestRoles.InstructorRole());
            using var first = await Connect(PilotGuid, "Kenway", 1, token);

            using var second = await Open();
            await second.Send(Sync(OtherGuid, "Kenway too", 1, token));
            Assert.True(await second.IsClosed());
            Assert.Null(Client(OtherGuid));
            var refusal = Assert.Single(_events, e => e.Type == "client.refused");
            Assert.Equal("credential", refusal.Payload.GetProperty("rule").GetString());
            Assert.Equal("credential already in use by another client",
                refusal.Payload.GetProperty("reason").GetString());

            // The same client reconnecting from the same address takes its guid and credential over.
            using var again = await Connect(PilotGuid, "Kenway", 1, token);
            Assert.True(await first.IsClosed());
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.Equal("instructor", Assert.Single(Access.GetRoles(PilotGuid)).Id);
            Assert.NotNull(Access.GetConnectedClient(Access.List().Single().Id));

            // Once it leaves, the credential is free.
            again.Dispose();
            await WaitFor(() => Client(PilotGuid) == null);
            await WaitFor(() => _roleChanges.Any(c => c.Reason == ClientRolesChangeReason.Disconnected));
            using var other = await Connect(OtherGuid, "Kenway", 1, token);
            Assert.Equal("Kenway", Access.GetCredential(OtherGuid).Owner);
        }

        [Fact]
        public async Task AnExpiredCredentialIsDisconnectedAndRefused()
        {
            var token = Issue("Kenway", TestRoles.ObserverRole());
            using var pilot = await Connect(PilotGuid, "Kenway", 1, token);

            Access.CheckExpiry(DateTime.UtcNow.AddDays(31));

            Assert.True(await pilot.IsClosed());
            var refusal = Assert.Single(_events, e => e.Type == "client.refused");
            Assert.Equal("credential expired", refusal.Payload.GetProperty("reason").GetString());
            Assert.Contains(_roleChanges, c => c.Reason == ClientRolesChangeReason.Expired);

            using (var connection = _app.Services.GetRequiredService<SrsDatabase>().Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE client_credentials SET expires_at = '2020-01-01T00:00:00.0000000Z';";
                command.ExecuteNonQuery();
            }

            Access.Reload();
            using var retry = await Open();
            await retry.Send(Sync(PilotGuid, "Kenway", 1, token));
            Assert.True(await retry.IsClosed());
            Assert.Equal("credential expired",
                _events.Last(e => e.Type == "auth.client_credential_failed").Payload.GetProperty("reason").GetString());
        }

        [Fact]
        public async Task TheApiIssuesOnceAndNeverShowsTheTokenAgain()
        {
            var token = TestContext.Current.CancellationToken;
            // Everything the server logs while this runs (tests don't log to files).
            var logged = new NLog.Targets.MemoryTarget("credential-test")
            {
                Layout = "${message} ${exception:format=tostring}"
            };
            var previousLogging = NLog.LogManager.Configuration;
            var logging = new NLog.Config.LoggingConfiguration();
            logging.AddRule(NLog.LogLevel.Trace, NLog.LogLevel.Fatal, logged);
            NLog.LogManager.Configuration = logging;
            try
            {
                await IssueThroughTheApi(logged, token);
            }
            finally
            {
                NLog.LogManager.Configuration = previousLogging;
            }
        }

        private async Task IssueThroughTheApi(NLog.Targets.MemoryTarget logged, System.Threading.CancellationToken token)
        {
            var roles = await Get("/api/v1/client-roles");
            Assert.Equal(new[] { "instructor", "observer", "rci" }, roles.EnumerateArray().Select(r => r.GetProperty("id").GetString()));
            Assert.Equal("Coalition", roles[0].GetProperty("fields")[1].GetProperty("kind").GetString());
            Assert.Equal(new[] { false, false, true }, roles.EnumerateArray().Select(r => r.GetProperty("visible").GetBoolean()));

            using var invalid = ServerEndToEndTests.Authorized(HttpMethod.Post, "/api/v1/client-credentials", _writeKey);
            invalid.Content = JsonContent.Create(new
            {
                owner = "",
                roles = new object[] { new { id = "instructor", fields = new { squadron = "Kenway", coalition = "5" } } }
            });
            using (var response = await _http.SendAsync(invalid, token))
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                var body = await response.Content.ReadFromJsonAsync<JsonElement>(token);
                Assert.Equal("Enter who the credential is for.", body.GetProperty("errors").GetProperty("owner").GetString());
                Assert.Equal("Coalition must be Allies or Axis.",
                    body.GetProperty("errors").GetProperty("roles.instructor.coalition").GetString());
            }

            using var issue = ServerEndToEndTests.Authorized(HttpMethod.Post, "/api/v1/client-credentials", _writeKey);
            issue.Content = JsonContent.Create(new
            {
                owner = "Kenway",
                durationMinutes = 120,
                roles = new object[] { new { id = "instructor", fields = new { squadron = "Kenway", coalition = "allies" } } }
            });
            string issued;
            long id;
            using (var response = await _http.SendAsync(issue, token))
            {
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                var body = await response.Content.ReadFromJsonAsync<JsonElement>(token);
                issued = body.GetProperty("token").GetString();
                id = body.GetProperty("credential").GetProperty("id").GetInt64();
                Assert.Equal($"/api/v1/client-credentials/{id}", response.Headers.Location?.OriginalString);
                Assert.Equal("1", body.GetProperty("credential").GetProperty("roles")[0].GetProperty("fields")
                    .GetProperty("coalition").GetString());
            }

            Assert.StartsWith("srsc_", issued);
            var secret = issued.Substring(issued.LastIndexOf('_') + 1);

            using var setRoles = ServerEndToEndTests.Authorized(HttpMethod.Put, $"/api/v1/client-credentials/{id}/roles", _writeKey);
            setRoles.Content = JsonContent.Create(new { roles = new object[] { new { id = "observer" } } });
            using (var response = await _http.SendAsync(setRoles, token))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            using var pilot = await Connect(PilotGuid, "Kenway", 1, issued);
            using var garbled = await Open();
            await garbled.Send("{\"Auth\":\"" + issued + "\",\"MsgType\":2,\"Client\":{\"ClientGuid\":5,");
            await garbled.Send("{\"Auth\":\"" + issued + "\",\"Version\":\"1.0.5.1\",\"MsgType\":\"nope\"}");

            foreach (var path in new[] { "/api/v1/client-credentials", $"/api/v1/client-credentials/{id}", "/api/v1/clients" })
            {
                var body = (await Get(path)).GetRawText();
                Assert.DoesNotContain(secret, body);
                Assert.Contains("Kenway", body);
            }

            // Every event, published and stored.
            Assert.All(_events, e => Assert.DoesNotContain(secret, e.Message + e.Payload.GetRawText()));
            var audit = _app.Services.GetRequiredService<AuditLog>();
            await WaitFor(() => audit.Query(type: "client.authenticated").Count == 1);
            using (var connection = _app.Services.GetRequiredService<SrsDatabase>().Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    "SELECT COUNT(*) FROM events WHERE instr(message, $secret) > 0 OR instr(payload, $secret) > 0;";
                command.Parameters.AddWithValue("$secret", secret);
                Assert.Equal(0L, (long)command.ExecuteScalar());
            }

            Assert.Contains(audit.Query(), e => e.Type == "admin.client_credential_roles_changed");

            // Nor in the log, though the garbled lines were logged.
            await WaitFor(() => logged.Logs.Count(l => l.Contains("Unable to process JSON", StringComparison.Ordinal)) == 2);
            Assert.All(logged.Logs.ToList(), line => Assert.DoesNotContain(secret, line));
        }

        [Fact]
        public async Task TheAdminPagesShowCredentialsAndRoles()
        {
            var token = TestContext.Current.CancellationToken;
            var issued = Issue("Kenway", TestRoles.InstructorRole(), TestRoles.ObserverRole());
            using (var connection = _app.Services.GetRequiredService<SrsDatabase>().Open())
            using (var command = connection.CreateCommand())
            {
                // A role of a plugin that is no longer loaded.
                command.CommandText =
                    "INSERT INTO client_credential_roles (credential_id, role_id, fields) SELECT id, 'gone', '{}' FROM client_credentials;";
                command.ExecuteNonQuery();
            }

            Access.Reload();
            Assert.Empty(Access.GetRoles(PilotGuid));
            using var pilot = await Connect(PilotGuid, "Kenway", 1, issued);
            Assert.Equal(new[] { "instructor", "observer" }, Access.GetRoles(PilotGuid).Select(r => r.Id));

            var cookies = new CookieContainer();
            using var browser = new HttpClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = _http.BaseAddress };
            var login = await browser.GetStringAsync("/login", token);
            var antiforgery = System.Text.RegularExpressions.Regex
                .Match(login, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
            using (var form = new FormUrlEncodedContent(new[]
                   {
                       new KeyValuePair<string, string>("__RequestVerificationToken", antiforgery),
                       new KeyValuePair<string, string>("returnUrl", "/client-access"),
                       new KeyValuePair<string, string>("password", "correct-horse")
                   }))
            using (var response = await browser.PostAsync("/account/login", form, token))
            {
                Assert.Equal("/client-access", response.RequestMessage!.RequestUri!.AbsolutePath);
                var page = await response.Content.ReadAsStringAsync(token);
                Assert.Contains("Issue a credential", page);
                Assert.Contains("Instructor", page);
                Assert.Contains("Squadron: Kenway, Coalition: Allies (Red)", page);
                Assert.Contains("plugin not loaded", page);
                Assert.Contains("CONNECTED", page);
                Assert.Contains("Client Access", page);
                Assert.DoesNotContain("id=\"issue-instructor-squadron\"", page);
                Assert.DoesNotContain(issued.Substring(issued.LastIndexOf('_') + 1), page);
            }

            // ?role= ticks that role in the issue form, so its fields show.
            var preselected = await browser.GetStringAsync("/client-access?role=instructor", token);
            Assert.Contains("id=\"issue-instructor-squadron\"", preselected);
            Assert.DoesNotContain("id=\"issue-instructor-squadron\"",
                await browser.GetStringAsync("/client-access?role=nobody", token));

            var clients = await browser.GetStringAsync("/clients", token);
            Assert.Contains("Kenway", clients);
            Assert.Contains(">instructor<", clients);
        }

        [Fact]
        public async Task AnAcceptedClientGetsItsAuthResultInTheSyncReply()
        {
            var token = Issue("Kenway", TestRoles.InstructorRole(), TestRoles.ObserverRole());

            using var pilot = await Connect(PilotGuid, "Kenway FLAG", 1, token);

            var result = pilot.SyncReply.GetProperty("AuthResult");
            Assert.True(result.GetProperty("Accepted").GetBoolean());
            Assert.Equal("Kenway", result.GetProperty("Owner").GetString());
            var expires = DateTime.Parse(result.GetProperty("ExpiresAt").GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind);
            Assert.Equal(DateTimeKind.Utc, expires.Kind);
            Assert.Equal(Access.List().Single().ExpiresAtUtc, expires);
            var roles = result.GetProperty("Roles").EnumerateArray().ToList();
            Assert.Equal(new[] { "instructor", "observer" }, roles.Select(r => r.GetProperty("Id").GetString()));
            Assert.Equal("Kenway", roles[0].GetProperty("Fields").GetProperty("squadron").GetString());
            Assert.Equal("1", roles[0].GetProperty("Fields").GetProperty("coalition").GetString());
            Assert.Empty(roles[1].GetProperty("Fields").EnumerateObject());
            var flag = Assert.Single(result.GetProperty("Flags").EnumerateArray());
            Assert.Equal("names", flag.GetProperty("Rule").GetString());
            Assert.Equal("flagged name", flag.GetProperty("Reason").GetString());
            // Only the reply to the registering SYNC has it, and it never holds the token.
            Assert.DoesNotContain(pilot.Raw, line => line.Contains(token, StringComparison.Ordinal));
            await pilot.Send(Sync(PilotGuid, "Kenway FLAG", 1, token));
            Assert.DoesNotContain(await pilot.ReadAvailable(), m => m.TryGetProperty("AuthResult", out _));

            // Without flags there is no Flags.
            using var other = await Connect(OtherGuid, "Hartmann", 2, Issue("Hartmann", TestRoles.ObserverRole()));
            Assert.False(other.SyncReply.GetProperty("AuthResult").TryGetProperty("Flags", out _));
        }

        [Fact]
        public async Task ARefusedClientThatSentAuthIsToldWhy()
        {
            var valid = Issue("Kenway", TestRoles.InstructorRole());
            var revoked = Issue("Hartmann", TestRoles.ObserverRole());
            Access.Revoke(Access.List().Single(c => c.Owner == "Hartmann").Id, "admin");

            // Every kind of bad token gets the same answer.
            var invalid = new List<JsonElement>();
            foreach (var bad in new[] { "srsc_nope_nope", "not a token", valid + "x", valid.Substring(0, valid.Length - 1) })
            {
                invalid.Add(await RefusedAtConnect(bad));
            }

            Assert.All(invalid, r => Assert.Equal(invalid[0].ToString(), r.ToString()));
            Assert.False(invalid[0].GetProperty("Accepted").GetBoolean());
            Assert.Equal("invalid", invalid[0].GetProperty("Reason").GetString());
            Assert.False(string.IsNullOrWhiteSpace(invalid[0].GetProperty("Message").GetString()));

            Assert.Equal("revoked", (await RefusedAtConnect(revoked)).GetProperty("Reason").GetString());

            // A rule's refusal names the rule, gives its reason and the credential's roles.
            var rule = await RefusedAtConnect(valid, "REFUSE Kenway");
            Assert.Equal("rule", rule.GetProperty("Reason").GetString());
            Assert.Equal("names", rule.GetProperty("Rule").GetString());
            Assert.Equal("refused name", rule.GetProperty("Message").GetString());
            var role = Assert.Single(rule.GetProperty("Roles").EnumerateArray());
            Assert.Equal("instructor", role.GetProperty("Id").GetString());
            Assert.Equal("Kenway", role.GetProperty("Fields").GetProperty("squadron").GetString());

            using (var first = await Connect(PilotGuid, "Kenway", 1, valid))
            {
                Assert.Equal("in_use", (await RefusedAtConnect(valid, "Kenway too", OtherGuid)).GetProperty("Reason")
                    .GetString());
            }

            await WaitFor(() => Client(PilotGuid) == null);
            using (var connection = _app.Services.GetRequiredService<SrsDatabase>().Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE client_credentials SET expires_at = '2020-01-01T00:00:00.0000000Z';";
                command.ExecuteNonQuery();
            }

            Access.Reload();
            Assert.Equal("expired", (await RefusedAtConnect(valid)).GetProperty("Reason").GetString());
        }

        [Fact]
        public async Task AClientThatSentAuthIsToldWhyItIsDisconnectedLater()
        {
            InstructorRule.Without = ClientAdmissionOutcome.Flag;
            var revokedToken = Issue("Revoked", TestRoles.ObserverRole());
            var expiringToken = Issue("Expiring", TestRoles.ObserverRole());
            var renameToken = Issue("Renamer", TestRoles.ObserverRole());
            var recheckToken = Issue("Rechecked", TestRoles.ObserverRole());

            using var revoked = await Connect("CredentialTestRevoke01", "Revoked", 1, revokedToken);
            Access.Revoke(Access.List().Single(c => c.Owner == "Revoked").Id, "admin");
            Assert.Equal("revoked", (await DisconnectedWith(revoked)).GetProperty("Reason").GetString());

            using var renamer = await Connect("CredentialTestRename01", "Renamer", 1, renameToken);
            await renamer.Send(Update(0, "CredentialTestRename01", "REFUSE Renamer", 1));
            var renamed = await DisconnectedWith(renamer);
            Assert.Equal("rule", renamed.GetProperty("Reason").GetString());
            Assert.Equal("names", renamed.GetProperty("Rule").GetString());
            Assert.Equal("observer", Assert.Single(renamed.GetProperty("Roles").EnumerateArray()).GetProperty("Id").GetString());

            using var rechecked = await Connect("CredentialTestCheck001", "INST Rechecked", 1, recheckToken);
            InstructorRule.Without = ClientAdmissionOutcome.Refuse;
            Access.RecheckAll("test setting changed");
            var recheck = await DisconnectedWith(rechecked);
            Assert.Equal("rule", recheck.GetProperty("Reason").GetString());
            Assert.Equal("instructor names", recheck.GetProperty("Rule").GetString());
            Assert.Equal("instructor name without the role", recheck.GetProperty("Message").GetString());

            using var expiring = await Connect("CredentialTestExpire01", "Expiring", 1, expiringToken);
            Access.CheckExpiry(DateTime.UtcNow.AddDays(31));
            Assert.Equal("expired", (await DisconnectedWith(expiring)).GetProperty("Reason").GetString());

            // A ban disconnects everyone at the address; only the client that sent Auth is told.
            var banToken = Issue("Banned", TestRoles.ObserverRole());
            using var plain = await Connect(OtherGuid, "Plain", 1);
            using var banned = await Connect(PilotGuid, "Banned", 1, banToken);
            Assert.NotNull(State.BanClient(PilotGuid, "test", "admin", null));
            Assert.Equal("banned", (await DisconnectedWith(banned)).GetProperty("Reason").GetString());
            Assert.True(await plain.IsClosed());
            Assert.DoesNotContain(plain.Raw, line => line.Contains("AuthResult", StringComparison.Ordinal));
        }

        [Fact]
        public async Task AClientWithoutAuthGetsTheSameLinesAsBefore()
        {
            InstructorRule.Without = ClientAdmissionOutcome.Flag;
            var token = Issue("Kenway", TestRoles.ObserverRole());
            using var withAuth = await Connect(OtherGuid, "Kenway", 1, token);
            using var pilot = await Connect(PilotGuid, "INST FLAG Pilot", 1);
            await pilot.Send(Update(0, PilotGuid, "INST FLAG Pilot", 2));
            await pilot.ReadAvailable();

            // Its SYNC reply is exactly what NetworkMessage encodes, nothing added.
            var reply = pilot.Raw.First(line => line.Contains("\"MsgType\":2", StringComparison.Ordinal));
            Assert.Equal(Encode(reply), reply + "\n");
            Assert.DoesNotContain(pilot.Raw, line => line.Contains("AuthResult", StringComparison.Ordinal));

            // The client with Auth gets the same reply with AuthResult added at the end.
            var authReply = withAuth.Raw.First(line => line.Contains("\"MsgType\":2", StringComparison.Ordinal));
            var marker = authReply.IndexOf(",\"AuthResult\":", StringComparison.Ordinal);
            Assert.True(marker > 0);
            Assert.Equal(Encode(authReply), authReply.Substring(0, marker) + "}\n");

            // Refused and disconnected without Auth: closed with nothing more, as before.
            using (var refused = await Open())
            {
                await refused.Send(Sync(WatcherGuid, "REFUSE me", 1));
                Assert.True(await refused.IsClosed());
                Assert.Empty(refused.Raw);
            }

            InstructorRule.Without = ClientAdmissionOutcome.Refuse;
            var before = pilot.Raw.Count;
            Access.RecheckAll("test setting changed");
            Assert.True(await pilot.IsClosed());
            Assert.DoesNotContain(pilot.Raw.Skip(before), line => line.Contains("AuthResult", StringComparison.Ordinal) ||
                                                                  line.Contains("\"MsgType\":5", StringComparison.Ordinal));
        }

        [Fact]
        public async Task FailuresLockOnlyTheCredentialTheyWereFor()
        {
            var kenway = Issue("Kenway", TestRoles.ObserverRole());
            var hartmann = Issue("Hartmann", TestRoles.ObserverRole());

            // Wrong secrets with Kenway's prefix: after the fifth in a minute, more are refused as locked.
            for (var i = 0; i < ClientAccess.MaxCredentialFailures; i++)
            {
                Assert.Equal("invalid", (await RefusedAtConnect(kenway + "x")).GetProperty("Reason").GetString());
            }

            Assert.Equal("locked", (await RefusedAtConnect(kenway + "y")).GetProperty("Reason").GetString());
            Assert.Equal("too many failed attempts",
                _events.Last(e => e.Type == "auth.client_credential_failed").Payload.GetProperty("reason").GetString());

            // The lock is for guesses: Kenway, with the right secret, still gets in. A prefix is no secret, so
            // someone who knows it must not be able to keep its owner out.
            using var owner = await Connect(PilotGuid, "Kenway", 1, kenway);
            Assert.Equal("Kenway", Access.GetCredential(PilotGuid).Owner);

            // Another credential from the same address, and clients without Auth, are not affected.
            using var other = await Connect(OtherGuid, "Hartmann", 1, hartmann);
            using var plain = await Connect(WatcherGuid, "Plain", 1);
            Assert.Equal(3, State.GetClients().Count);
        }

        [Fact]
        public async Task UnknownTokensFromOneAddressLockOnlyUnknownTokens()
        {
            var kenway = Issue("Kenway", TestRoles.ObserverRole());

            for (var i = 0; i < ClientAccess.MaxAddressFailures - 1; i++)
            {
                Assert.Equal("invalid", (await RefusedAtConnect(i % 2 == 0 ? "srsc_typo" + i + "_x" : "garbage"))
                    .GetProperty("Reason").GetString());
            }

            // Below the address limit nothing is locked; the next one locks the address for unknown tokens.
            Assert.Equal("invalid", (await RefusedAtConnect("srsc_last_x")).GetProperty("Reason").GetString());
            Assert.Equal("locked", (await RefusedAtConnect("srsc_more_x")).GetProperty("Reason").GetString());

            // A real credential from the same address still gets in.
            using var pilot = await Connect(PilotGuid, "Kenway", 1, kenway);
            Assert.Equal("Kenway", Access.GetCredential(PilotGuid).Owner);
        }

        /// <summary>Connects with <paramref name="auth"/>, expects to be refused, and returns the AuthResult.</summary>
        private async Task<JsonElement> RefusedAtConnect(string auth, string name = "Pilot", string guid = PilotGuid)
        {
            using var connection = await Open();
            await connection.Send(Sync(guid, name, 1, auth));
            Assert.True(await connection.IsClosed());
            Assert.DoesNotContain(connection.Raw, line => line.Contains(auth, StringComparison.Ordinal));
            var line = Assert.Single(connection.Raw);
            var message = JsonDocument.Parse(line).RootElement;
            Assert.Equal(5, message.GetProperty("MsgType").GetInt32());
            Assert.Equal("IL2-SRS", message.GetProperty("ServerType").GetString());
            Assert.False(message.TryGetProperty("Client", out _));
            return message.GetProperty("AuthResult").Clone();
        }

        /// <summary>Waits for a connected client to be closed and returns the AuthResult of its last line.</summary>
        private static async Task<JsonElement> DisconnectedWith(SrsConnection connection)
        {
            Assert.True(await connection.IsClosed());
            var last = JsonDocument.Parse(connection.Raw.Last()).RootElement;
            Assert.Equal(5, last.GetProperty("MsgType").GetInt32());
            Assert.Single(connection.Raw, line => line.Contains("AuthResult", StringComparison.Ordinal) &&
                                                  !line.Contains("\"MsgType\":2", StringComparison.Ordinal));
            var result = last.GetProperty("AuthResult").Clone();
            Assert.False(result.GetProperty("Accepted").GetBoolean());
            return result;
        }

        /// <summary>A line as the server's own NetworkMessage encodes it, without anything it doesn't know.</summary>
        private static string Encode(string line) =>
            Newtonsoft.Json.JsonConvert.DeserializeObject<NetworkMessage>(line).Encode();

        private string Issue(string owner, params ClientRole[] roles)
        {
            var result = Access.Issue(owner, TimeSpan.FromDays(30), null, roles, "admin");
            Assert.Equal(ClientCredentialOutcome.Done, result.Outcome);
            return result.Token;
        }

        private async Task<JsonElement> Get(string path)
        {
            using var request = ServerEndToEndTests.Authorized(HttpMethod.Get, path, _writeKey);
            using var response = await _http.SendAsync(request, TestContext.Current.CancellationToken);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        }

        private SRClient Client(string guid) => State.GetClients().SingleOrDefault(c => c.ClientGuid == guid);

        private static bool Mentions(JsonElement message, string guid) =>
            message.ToString().Contains(guid, StringComparison.Ordinal);

        private static string Sync(string guid, string name, int coalition, string auth = null) =>
            "{" + (auth == null ? "" : "\"Auth\":" + JsonSerializer.Serialize(auth) + ",") +
            "\"ServerType\":\"IL2-SRS\",\"Version\":\"1.0.5.1\",\"MsgType\":2,\"Client\":{\"ClientGuid\":\"" + guid +
            "\",\"Name\":\"" + name + "\",\"Coalition\":" + coalition + "}}";

        /// <summary>An UPDATE (0) or RADIO_UPDATE (3) about <paramref name="guid"/>.</summary>
        private static string Update(int type, string guid, string name, int coalition) =>
            "{\"ServerType\":\"IL2-SRS\",\"Version\":\"1.0.5.1\",\"MsgType\":" + type + ",\"Client\":{\"ClientGuid\":\"" +
            guid + "\",\"Name\":\"" + name + "\",\"Coalition\":" + coalition + "}}";

        /// <summary>A game state with the intercom, radio 1 on <see cref="VoiceFrequency"/> (AM) and radio 2 off.</summary>
        private const string TunedState =
            "{\"radios\":[{\"freq\":10000.0,\"modulation\":2},{\"freq\":251000000.0,\"modulation\":0}," +
            "{\"freq\":252000000.0,\"modulation\":3}],\"unitId\":1}";

        private const double VoiceFrequency = 251000000.0;

        /// <summary>A RADIO_UPDATE (3) about <paramref name="guid"/> with a game state.</summary>
        private static string RadioUpdate(string guid, string name, int coalition, string gameState) =>
            Update(3, guid, name, coalition).Replace("\"Coalition\":" + coalition + "}",
                "\"Coalition\":" + coalition + ",\"GameState\":" + gameState + "}");

        /// <summary>A UDP socket the server sends voice for <paramref name="guid"/> to: it has pinged and been answered.</summary>
        private async Task<UdpClient> OpenVoice(string guid)
        {
            var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            await udp.SendAsync(Encoding.ASCII.GetBytes(guid), new IPEndPoint(IPAddress.Loopback, _srsPort),
                TestContext.Current.CancellationToken);
            using var timeout = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            Assert.Equal(guid, Encoding.ASCII.GetString((await udp.ReceiveAsync(timeout.Token)).Buffer));
            return udp;
        }

        /// <summary>Sends a voice packet on <see cref="VoiceFrequency"/> as <paramref name="guid"/>, naming <paramref name="speakerGuid"/> as the speaker.</summary>
        private async Task SendVoice(string guid, string speakerGuid)
        {
            var packet = new UDPVoicePacket
            {
                AudioPart1Bytes = new byte[10],
                AudioPart1Length = 10,
                Frequencies = new[] { VoiceFrequency },
                Modulations = new byte[] { 0 },
                UnitId = 1,
                PacketNumber = 1,
                GuidBytes = Encoding.ASCII.GetBytes(guid),
                OriginalClientGuidBytes = Encoding.ASCII.GetBytes(speakerGuid)
            }.EncodePacket();
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            await udp.SendAsync(packet, new IPEndPoint(IPAddress.Loopback, _srsPort), TestContext.Current.CancellationToken);
        }

        /// <summary>The next voice packet the server sends to a socket; fails when none comes.</summary>
        private static async Task<UDPVoicePacket> ReceiveVoice(UdpClient udp)
        {
            using var timeout = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                return UDPVoicePacket.DecodeVoicePacket((await udp.ReceiveAsync(timeout.Token)).Buffer);
            }
            catch (OperationCanceledException)
            {
                Assert.Fail("No voice packet arrived.");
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

        private async Task<SrsConnection> Open()
        {
            var tcp = new TcpClient(new IPEndPoint(IPAddress.Loopback, 0));
            await tcp.ConnectAsync(IPAddress.Loopback, _srsPort, TestContext.Current.CancellationToken);
            return new SrsConnection(tcp);
        }

        /// <summary>Connects and waits for the server's SYNC reply.</summary>
        private async Task<SrsConnection> Connect(string guid, string name, int coalition, string auth = null)
        {
            var connection = await Open();
            await connection.Send(Sync(guid, name, coalition, auth));
            JsonElement message;
            do
            {
                message = await connection.Read(TimeSpan.FromSeconds(5));
            } while (message.GetProperty("MsgType").GetInt32() != 2);

            connection.SyncReply = message;
            await WaitFor(() => State.GetClients().Any(c => c.ClientGuid == guid));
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

            public Task Send(string json) => SendRaw(json + "\n");

            /// <summary>Sends text as it is, without ending the line.</summary>
            public async Task SendRaw(string text)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                try
                {
                    await _tcp.GetStream().WriteAsync(bytes, TestContext.Current.CancellationToken);
                }
                catch (IOException)
                {
                    // Already closed by the server.
                }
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
                catch (ObjectDisposedException)
                {
                    line = null;
                }

                _pending = null;
                if (line != null)
                {
                    Raw.Add(line);
                }

                return (true, line);
            }

            /// <summary>Every line read, as the server sent it.</summary>
            public List<string> Raw { get; } = new List<string>();

            /// <summary>The SYNC reply <see cref="Connect"/> waited for.</summary>
            public JsonElement SyncReply { get; set; }

            public async Task<JsonElement> Read(TimeSpan wait)
            {
                var (done, line) = await ReadLine(wait);
                Assert.True(done, "No message arrived.");
                Assert.NotNull(line);
                return JsonDocument.Parse(line).RootElement.Clone();
            }

            /// <summary>The messages that arrive within a short time, or were read while waiting for the close.</summary>
            public async Task<JsonElement[]> ReadAvailable()
            {
                var messages = new List<JsonElement>(Seen);
                Seen.Clear();
                while (true)
                {
                    var (done, line) = await ReadLine(TimeSpan.FromMilliseconds(300));
                    if (!done || line == null)
                    {
                        return messages.ToArray();
                    }

                    messages.Add(JsonDocument.Parse(line).RootElement.Clone());
                }
            }

            private List<JsonElement> Seen { get; } = new List<JsonElement>();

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

                    if (done)
                    {
                        Seen.Add(JsonDocument.Parse(line).RootElement.Clone());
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
