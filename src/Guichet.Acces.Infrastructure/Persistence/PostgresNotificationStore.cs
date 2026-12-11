using Guichet.Acces.Application.Notifications;
using Npgsql;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class PostgresNotificationStore(PostgresDatabase database) : INotificationStore
{
    public Task<bool> AddAsync(
        AccessNotification notification,
        CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO notifications
                (id, recipient, request_id, kind, created_at, read_at, email_state, email_error,
                 title, body, dedupe_key, email_attempts, email_next_attempt_at, email_sent_at)
            VALUES
                (@id, @recipient, @request, @kind, @created, @read, @emailState, @emailError,
                 @title, @body, @dedupe, @attempts, @nextAttempt, @sentAt)
            ON CONFLICT (dedupe_key) WHERE dedupe_key IS NOT NULL DO NOTHING
            """;

        command.Parameters.AddWithValue("@id", notification.Id);
        command.Parameters.AddWithValue("@recipient", notification.RecipientEmail);
        command.Parameters.AddWithValue("@request", (object?)notification.RequestId ?? DBNull.Value);
        command.Parameters.AddWithValue("@kind", (int)notification.Kind);
        command.Parameters.AddWithValue("@created", notification.CreatedAt);
        command.Parameters.AddWithValue("@read", (object?)notification.ReadAt ?? DBNull.Value);
        command.Parameters.AddWithValue("@emailState", notification.EmailState);
        command.Parameters.AddWithValue("@emailError", (object?)notification.EmailError ?? DBNull.Value);
        command.Parameters.AddWithValue("@title", notification.Title);
        command.Parameters.AddWithValue("@body", notification.Body);
        command.Parameters.AddWithValue("@dedupe", (object?)notification.DedupeKey ?? DBNull.Value);
        command.Parameters.AddWithValue("@attempts", notification.EmailAttempts);
        command.Parameters.AddWithValue("@nextAttempt", (object?)notification.EmailNextAttemptAt ?? DBNull.Value);
        command.Parameters.AddWithValue("@sentAt", (object?)notification.EmailSentAt ?? DBNull.Value);

        return Task.FromResult(command.ExecuteNonQuery() > 0);
    }

    public Task<IReadOnlyList<AccessNotification>> ListForAsync(
        string recipientEmail,
        CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, recipient, request_id, kind, created_at, read_at, email_state, email_error,
                   title, body, dedupe_key, email_attempts, email_next_attempt_at, email_sent_at
            FROM notifications
            WHERE LOWER(recipient) = LOWER(@recipient)
            ORDER BY CASE WHEN read_at IS NULL THEN 0 ELSE 1 END, created_at DESC
            """;
        command.Parameters.AddWithValue("@recipient", recipientEmail);
        return Task.FromResult<IReadOnlyList<AccessNotification>>(ReadAll(command));
    }

    public Task<IReadOnlyList<AccessNotification>> ListDueEmailAsync(
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, recipient, request_id, kind, created_at, read_at, email_state, email_error,
                   title, body, dedupe_key, email_attempts, email_next_attempt_at, email_sent_at
            FROM notifications
            WHERE email_state IN ('pending', 'failed')
              AND email_next_attempt_at IS NOT NULL
              AND email_next_attempt_at <= @now
            ORDER BY email_next_attempt_at, created_at
            LIMIT @limit
            """;
        command.Parameters.AddWithValue("@now", now);
        command.Parameters.AddWithValue("@limit", limit);
        return Task.FromResult<IReadOnlyList<AccessNotification>>(ReadAll(command));
    }

    public Task<int> CountUnreadAsync(
        string recipientEmail,
        CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(*)
            FROM notifications
            WHERE LOWER(recipient) = LOWER(@recipient) AND read_at IS NULL
            """;
        command.Parameters.AddWithValue("@recipient", recipientEmail);
        return Task.FromResult(Convert.ToInt32(command.ExecuteScalar()));
    }

    public Task MarkReadAsync(
        string id,
        string recipientEmail,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE notifications
            SET read_at = @read
            WHERE id = @id AND LOWER(recipient) = LOWER(@recipient) AND read_at IS NULL
            """;
        command.Parameters.AddWithValue("@read", now);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@recipient", recipientEmail);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    public Task MarkAllReadAsync(
        string recipientEmail,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE notifications
            SET read_at = @read
            WHERE LOWER(recipient) = LOWER(@recipient) AND read_at IS NULL
            """;
        command.Parameters.AddWithValue("@read", now);
        command.Parameters.AddWithValue("@recipient", recipientEmail);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    public Task UpdateEmailAsync(
        string id,
        string state,
        string? error,
        CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE notifications
            SET email_state = @state, email_error = @error
            WHERE id = @id
            """;
        command.Parameters.AddWithValue("@state", state);
        command.Parameters.AddWithValue("@error", (object?)error ?? DBNull.Value);
        command.Parameters.AddWithValue("@id", id);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    public Task MarkEmailAttemptAsync(
        string id,
        string state,
        string? error,
        DateTimeOffset? nextAttemptAt,
        DateTimeOffset? sentAt,
        int attempts,
        CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE notifications
            SET email_state = @state,
                email_error = @error,
                email_next_attempt_at = @nextAttempt,
                email_sent_at = @sentAt,
                email_attempts = @attempts
            WHERE id = @id
            """;
        command.Parameters.AddWithValue("@state", state);
        command.Parameters.AddWithValue("@error", (object?)error ?? DBNull.Value);
        command.Parameters.AddWithValue("@nextAttempt", (object?)nextAttemptAt ?? DBNull.Value);
        command.Parameters.AddWithValue("@sentAt", (object?)sentAt ?? DBNull.Value);
        command.Parameters.AddWithValue("@attempts", attempts);
        command.Parameters.AddWithValue("@id", id);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    private static IReadOnlyList<AccessNotification> ReadAll(NpgsqlCommand command)
    {
        var notifications = new List<AccessNotification>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            notifications.Add(Read(reader));
        }

        return notifications;
    }

    private static AccessNotification Read(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(8),
        reader.GetString(9),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        (NotificationKind)reader.GetInt32(3),
        reader.GetFieldValue<DateTimeOffset>(4),
        reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
        reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.GetInt32(11),
        reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12),
        reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13));
}
