using Microsoft.Data.SqlClient;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqlServerDatabase
{
    private readonly string _connectionString;

    public SqlServerDatabase(string connectionString)
    {
        _connectionString = connectionString;
    }

    public void Initialize()
    {
        using var connection = CreateConnection();
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = SqlServerSchema;
        command.ExecuteNonQuery();

        EnsureColumn(connection, "notifications", "dedupe_key", "NVARCHAR(256) NULL");
        EnsureColumn(connection, "notifications", "email_attempts", "INT NOT NULL DEFAULT 0");
        EnsureColumn(connection, "notifications", "email_next_attempt_at", "DATETIME2 NULL");
        EnsureColumn(connection, "notifications", "email_sent_at", "DATETIME2 NULL");
        EnsureColumn(connection, "membership_expirations", "cancelled_at", "DATETIME2 NULL");
        EnsureColumn(connection, "membership_expirations", "cancellation_reason", "NVARCHAR(500) NULL");
        EnsureColumn(connection, "audit_entries", "seq", "BIGINT IDENTITY(1,1) NOT NULL");

        using var indexes = connection.CreateCommand();
        indexes.CommandText =
            """
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ux_notifications_dedupe' AND object_id = OBJECT_ID('notifications'))
            CREATE UNIQUE INDEX ux_notifications_dedupe ON notifications (dedupe_key) WHERE dedupe_key IS NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_notifications_email_due' AND object_id = OBJECT_ID('notifications'))
            CREATE INDEX ix_notifications_email_due ON notifications (email_state, email_next_attempt_at);
            """;
        indexes.ExecuteNonQuery();

        EnsureTrigger(connection, "trg_audit_entries_no_update", TriggerNoUpdateSql);
        EnsureTrigger(connection, "trg_audit_entries_no_delete", TriggerNoDeleteSql);
    }

    public SqlConnection Open()
    {
        var connection = CreateConnection();
        connection.Open();
        return connection;
    }

    private SqlConnection CreateConnection()
    {
        return new SqlConnection(_connectionString);
    }

    private static void EnsureColumn(
        SqlConnection connection,
        string table,
        string column,
        string definition)
    {
        using var check = connection.CreateCommand();
        check.CommandText = $"""
            SELECT 1 FROM sys.columns
            WHERE object_id = OBJECT_ID('{table}') AND name = '{column}'
            """;
        if (check.ExecuteScalar() is not null)
        {
            return;
        }

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD {column} {definition}";
        alter.ExecuteNonQuery();
    }

    public const string SqlServerSchema =
        """
        IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'access_requests')
        CREATE TABLE access_requests (
            id NVARCHAR(50) PRIMARY KEY,
            status INT NOT NULL,
            submitted_at DATETIME2 NOT NULL,
            due_at DATETIME2 NOT NULL,
            decided_at DATETIME2 NULL,
            payload NVARCHAR(MAX) NOT NULL
        );

        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_access_requests_status' AND object_id = OBJECT_ID('access_requests'))
        CREATE INDEX ix_access_requests_status ON access_requests (status, due_at);

        IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'notifications')
        CREATE TABLE notifications (
            id NVARCHAR(50) PRIMARY KEY,
            recipient NVARCHAR(320) NOT NULL,
            request_id NVARCHAR(50) NULL,
            kind INT NOT NULL,
            created_at DATETIME2 NOT NULL,
            read_at DATETIME2 NULL,
            email_state NVARCHAR(50) NOT NULL,
            email_error NVARCHAR(500) NULL,
            title NVARCHAR(500) NOT NULL,
            body NVARCHAR(MAX) NOT NULL
        );

        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_notifications_recipient' AND object_id = OBJECT_ID('notifications'))
        CREATE INDEX ix_notifications_recipient ON notifications (recipient, read_at, created_at);

        IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'membership_expirations')
        CREATE TABLE membership_expirations (
            id NVARCHAR(50) PRIMARY KEY,
            group_name NVARCHAR(500) NOT NULL,
            member_identity NVARCHAR(320) NOT NULL,
            member_display_name NVARCHAR(500) NOT NULL,
            ends_at DATETIME2 NOT NULL,
            reason NVARCHAR(500) NOT NULL,
            status INT NOT NULL,
            created_at DATETIME2 NOT NULL,
            notice_sent_at DATETIME2 NULL,
            completed_at DATETIME2 NULL,
            last_error NVARCHAR(500) NULL,
            cancelled_at DATETIME2 NULL,
            cancellation_reason NVARCHAR(500) NULL
        );

        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_membership_expirations_status' AND object_id = OBJECT_ID('membership_expirations'))
        CREATE INDEX ix_membership_expirations_status ON membership_expirations (status, ends_at);

        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ux_membership_expirations_active' AND object_id = OBJECT_ID('membership_expirations'))
        CREATE UNIQUE INDEX ux_membership_expirations_active ON membership_expirations (group_name, member_identity) WHERE status = 0;

        IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'audit_entries')
        CREATE TABLE audit_entries (
            id NVARCHAR(50) PRIMARY KEY,
            timestamp DATETIME2 NOT NULL,
            actor NVARCHAR(320) NOT NULL,
            action NVARCHAR(100) NOT NULL,
            group_name NVARCHAR(500) NOT NULL,
            group_dn NVARCHAR(1000) NULL,
            target NVARCHAR(500) NOT NULL,
            target_dn NVARCHAR(1000) NULL,
            before_state NVARCHAR(MAX) NOT NULL,
            after_state NVARCHAR(MAX) NOT NULL,
            reason NVARCHAR(500) NOT NULL,
            result NVARCHAR(50) NOT NULL,
            detail NVARCHAR(MAX) NULL,
            previous_hash NVARCHAR(64) NOT NULL,
            hash NVARCHAR(64) NOT NULL UNIQUE
        );

        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_audit_entries_timestamp' AND object_id = OBJECT_ID('audit_entries'))
        CREATE INDEX ix_audit_entries_timestamp ON audit_entries (timestamp);

        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_audit_entries_actor' AND object_id = OBJECT_ID('audit_entries'))
        CREATE INDEX ix_audit_entries_actor ON audit_entries (actor, timestamp);

        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_audit_entries_group' AND object_id = OBJECT_ID('audit_entries'))
        CREATE INDEX ix_audit_entries_group ON audit_entries (group_name, timestamp);

        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_audit_entries_result' AND object_id = OBJECT_ID('audit_entries'))
        CREATE INDEX ix_audit_entries_result ON audit_entries (result, timestamp);

        IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'distributed_leases')
        CREATE TABLE distributed_leases (
            lease_name NVARCHAR(128) PRIMARY KEY,
            owner_id NVARCHAR(256) NOT NULL,
            acquired_at DATETIME2 NOT NULL,
            expires_at DATETIME2 NOT NULL
        );

        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_distributed_leases_expires' AND object_id = OBJECT_ID('distributed_leases'))
        CREATE INDEX ix_distributed_leases_expires ON distributed_leases (expires_at);

        IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'data_protection_keys')
        CREATE TABLE data_protection_keys (
            id NVARCHAR(50) PRIMARY KEY,
            friendly_name NVARCHAR(256) NOT NULL,
            xml NVARCHAR(MAX) NOT NULL,
            created_at DATETIME2 NOT NULL
        );

        IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'sod_rules')
        CREATE TABLE sod_rules (
            id NVARCHAR(64) PRIMARY KEY,
            name NVARCHAR(256) NOT NULL,
            left_scope NVARCHAR(500) NOT NULL,
            right_scope NVARCHAR(500) NOT NULL,
            mode INT NOT NULL,
            description NVARCHAR(1000) NOT NULL,
            enabled BIT NOT NULL DEFAULT 1
        );

        IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'recertification_campaigns')
        CREATE TABLE recertification_campaigns (
            id NVARCHAR(64) PRIMARY KEY,
            name NVARCHAR(256) NOT NULL,
            scope_pattern NVARCHAR(500) NOT NULL,
            opened_at DATETIME2 NOT NULL,
            due_at DATETIME2 NOT NULL,
            expiry_action INT NOT NULL,
            status INT NOT NULL,
            completed_at DATETIME2 NULL
        );

        IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'recertification_items')
        CREATE TABLE recertification_items (
            id NVARCHAR(64) PRIMARY KEY,
            campaign_id NVARCHAR(64) NOT NULL,
            group_name NVARCHAR(500) NOT NULL,
            member_identity NVARCHAR(320) NOT NULL,
            member_display_name NVARCHAR(500) NOT NULL,
            reviewer_email NVARCHAR(320) NOT NULL,
            decision INT NOT NULL,
            decision_reason NVARCHAR(1000) NULL,
            decided_by NVARCHAR(320) NULL,
            decided_at DATETIME2 NULL,
            revocation_applied BIT NOT NULL DEFAULT 0,
            revocation_error NVARCHAR(1000) NULL
        );

        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_recertification_items_campaign' AND object_id = OBJECT_ID('recertification_items'))
        CREATE INDEX ix_recertification_items_campaign ON recertification_items (campaign_id, decision);

        IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'portal_settings')
        CREATE TABLE portal_settings (
            id NVARCHAR(64) PRIMARY KEY,
            payload NVARCHAR(MAX) NOT NULL,
            updated_at DATETIME2 NOT NULL
        );
        """;

    private static void EnsureTrigger(SqlConnection connection, string name, string createTriggerSql)
    {
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT 1 FROM sys.triggers WHERE name = @name";
        check.Parameters.AddWithValue("@name", name);
        if (check.ExecuteScalar() is not null)
        {
            return;
        }

        using var create = connection.CreateCommand();
        create.CommandText = createTriggerSql;
        create.ExecuteNonQuery();
    }

    public const string TriggerNoUpdateSql =
        """
        CREATE TRIGGER trg_audit_entries_no_update
        ON audit_entries
        INSTEAD OF UPDATE
        AS
        BEGIN
            RAISERROR ('Le journal d''audit est immuable.', 16, 1);
            ROLLBACK TRANSACTION;
        END;
        """;

    public const string TriggerNoDeleteSql =
        """
        CREATE TRIGGER trg_audit_entries_no_delete
        ON audit_entries
        INSTEAD OF DELETE
        AS
        BEGIN
            RAISERROR ('Le journal d''audit est immuable.', 16, 1);
            ROLLBACK TRANSACTION;
        END;
        """;
}
