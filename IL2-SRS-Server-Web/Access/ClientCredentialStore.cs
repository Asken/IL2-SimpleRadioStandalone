using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Data;
using Ciribob.IL2.SimpleRadio.Standalone.Server.Plugins;
using Microsoft.Data.Sqlite;

namespace Ciribob.IL2.SimpleRadio.Standalone.Server.Access
{
    public sealed class ClientCredentialRecord
    {
        public long Id { get; init; }
        public string Owner { get; init; }
        public string Prefix { get; init; }
        public string Note { get; init; }
        public DateTime CreatedAtUtc { get; init; }
        public string CreatedBy { get; init; }
        public DateTime ExpiresAtUtc { get; init; }
        public DateTime? LastUsedAtUtc { get; init; }
        public DateTime? RevokedAtUtc { get; init; }
        public string RevokedBy { get; init; }
        public IReadOnlyList<ClientRole> Roles { get; init; } = Array.Empty<ClientRole>();

        /// <summary>The SHA-256 hash of the token, for the in-memory lookup; never shown.</summary>
        internal byte[] TokenHash { get; init; }

        public bool IsRevoked => RevokedAtUtc.HasValue;

        public bool IsExpired(DateTime nowUtc) => ExpiresAtUtc <= nowUtc;

        public bool IsActive(DateTime nowUtc) => !IsRevoked && !IsExpired(nowUtc);

        /// <summary>"revoked", "expired" or "active".</summary>
        public string Status(DateTime nowUtc) => IsRevoked ? "revoked" : IsExpired(nowUtc) ? "expired" : "active";

        public ClientCredentialInfo ToInfo() => new ClientCredentialInfo(Id, Owner, ExpiresAtUtc);
    }

    /// <summary>
    /// Client credentials: tokens like "srsc_&lt;prefix&gt;_&lt;secret&gt;" a client sends as
    /// <c>Auth</c> in its first SYNC. Only a SHA-256 hash of the token is stored; the token is shown once when it
    /// is issued. Checks happen in <see cref="ClientAccess"/>; this only reads and writes the database.
    /// </summary>
    public sealed class ClientCredentialStore
    {
        public const string TokenMarker = "srsc_";

        /// <summary>Longest token looked up; anything longer can't be one.</summary>
        public const int MaxTokenLength = 200;

        private const string Columns =
            "id, owner, prefix, token_hash, note, created_at, created_by, expires_at, last_used_at, revoked_at, revoked_by";

        private readonly SrsDatabase _database;

        public ClientCredentialStore(SrsDatabase database)
        {
            _database = database;
        }

        /// <summary>Stores a new credential with its roles and returns it with the token in plain text.</summary>
        public (ClientCredentialRecord Record, string Token) Insert(string owner, DateTime expiresAtUtc, string note,
            IReadOnlyList<ClientRole> roles, string createdBy)
        {
            var prefix = RandomToken(6);
            var token = TokenMarker + prefix + "_" + RandomToken(32);
            var hash = Hash(token);
            var createdAt = DateTime.UtcNow;

            long id;
            using (var connection = _database.Open())
            using (var transaction = connection.BeginTransaction())
            {
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = @"
INSERT INTO client_credentials (owner, prefix, token_hash, note, created_at, created_by, expires_at)
VALUES ($owner, $prefix, $hash, $note, $created, $by, $expires);
SELECT last_insert_rowid();";
                    command.Parameters.AddWithValue("$owner", owner);
                    command.Parameters.AddWithValue("$prefix", prefix);
                    command.Parameters.AddWithValue("$hash", hash);
                    command.Parameters.AddWithValue("$note", (object)note ?? DBNull.Value);
                    command.Parameters.AddWithValue("$created", SrsDatabase.FormatTimestamp(createdAt));
                    command.Parameters.AddWithValue("$by", createdBy ?? "system");
                    command.Parameters.AddWithValue("$expires", SrsDatabase.FormatTimestamp(expiresAtUtc));
                    id = (long)command.ExecuteScalar();
                }

                WriteRoles(connection, transaction, id, roles);
                transaction.Commit();
            }

            return (new ClientCredentialRecord
            {
                Id = id, Owner = owner, Prefix = prefix, Note = note, CreatedAtUtc = createdAt,
                CreatedBy = createdBy ?? "system", ExpiresAtUtc = expiresAtUtc, Roles = roles.ToList(), TokenHash = hash
            }, token);
        }

        /// <summary>Every credential, newest first, revoked and expired ones included.</summary>
        public IReadOnlyList<ClientCredentialRecord> List()
        {
            using var connection = _database.Open();
            var roles = ReadRoles(connection);
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {Columns} FROM client_credentials ORDER BY id DESC;";
            using var reader = command.ExecuteReader();
            var credentials = new List<ClientCredentialRecord>();
            while (reader.Read())
            {
                credentials.Add(Read(reader, roles));
            }

            return credentials;
        }

