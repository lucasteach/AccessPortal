using Npgsql;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class PostgresDatabase
{
    private readonly string _connectionString;

    public PostgresDatabase(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    public NpgsqlConnection Open()
    {
        var connection = new NpgsqlConnection(_connectionString);
        connection.Open();
        return connection;
    }

    public void Initialize()
    {
        using var connection = Open();

        using (var command = connection.CreateCommand())
        {
            command.CommandText = PostgresSchema;
            command.ExecuteNonQuery();
        }

        EnsureColumn(connection, "notifications", "dedupe_key", "TEXT NULL");
        EnsureColumn(connection, "notifications", "email_attempts", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "notifications", "email_next_attempt_at", "TIMESTAMPTZ NULL");
        EnsureColumn(connection, "notifications", "email_sent_at", "TIMESTAMPTZ NULL");
        EnsureColumn(connection, "membership_expirations", "cancelled_at", "TIMESTAMPTZ NULL");
        EnsureColumn(connection, "membership_expirations", "cancellation_reason", "TEXT NULL");

        using (var indexes = connection.CreateCommand())
        {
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

        using (var triggers = connection.CreateCommand())
        {
            triggers.CommandText = ImmutabilityTriggersSql;
            triggers.ExecuteNonQuery();
        }
    }

    private static void EnsureColumn(
        NpgsqlConnection connection,
        string table,
        string column,
        string definition)
    {
        using var check = connection.CreateCommand();
        check.CommandText =
            """
            SELECT 1
            FROM information_schema.columns
            WHERE table_schema = current_schema()
              AND table_name = @table
              AND column_name = @column
            """;
        check.Parameters.AddWithValue("@table", table);
        check.Parameters.AddWithValue("@column", column);
        if (check.ExecuteScalar() is not null)
        {
            return;
        }

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
        alter.ExecuteNonQuery();
    }

    public const string PostgresSchema =
        """
        CREATE TABLE IF NOT EXISTS access_requests (
            id TEXT PRIMARY KEY,
            status INTEGER NOT NULL,
            submitted_at TIMESTAMPTZ NOT NULL,
            due_at TIMESTAMPTZ NOT NULL,
            decided_at TIMESTAMPTZ NULL,
            payload TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_access_requests_status
            ON access_requests (status, due_at);

        CREATE TABLE IF NOT EXISTS notifications (
            id TEXT PRIMARY KEY,
            recipient TEXT NOT NULL,
            request_id TEXT NULL,
            kind INTEGER NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            read_at TIMESTAMPTZ NULL,
            email_state TEXT NOT NULL,
            email_error TEXT NULL,
            title TEXT NOT NULL,
            body TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_notifications_recipient
            ON notifications (LOWER(recipient), read_at, created_at);

        CREATE TABLE IF NOT EXISTS membership_expirations (
            id TEXT PRIMARY KEY,
            group_name TEXT NOT NULL,
            member_identity TEXT NOT NULL,
            member_display_name TEXT NOT NULL,
            ends_at TIMESTAMPTZ NOT NULL,
            reason TEXT NOT NULL,
            status INTEGER NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            notice_sent_at TIMESTAMPTZ NULL,
            completed_at TIMESTAMPTZ NULL,
            last_error TEXT NULL,
            cancelled_at TIMESTAMPTZ NULL,
            cancellation_reason TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_membership_expirations_status
            ON membership_expirations (status, ends_at);

        CREATE UNIQUE INDEX IF NOT EXISTS ux_membership_expirations_active
            ON membership_expirations (LOWER(group_name), LOWER(member_identity))
            WHERE status = 0;

        CREATE TABLE IF NOT EXISTS audit_entries (
            seq BIGSERIAL NOT NULL,
            id TEXT PRIMARY KEY,
            timestamp TIMESTAMPTZ NOT NULL,
            actor TEXT NOT NULL,
            action TEXT NOT NULL,
            group_name TEXT NOT NULL,
            group_dn TEXT NULL,
            target TEXT NOT NULL,
            target_dn TEXT NULL,
            before_state TEXT NOT NULL,
            after_state TEXT NOT NULL,
            reason TEXT NOT NULL,
            result TEXT NOT NULL,
            detail TEXT NULL,
            previous_hash TEXT NOT NULL,
            hash TEXT NOT NULL UNIQUE
        );

        CREATE INDEX IF NOT EXISTS ix_audit_entries_seq
            ON audit_entries (seq);

        CREATE INDEX IF NOT EXISTS ix_audit_entries_timestamp
            ON audit_entries (timestamp);

        CREATE INDEX IF NOT EXISTS ix_audit_entries_actor
            ON audit_entries (LOWER(actor), timestamp);

        CREATE INDEX IF NOT EXISTS ix_audit_entries_group
            ON audit_entries (LOWER(group_name), timestamp);

        CREATE INDEX IF NOT EXISTS ix_audit_entries_result
            ON audit_entries (LOWER(result), timestamp);

        CREATE TABLE IF NOT EXISTS distributed_leases (
            lease_name TEXT PRIMARY KEY,
            owner_id TEXT NOT NULL,
            acquired_at TIMESTAMPTZ NOT NULL,
            expires_at TIMESTAMPTZ NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_distributed_leases_expires
            ON distributed_leases (expires_at);

        CREATE TABLE IF NOT EXISTS data_protection_keys (
            id TEXT PRIMARY KEY,
            friendly_name TEXT NOT NULL,
            xml TEXT NOT NULL,
            created_at TIMESTAMPTZ NOT NULL
        );

        CREATE TABLE IF NOT EXISTS sod_rules (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            left_scope TEXT NOT NULL,
            right_scope TEXT NOT NULL,
            mode INTEGER NOT NULL,
            description TEXT NOT NULL,
            enabled BOOLEAN NOT NULL DEFAULT TRUE
        );

        CREATE TABLE IF NOT EXISTS recertification_campaigns (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            scope_pattern TEXT NOT NULL,
            opened_at TIMESTAMPTZ NOT NULL,
            due_at TIMESTAMPTZ NOT NULL,
            expiry_action INTEGER NOT NULL,
            status INTEGER NOT NULL,
            completed_at TIMESTAMPTZ NULL
        );

        CREATE TABLE IF NOT EXISTS recertification_items (
            id TEXT PRIMARY KEY,
            campaign_id TEXT NOT NULL,
            group_name TEXT NOT NULL,
            member_identity TEXT NOT NULL,
            member_display_name TEXT NOT NULL,
            reviewer_email TEXT NOT NULL,
            decision INTEGER NOT NULL,
            decision_reason TEXT NULL,
            decided_by TEXT NULL,
            decided_at TIMESTAMPTZ NULL,
            revocation_applied BOOLEAN NOT NULL DEFAULT FALSE,
            revocation_error TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_recertification_items_campaign
            ON recertification_items (campaign_id, decision);

        CREATE TABLE IF NOT EXISTS portal_settings (
            id TEXT PRIMARY KEY,
            payload TEXT NOT NULL,
            updated_at TIMESTAMPTZ NOT NULL
        );
        """;

    public const string ImmutabilityTriggersSql =
        """
        CREATE OR REPLACE FUNCTION fn_audit_entries_immutable()
        RETURNS TRIGGER AS $$
        BEGIN
            RAISE EXCEPTION 'Le journal d''audit est immuable.';
        END;
        $$ LANGUAGE plpgsql;

        DO $$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_trigger WHERE tgname = 'trg_audit_entries_no_update'
            ) THEN
                CREATE TRIGGER trg_audit_entries_no_update
                BEFORE UPDATE ON audit_entries
                FOR EACH ROW EXECUTE FUNCTION fn_audit_entries_immutable();
            END IF;

            IF NOT EXISTS (
                SELECT 1 FROM pg_trigger WHERE tgname = 'trg_audit_entries_no_delete'
            ) THEN
                CREATE TRIGGER trg_audit_entries_no_delete
                BEFORE DELETE ON audit_entries
                FOR EACH ROW EXECUTE FUNCTION fn_audit_entries_immutable();
            END IF;
        END;
        $$;
        """;
}
