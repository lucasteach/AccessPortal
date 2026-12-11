using System.Text.Json;
using Guichet.Acces.Application.Configuration;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqlServerPortalSettingsRepository(
    SqlServerDatabase database,
    TimeProvider clock) : IPortalSettingsRepository
{
    private const string SettingsKey = "default";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public PortalSettingsSnapshot? Load()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM portal_settings WHERE id = @id";
        command.Parameters.AddWithValue("@id", SettingsKey);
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
            MERGE portal_settings WITH (HOLDLOCK) AS target
            USING (SELECT @id AS id, @payload AS payload, @updatedAt AS updated_at) AS source
            ON target.id = source.id
            WHEN MATCHED THEN
                UPDATE SET payload = source.payload, updated_at = source.updated_at
            WHEN NOT MATCHED THEN
                INSERT (id, payload, updated_at) VALUES (source.id, source.payload, source.updated_at);
            """;
        command.Parameters.AddWithValue("@id", SettingsKey);
        command.Parameters.AddWithValue("@payload", JsonSerializer.Serialize(snapshot, Json));
        command.Parameters.AddWithValue("@updatedAt", clock.GetUtcNow().UtcDateTime);
        command.ExecuteNonQuery();
    }

    public void Clear()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM portal_settings WHERE id = @id";
        command.Parameters.AddWithValue("@id", SettingsKey);
        command.ExecuteNonQuery();
    }
}
