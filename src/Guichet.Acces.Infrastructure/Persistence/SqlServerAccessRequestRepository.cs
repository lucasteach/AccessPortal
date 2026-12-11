using System.Text.Json;
using System.Text.Json.Serialization;
using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Domain.AccessRequests;
using Microsoft.Data.SqlClient;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqlServerAccessRequestRepository(SqlServerDatabase database) : IAccessRequestRepository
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
        command.CommandText = "SELECT payload FROM access_requests WHERE id = @id";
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
            MERGE access_requests WITH (HOLDLOCK) AS target
            USING (SELECT @id, @status, @submitted, @due, @decided, @payload)
                AS source (id, status, submitted_at, due_at, decided_at, payload)
            ON target.id = source.id
            WHEN MATCHED THEN
                UPDATE SET
                    status = source.status,
                    submitted_at = source.submitted_at,
                    due_at = source.due_at,
                    decided_at = source.decided_at,
                    payload = source.payload
            WHEN NOT MATCHED THEN
                INSERT (id, status, submitted_at, due_at, decided_at, payload)
                VALUES (source.id, source.status, source.submitted_at, source.due_at, source.decided_at, source.payload);
            """;

        command.Parameters.AddWithValue("@id", request.Id);
        command.Parameters.AddWithValue("@status", (int)request.Status);
        command.Parameters.AddWithValue("@submitted", request.SubmittedAt.ToString("O"));
        command.Parameters.AddWithValue("@due", request.DueAt.ToString("O"));
        command.Parameters.AddWithValue("@decided", request.DecidedAt ?? (object)DBNull.Value);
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
