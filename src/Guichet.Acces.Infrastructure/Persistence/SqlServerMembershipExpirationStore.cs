using System.Globalization;
using Microsoft.Data.SqlClient;
using Guichet.Acces.Application.Expirations;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqlServerMembershipExpirationStore(SqlServerDatabase database)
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
            SELECT TOP 1
                id, group_name, member_identity, member_display_name, ends_at, reason,
                status, created_at, notice_sent_at, completed_at, last_error,
                cancelled_at, cancellation_reason
            FROM membership_expirations
            WHERE id = @id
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
            SELECT TOP 1
                id, group_name, member_identity, member_display_name, ends_at, reason,
                status, created_at, notice_sent_at, completed_at, last_error,
                cancelled_at, cancellation_reason
            FROM membership_expirations WITH (UPDLOCK, HOLDLOCK)
            WHERE group_name = @group AND member_identity = @member AND status = 0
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
            MERGE membership_expirations WITH (HOLDLOCK) AS target
            USING (SELECT @id, @group, @member, @display, @ends, @reason,
                          @status, @created, @notice, @completed, @error,
                          @cancelled, @cancelReason)
                AS source (id, group_name, member_identity, member_display_name, ends_at, reason,
                           status, created_at, notice_sent_at, completed_at, last_error,
                           cancelled_at, cancellation_reason)
            ON target.id = source.id
            WHEN MATCHED THEN
                UPDATE SET
                    group_name = source.group_name,
                    member_identity = source.member_identity,
                    member_display_name = source.member_display_name,
                    ends_at = source.ends_at,
                    reason = source.reason,
                    status = source.status,
                    created_at = source.created_at,
                    notice_sent_at = source.notice_sent_at,
                    completed_at = source.completed_at,
                    last_error = source.last_error,
                    cancelled_at = source.cancelled_at,
                    cancellation_reason = source.cancellation_reason
            WHEN NOT MATCHED THEN
                INSERT (id, group_name, member_identity, member_display_name, ends_at, reason,
                        status, created_at, notice_sent_at, completed_at, last_error,
                        cancelled_at, cancellation_reason)
                VALUES (source.id, source.group_name, source.member_identity, source.member_display_name,
                        source.ends_at, source.reason, source.status, source.created_at,
                        source.notice_sent_at, source.completed_at, source.last_error,
                        source.cancelled_at, source.cancellation_reason);
            """;

        command.Parameters.AddWithValue("@id", expiration.Id);
        command.Parameters.AddWithValue("@group", expiration.GroupName);
        command.Parameters.AddWithValue("@member", expiration.MemberIdentity);
        command.Parameters.AddWithValue("@display", expiration.MemberDisplayName);
        command.Parameters.AddWithValue("@ends", expiration.EndsAt.ToString("O"));
        command.Parameters.AddWithValue("@reason", expiration.Reason);
        command.Parameters.AddWithValue("@status", (int)expiration.Status);
        command.Parameters.AddWithValue("@created", expiration.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("@notice", expiration.NoticeSentAt ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@completed", expiration.CompletedAt ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@error", (object?)expiration.LastError ?? DBNull.Value);
        command.Parameters.AddWithValue("@cancelled", expiration.CancelledAt ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@cancelReason", (object?)expiration.CancellationReason ?? DBNull.Value);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    private static MembershipExpiration Read(SqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        ParseDate(reader.GetString(4)),
        reader.GetString(5),
        (MembershipExpirationStatus)reader.GetInt32(6),
        ParseDate(reader.GetString(7)),
        reader.IsDBNull(8) ? null : ParseDate(reader.GetString(8)),
        reader.IsDBNull(9) ? null : ParseDate(reader.GetString(9)),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? null : ParseDate(reader.GetString(11)),
        reader.IsDBNull(12) ? null : reader.GetString(12));

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
