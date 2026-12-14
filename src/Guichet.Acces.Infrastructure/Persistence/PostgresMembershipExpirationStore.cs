using Guichet.Acces.Application.Expirations;
using Npgsql;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class PostgresMembershipExpirationStore(PostgresDatabase database)
    : IMembershipExpirationStore
{
    public Task<IReadOnlyList<MembershipExpiration>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, group_name, member_identity, member_display_name, ends_at, reason,
                   status, created_at, notice_sent_at, completed_at, last_error,
                   cancelled_at, cancellation_reason
            FROM membership_expirations
            ORDER BY CASE status WHEN 0 THEN 0 ELSE 1 END, ends_at
            """;

        var items = new List<MembershipExpiration>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            items.Add(Read(reader));
        }

        return Task.FromResult<IReadOnlyList<MembershipExpiration>>(items);
    }

    public Task<MembershipExpiration?> FindAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, group_name, member_identity, member_display_name, ends_at, reason,
                   status, created_at, notice_sent_at, completed_at, last_error,
                   cancelled_at, cancellation_reason
            FROM membership_expirations
            WHERE id = @id
            LIMIT 1
            """;
        command.Parameters.AddWithValue("@id", id);

        using var reader = command.ExecuteReader();
        return Task.FromResult(reader.Read() ? Read(reader) : null);
    }

    public Task<MembershipExpiration?> FindActiveAsync(
        string groupName,
        string memberIdentity,
        CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, group_name, member_identity, member_display_name, ends_at, reason,
                   status, created_at, notice_sent_at, completed_at, last_error,
                   cancelled_at, cancellation_reason
            FROM membership_expirations
            WHERE LOWER(group_name) = LOWER(@group)
              AND LOWER(member_identity) = LOWER(@member)
              AND status = 0
            LIMIT 1
            """;
        command.Parameters.AddWithValue("@group", groupName);
        command.Parameters.AddWithValue("@member", memberIdentity);

        using var reader = command.ExecuteReader();
        return Task.FromResult(reader.Read() ? Read(reader) : null);
    }

    public Task SaveAsync(
        MembershipExpiration expiration,
        CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO membership_expirations
                (id, group_name, member_identity, member_display_name, ends_at, reason,
                 status, created_at, notice_sent_at, completed_at, last_error,
                 cancelled_at, cancellation_reason)
            VALUES
                (@id, @group, @member, @display, @ends, @reason,
                 @status, @created, @notice, @completed, @error,
                 @cancelled, @cancelReason)
            ON CONFLICT (id) DO UPDATE SET
                group_name = EXCLUDED.group_name,
                member_identity = EXCLUDED.member_identity,
                member_display_name = EXCLUDED.member_display_name,
                ends_at = EXCLUDED.ends_at,
                reason = EXCLUDED.reason,
                status = EXCLUDED.status,
                created_at = EXCLUDED.created_at,
                notice_sent_at = EXCLUDED.notice_sent_at,
                completed_at = EXCLUDED.completed_at,
                last_error = EXCLUDED.last_error,
                cancelled_at = EXCLUDED.cancelled_at,
                cancellation_reason = EXCLUDED.cancellation_reason
            """;

        command.Parameters.AddWithValue("@id", expiration.Id);
        command.Parameters.AddWithValue("@group", expiration.GroupName);
        command.Parameters.AddWithValue("@member", expiration.MemberIdentity);
        command.Parameters.AddWithValue("@display", expiration.MemberDisplayName);
        command.Parameters.AddWithValue("@ends", expiration.EndsAt);
        command.Parameters.AddWithValue("@reason", expiration.Reason);
        command.Parameters.AddWithValue("@status", (int)expiration.Status);
        command.Parameters.AddWithValue("@created", expiration.CreatedAt);
        command.Parameters.AddWithValue("@notice", (object?)expiration.NoticeSentAt ?? DBNull.Value);
        command.Parameters.AddWithValue("@completed", (object?)expiration.CompletedAt ?? DBNull.Value);
        command.Parameters.AddWithValue("@error", (object?)expiration.LastError ?? DBNull.Value);
        command.Parameters.AddWithValue("@cancelled", (object?)expiration.CancelledAt ?? DBNull.Value);
        command.Parameters.AddWithValue("@cancelReason", (object?)expiration.CancellationReason ?? DBNull.Value);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    private static MembershipExpiration Read(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetFieldValue<DateTimeOffset>(4),
        reader.GetString(5),
        (MembershipExpirationStatus)reader.GetInt32(6),
        reader.GetFieldValue<DateTimeOffset>(7),
        reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
        reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
        reader.IsDBNull(12) ? null : reader.GetString(12));
}
