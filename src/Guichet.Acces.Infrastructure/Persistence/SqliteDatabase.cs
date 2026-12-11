using Microsoft.Data.Sqlite;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqliteDatabase
{
    private readonly string _connectionString;

    public SqliteDatabase(string databasePath)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            System.IO.Directory.CreateDirectory(directory);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            DefaultTimeout = 30
        }.ToString();
    }

    public string DatabasePath { get; }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    public void Initialize()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA journal_mode = WAL;
            PRAGMA busy_timeout = 5000;

            CREATE TABLE IF NOT EXISTS access_requests (
                id TEXT PRIMARY KEY COLLATE NOCASE,
                status INTEGER NOT NULL,
                submitted_at TEXT NOT NULL,
                due_at TEXT NOT NULL,
                decided_at TEXT NULL,
                payload TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_access_requests_status
                ON access_requests (status, due_at);

            CREATE TABLE IF NOT EXISTS notifications (
                id TEXT PRIMARY KEY,
                recipient TEXT NOT NULL COLLATE NOCASE,
                request_id TEXT NULL,
                kind INTEGER NOT NULL,
                created_at TEXT NOT NULL,
                read_at TEXT NULL,
                email_state TEXT NOT NULL,
                email_error TEXT NULL,
                title TEXT NOT NULL,
                body TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_notifications_recipient
                ON notifications (recipient, read_at, created_at);

            CREATE TABLE IF NOT EXISTS membership_expirations (
                id TEXT PRIMARY KEY,
                group_name TEXT NOT NULL COLLATE NOCASE,
                member_identity TEXT NOT NULL COLLATE NOCASE,
                member_display_name TEXT NOT NULL,
                ends_at TEXT NOT NULL,
                reason TEXT NOT NULL,
                status INTEGER NOT NULL,
                created_at TEXT NOT NULL,
                notice_sent_at TEXT NULL,
                completed_at TEXT NULL,
                last_error TEXT NULL,
                cancelled_at TEXT NULL,
                cancellation_reason TEXT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_membership_expirations_status
                ON membership_expirations (status, ends_at);

            CREATE UNIQUE INDEX IF NOT EXISTS ux_membership_expirations_active
                ON membership_expirations (group_name, member_identity)
                WHERE status = 0;

            CREATE TABLE IF NOT EXISTS audit_entries (
                id TEXT PRIMARY KEY,
                timestamp TEXT NOT NULL,
                actor TEXT NOT NULL COLLATE NOCASE,
                action TEXT NOT NULL COLLATE NOCASE,
                group_name TEXT NOT NULL COLLATE NOCASE,
                group_dn TEXT NULL,
                target TEXT NOT NULL COLLATE NOCASE,
                target_dn TEXT NULL,
                before_state TEXT NOT NULL,
                after_state TEXT NOT NULL,
                reason TEXT NOT NULL,
                result TEXT NOT NULL COLLATE NOCASE,
                detail TEXT NULL,
                previous_hash TEXT NOT NULL,
                hash TEXT NOT NULL UNIQUE
            );

            CREATE INDEX IF NOT EXISTS ix_audit_entries_timestamp
                ON audit_entries (timestamp);

            CREATE INDEX IF NOT EXISTS ix_audit_entries_actor
                ON audit_entries (actor, timestamp);

            CREATE INDEX IF NOT EXISTS ix_audit_entries_group
                ON audit_entries (group_name, timestamp);

            CREATE INDEX IF NOT EXISTS ix_audit_entries_result
                ON audit_entries (result, timestamp);

            CREATE TRIGGER IF NOT EXISTS trg_audit_entries_no_update
            BEFORE UPDATE ON audit_entries
            BEGIN
                SELECT RAISE(ABORT, 'Le journal d''audit est immuable.');
            END;

            CREATE TRIGGER IF NOT EXISTS trg_audit_entries_no_delete
            BEFORE DELETE ON audit_entries
            BEGIN
                SELECT RAISE(ABORT, 'Le journal d''audit est immuable.');
            END;

            CREATE TABLE IF NOT EXISTS distributed_leases (
                lease_name TEXT PRIMARY KEY COLLATE NOCASE,
                owner_id TEXT NOT NULL,
                acquired_at TEXT NOT NULL,
                expires_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_distributed_leases_expires
                ON distributed_leases (expires_at);

            CREATE TABLE IF NOT EXISTS data_protection_keys (
                id TEXT PRIMARY KEY,
                friendly_name TEXT NOT NULL,
                xml TEXT NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS sod_rules (
                id TEXT PRIMARY KEY COLLATE NOCASE,
                name TEXT NOT NULL,
                left_scope TEXT NOT NULL COLLATE NOCASE,
                right_scope TEXT NOT NULL COLLATE NOCASE,
                mode INTEGER NOT NULL,
                description TEXT NOT NULL,
                enabled INTEGER NOT NULL DEFAULT 1
            );

            CREATE TABLE IF NOT EXISTS recertification_campaigns (
                id TEXT PRIMARY KEY COLLATE NOCASE,
                name TEXT NOT NULL,
                scope_pattern TEXT NOT NULL,
                opened_at TEXT NOT NULL,
                due_at TEXT NOT NULL,
                expiry_action INTEGER NOT NULL,
                status INTEGER NOT NULL,
                completed_at TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS recertification_items (
                id TEXT PRIMARY KEY,
                campaign_id TEXT NOT NULL COLLATE NOCASE,
                group_name TEXT NOT NULL COLLATE NOCASE,
                member_identity TEXT NOT NULL COLLATE NOCASE,
                member_display_name TEXT NOT NULL,
                reviewer_email TEXT NOT NULL COLLATE NOCASE,
                decision INTEGER NOT NULL,
                decision_reason TEXT NULL,
                decided_by TEXT NULL,
                decided_at TEXT NULL,
                revocation_applied INTEGER NOT NULL DEFAULT 0,
                revocation_error TEXT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_recertification_items_campaign
                ON recertification_items (campaign_id, decision);

            CREATE TABLE IF NOT EXISTS portal_settings (
                id TEXT PRIMARY KEY,
                payload TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();

        EnsureColumn(connection, "notifications", "dedupe_key", "TEXT NULL");
        EnsureColumn(connection, "notifications", "email_attempts", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "notifications", "email_next_attempt_at", "TEXT NULL");
        EnsureColumn(connection, "notifications", "email_sent_at", "TEXT NULL");
        EnsureColumn(connection, "membership_expirations", "cancelled_at", "TEXT NULL");
        EnsureColumn(connection, "membership_expirations", "cancellation_reason", "TEXT NULL");

        using var indexes = connection.CreateCommand();
        indexes.CommandText =
            """
            CREATE UNIQUE INDEX IF NOT EXISTS ux_notifications_dedupe
                ON notifications (dedupe_key)
                WHERE dedupe_key IS NOT NULL;

            CREATE INDEX IF NOT EXISTS ix_notifications_email_due
                ON notifications (email_state, email_next_attempt_at);
            """;
        indexes.ExecuteNonQuery();
    }

    private static void EnsureColumn(
        SqliteConnection connection,
        string table,
        string column,
        string definition)
    {
        using var check = connection.CreateCommand();
        check.CommandText = $"PRAGMA table_info({table})";
        using var reader = check.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetString(1).Equals(column, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        reader.Close();
        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
        alter.ExecuteNonQuery();
    }
}
