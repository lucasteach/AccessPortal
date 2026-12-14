using System.Text.Json;
using Guichet.Acces.Application.Configuration;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqlitePortalSettingsRepository(
    SqliteDatabase database,
    TimeProvider clock) : IPortalSettingsRepository
{
    private const string SettingsKey = "default";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public PortalSettingsSnapshot? Load()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM portal_settings WHERE id = $id";
        command.Parameters.AddWithValue("$id", SettingsKey);
        var payload = command.ExecuteScalar() as string;
        return string.IsNullOrWhiteSpace(payload)
            ? null
            : JsonSerializer.Deserialize<PortalSettingsSnapshot>(payload, Json);
    }

    public void Save(PortalSettingsSnapshot snapshot)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO portal_settings (id, payload, updated_at)
            VALUES ($id, $payload, $updatedAt)
            ON CONFLICT(id) DO UPDATE SET
                payload = excluded.payload,
                updated_at = excluded.updated_at
            """;
        command.Parameters.AddWithValue("$id", SettingsKey);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(snapshot, Json));
        command.Parameters.AddWithValue("$updatedAt", clock.GetUtcNow().ToString("O"));
        command.ExecuteNonQuery();
    }

    public void Clear()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM portal_settings WHERE id = $id";
        command.Parameters.AddWithValue("$id", SettingsKey);
        command.ExecuteNonQuery();
    }
}
