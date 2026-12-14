using Guichet.Acces.Application.Governance;
using Guichet.Acces.Domain.AccessRequests;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqlServerSodRuleStore(SqlServerDatabase database) : ISodRuleStore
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
                reader.GetBoolean(6)));
        }

        return Task.FromResult<IReadOnlyList<SodRule>>(rules);
    }

    public Task SaveAsync(SodRule rule, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            MERGE sod_rules WITH (HOLDLOCK) AS target
            USING (SELECT @id AS id, @name AS name, @left AS left_scope, @right AS right_scope,
                          @mode AS mode, @description AS description, @enabled AS enabled) AS source
            ON target.id = source.id
            WHEN MATCHED THEN
                UPDATE SET
                    name = source.name,
                    left_scope = source.left_scope,
                    right_scope = source.right_scope,
                    mode = source.mode,
                    description = source.description,
                    enabled = source.enabled
            WHEN NOT MATCHED THEN
                INSERT (id, name, left_scope, right_scope, mode, description, enabled)
                VALUES (source.id, source.name, source.left_scope, source.right_scope,
                        source.mode, source.description, source.enabled);
            """;
        command.Parameters.AddWithValue("@id", rule.Id);
        command.Parameters.AddWithValue("@name", rule.Name);
        command.Parameters.AddWithValue("@left", rule.LeftScope);
        command.Parameters.AddWithValue("@right", rule.RightScope);
        command.Parameters.AddWithValue("@mode", (int)rule.Mode);
        command.Parameters.AddWithValue("@description", rule.Description);
        command.Parameters.AddWithValue("@enabled", rule.Enabled);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM sod_rules WHERE id = @id";
        command.Parameters.AddWithValue("@id", id);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }
}