        /// <summary>Replaces a credential's roles; false when there is no such credential.</summary>
        public bool SetRoles(long id, IReadOnlyList<ClientRole> roles)
        {
            using var connection = _database.Open();
            using var transaction = connection.BeginTransaction();
            using (var exists = connection.CreateCommand())
            {
                exists.Transaction = transaction;
                exists.CommandText = "SELECT COUNT(*) FROM client_credentials WHERE id = $id;";
                exists.Parameters.AddWithValue("$id", id);
                if ((long)exists.ExecuteScalar() == 0)
                {
                    return false;
                }
            }

            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM client_credential_roles WHERE credential_id = $id;";
                delete.Parameters.AddWithValue("$id", id);
                delete.ExecuteNonQuery();
            }

            WriteRoles(connection, transaction, id, roles);
            transaction.Commit();
            return true;
        }

        /// <summary>Revokes a credential; false when it doesn't exist or is already revoked.</summary>
        public bool Revoke(long id, string actor)
        {
            using var connection = _database.Open();
            using var command = connection.CreateCommand();
            command.CommandText =
                "UPDATE client_credentials SET revoked_at = $now, revoked_by = $by WHERE id = $id AND revoked_at IS NULL;";
            command.Parameters.AddWithValue("$now", SrsDatabase.FormatTimestamp(DateTime.UtcNow));
            command.Parameters.AddWithValue("$by", actor ?? "system");
            command.Parameters.AddWithValue("$id", id);
            return command.ExecuteNonQuery() > 0;
        }

        /// <summary>Records when credentials were last used.</summary>
        public void SetLastUsed(IReadOnlyDictionary<long, DateTime> lastUsed)
        {
            if (lastUsed.Count == 0)
            {
                return;
            }

            using var connection = _database.Open();
            using var transaction = connection.BeginTransaction();
            foreach (var entry in lastUsed)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE client_credentials SET last_used_at = $at WHERE id = $id;";
                command.Parameters.AddWithValue("$at", SrsDatabase.FormatTimestamp(entry.Value));
                command.Parameters.AddWithValue("$id", entry.Key);
                command.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        /// <summary>True when <paramref name="token"/> looks like a client credential (it may still be unknown).</summary>
        public static bool LooksLikeToken(string token)
        {
            return !string.IsNullOrEmpty(token) && token.Length <= MaxTokenLength &&
                   token.StartsWith(TokenMarker, StringComparison.Ordinal);
        }

        /// <summary>The prefix of a token ("srsc_&lt;prefix&gt;_..."), or null when it has none.</summary>
        public static string ReadPrefix(string token)
        {
            if (!LooksLikeToken(token))
            {
                return null;
            }

            var end = token.IndexOf('_', TokenMarker.Length);
            return end > TokenMarker.Length ? token.Substring(TokenMarker.Length, end - TokenMarker.Length) : null;
        }

        public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

        private static void WriteRoles(SqliteConnection connection, SqliteTransaction transaction, long id,
            IReadOnlyList<ClientRole> roles)
        {
            foreach (var role in roles)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    "INSERT INTO client_credential_roles (credential_id, role_id, fields) VALUES ($id, $role, $fields);";
                command.Parameters.AddWithValue("$id", id);
                command.Parameters.AddWithValue("$role", role.Id);
                command.Parameters.AddWithValue("$fields", JsonSerializer.Serialize(role.Fields));
                command.ExecuteNonQuery();
            }
        }

        private static Dictionary<long, List<ClientRole>> ReadRoles(SqliteConnection connection)
        {
            var roles = new Dictionary<long, List<ClientRole>>();
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT credential_id, role_id, fields FROM client_credential_roles ORDER BY credential_id, role_id;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                Dictionary<string, string> fields;
                try
                {
                    fields = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(2));
                }
                catch (JsonException)
                {
                    fields = null;
                }

                var id = reader.GetInt64(0);
                if (!roles.TryGetValue(id, out var list))
                {
                    list = new List<ClientRole>();
                    roles[id] = list;
                }

                list.Add(new ClientRole(reader.GetString(1), fields));
            }

            return roles;
        }

        private static ClientCredentialRecord Read(SqliteDataReader reader, Dictionary<long, List<ClientRole>> roles)
        {
            var id = reader.GetInt64(0);
            return new ClientCredentialRecord
            {
                Id = id,
                Owner = reader.GetString(1),
                Prefix = reader.GetString(2),
                TokenHash = (byte[])reader.GetValue(3),
                Note = reader.IsDBNull(4) ? null : reader.GetString(4),
                CreatedAtUtc = SrsDatabase.ParseTimestamp(reader.GetString(5)),
                CreatedBy = reader.GetString(6),
                ExpiresAtUtc = SrsDatabase.ParseTimestamp(reader.GetString(7)),
                LastUsedAtUtc = reader.IsDBNull(8) ? null : SrsDatabase.ParseTimestamp(reader.GetString(8)),
                RevokedAtUtc = reader.IsDBNull(9) ? null : SrsDatabase.ParseTimestamp(reader.GetString(9)),
                RevokedBy = reader.IsDBNull(10) ? null : reader.GetString(10),
                Roles = roles.TryGetValue(id, out var list) ? list : (IReadOnlyList<ClientRole>)Array.Empty<ClientRole>()
            };
        }

        private static string RandomToken(int bytes)
        {
            return Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes))
                .TrimEnd('=').Replace('+', '-').Replace('/', 'x');
        }
    }
}
