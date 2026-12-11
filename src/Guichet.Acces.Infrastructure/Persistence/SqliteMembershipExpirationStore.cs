using System.Globalization;
using Guichet.Acces.Application.Expirations;
using Microsoft.Data.Sqlite;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqliteMembershipExpirationStore(SqliteDatabase database)
    : IMembershipExpirationStore
{
    private const string SelectColumns =
        """
        SELECT id, group_name, member_identity, member_display_name, ends_at, reason,
               status, created_at, notice_sent_at, completed_at, last_error,
               cancelled_at, cancellation_reason
        FROM membership_expirations
        """;

    public Task<IReadOnlyList<MembershipExpiration>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            SelectColumns
            + "\nORDER BY CASE status WHEN 0 THEN 0 ELSE 1 END, ends_at";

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
        command.CommandText = SelectColumns + " WHERE id = $id LIMIT 1";
        command.Parameters.AddWithValue("$id", id);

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
            SelectColumns + " WHERE group_name = $group AND member_identity = $member AND status = 0 LIMIT 1";
        command.Parameters.AddWithValue("$group", groupName);
        command.Parameters.AddWithValue("$member", memberIdentity);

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
                ($id, $group, $member, $display, $ends, $reason,
                 $status, $created, $notice, $completed, $error,
                 $cancelled, $cancelReason)
            ON CONFLICT(id) DO UPDATE SET
                group_name = excluded.group_name,
                member_identity = excluded.member_identity,
                member_display_name = excluded.member_display_name,
                ends_at = excluded.ends_at,
                reason = excluded.reason,
                status = excluded.status,
                created_at = excluded.created_at,
                notice_sent_at = excluded.notice_sent_at,
                completed_at = excluded.completed_at,
                last_error = excluded.last_error,
                cancelled_at = excluded.cancelled_at,
                cancellation_reason = excluded.cancellation_reason
            """;

        command.Parameters.AddWithValue("$id", expiration.Id);
        command.Parameters.AddWithValue("$group", expiration.GroupName);
        command.Parameters.AddWithValue("$member", expiration.MemberIdentity);
        command.Parameters.AddWithValue("$display", expiration.MemberDisplayName);
        command.Parameters.AddWithValue("$ends", expiration.EndsAt.ToString("O"));
        command.Parameters.AddWithValue("$reason", expiration.Reason);
        command.Parameters.AddWithValue("$status", (int)expiration.Status);
        command.Parameters.AddWithValue("$created", expiration.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue(
            "$notice",
            expiration.NoticeSentAt is { } notice ? notice.ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue(
            "$completed",
            expiration.CompletedAt is { } completed ? completed.ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue(
            "$error",
            expiration.LastError is null ? DBNull.Value : expiration.LastError);
        command.Parameters.AddWithValue(
            "$cancelled",
            expiration.CancelledAt is { } cancelled ? cancelled.ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue(
            "$cancelReason",
            expiration.CancellationReason is null ? DBNull.Value : expiration.CancellationReason);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    private static MembershipExpiration Read(SqliteDataReader reader) => new(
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
