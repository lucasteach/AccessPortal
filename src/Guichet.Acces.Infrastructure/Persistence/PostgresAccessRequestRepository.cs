using System.Text.Json;
using System.Text.Json.Serialization;
using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Domain.AccessRequests;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class PostgresAccessRequestRepository(PostgresDatabase database) : IAccessRequestRepository
{
    public Task<IReadOnlyList<AccessRequest>> ListAsync(CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT payload
            FROM access_requests
            ORDER BY status, due_at, submitted_at DESC
            """;

        var requests = new List<AccessRequest>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            requests.Add(Deserialize(reader.GetString(0)));
        }

        return Task.FromResult<IReadOnlyList<AccessRequest>>(requests);
    }

    public Task<AccessRequest?> FindAsync(string id, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM access_requests WHERE LOWER(id) = LOWER(@id)";
        command.Parameters.AddWithValue("@id", id);

        var payload = command.ExecuteScalar() as string;
        return Task.FromResult(payload is null ? null : Deserialize(payload));
    }

    public Task SaveAsync(AccessRequest request, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO access_requests (id, status, submitted_at, due_at, decided_at, payload)
            VALUES (@id, @status, @submitted, @due, @decided, @payload)
            ON CONFLICT (id) DO UPDATE SET
                status = EXCLUDED.status,
                submitted_at = EXCLUDED.submitted_at,
                due_at = EXCLUDED.due_at,
                decided_at = EXCLUDED.decided_at,
                payload = EXCLUDED.payload
            """;

        command.Parameters.AddWithValue("@id", request.Id);
        command.Parameters.AddWithValue("@status", (int)request.Status);
        command.Parameters.AddWithValue("@submitted", request.SubmittedAt);
        command.Parameters.AddWithValue("@due", request.DueAt);
        command.Parameters.AddWithValue("@decided", (object?)request.DecidedAt ?? DBNull.Value);
        command.Parameters.AddWithValue("@payload", JsonSerializer.Serialize(request, Json));
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    public int Count()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM access_requests";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static AccessRequest Deserialize(string payload) =>
        JsonSerializer.Deserialize<AccessRequest>(payload, Json)
        ?? throw new InvalidOperationException("Demande persistée illisible.");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
}
