using Guichet.Acces.Application.Governance;
using Guichet.Acces.Domain.AccessRequests;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqliteSodRuleStore(SqliteDatabase database) : ISodRuleStore
{
    public Task<IReadOnlyList<SodRule>> ListAsync(CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, name, left_scope, right_scope, mode, description, enabled
            FROM sod_rules
            ORDER BY name, id
            """;

        var rules = new List<SodRule>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rules.Add(new SodRule(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                (SodEnforcementMode)reader.GetInt32(4),
                reader.GetString(5),
                reader.GetInt32(6) != 0));
        }

        return Task.FromResult<IReadOnlyList<SodRule>>(rules);
    }

    public Task SaveAsync(SodRule rule, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO sod_rules (id, name, left_scope, right_scope, mode, description, enabled)
            VALUES ($id, $name, $left, $right, $mode, $description, $enabled)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                left_scope = excluded.left_scope,
                right_scope = excluded.right_scope,
                mode = excluded.mode,
                description = excluded.description,
                enabled = excluded.enabled
            """;
        command.Parameters.AddWithValue("$id", rule.Id);
        command.Parameters.AddWithValue("$name", rule.Name);
        command.Parameters.AddWithValue("$left", rule.LeftScope);
        command.Parameters.AddWithValue("$right", rule.RightScope);
        command.Parameters.AddWithValue("$mode", (int)rule.Mode);
        command.Parameters.AddWithValue("$description", rule.Description);
        command.Parameters.AddWithValue("$enabled", rule.Enabled ? 1 : 0);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM sod_rules WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }
}
