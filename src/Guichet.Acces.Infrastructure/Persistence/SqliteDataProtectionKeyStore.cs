using System.Globalization;
using Guichet.Acces.Application.Security;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqliteDataProtectionKeyStore(
    SqliteDatabase database,
    TimeProvider clock) : IDataProtectionKeyStore
{
    public IReadOnlyList<DataProtectionKeyRecord> GetAll()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, friendly_name, xml, created_at
            FROM data_protection_keys
            ORDER BY created_at ASC, id ASC
            """;

        var keys = new List<DataProtectionKeyRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            keys.Add(new DataProtectionKeyRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }

        return keys;
    }

    public void Store(string friendlyName, string xml)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO data_protection_keys (id, friendly_name, xml, created_at)
            VALUES ($id, $friendlyName, $xml, $createdAt)
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$friendlyName", friendlyName);
        command.Parameters.AddWithValue("$xml", xml);
        command.Parameters.AddWithValue("$createdAt", clock.GetUtcNow().ToString("O"));
        command.ExecuteNonQuery();
    }
}
