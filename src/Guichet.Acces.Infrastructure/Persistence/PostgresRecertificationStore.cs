using Guichet.Acces.Application.Compliance;
using Guichet.Acces.Domain.Compliance;
using Npgsql;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class PostgresRecertificationStore(PostgresDatabase database) : IRecertificationStore
{
    public Task<IReadOnlyList<RecertificationCampaign>> ListCampaignsAsync(CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, name, scope_pattern, opened_at, due_at, expiry_action, status, completed_at
            FROM recertification_campaigns
            ORDER BY opened_at DESC
            """;

        var list = new List<RecertificationCampaign>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadCampaign(reader));
        }

        return Task.FromResult<IReadOnlyList<RecertificationCampaign>>(list);
    }

    public Task<RecertificationCampaign?> FindCampaignAsync(string id, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, name, scope_pattern, opened_at, due_at, expiry_action, status, completed_at
            FROM recertification_campaigns
            WHERE LOWER(id) = LOWER(@id)
            """;
        command.Parameters.AddWithValue("@id", id);

        using var reader = command.ExecuteReader();
        return Task.FromResult(reader.Read() ? ReadCampaign(reader) : null);
    }

    public Task SaveCampaignAsync(RecertificationCampaign campaign, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO recertification_campaigns
                (id, name, scope_pattern, opened_at, due_at, expiry_action, status, completed_at)
            VALUES
                (@id, @name, @scope, @opened, @due, @expiryAction, @status, @completed)
            ON CONFLICT (id) DO UPDATE SET
                name = EXCLUDED.name,
                scope_pattern = EXCLUDED.scope_pattern,
                opened_at = EXCLUDED.opened_at,
                due_at = EXCLUDED.due_at,
                expiry_action = EXCLUDED.expiry_action,
                status = EXCLUDED.status,
                completed_at = EXCLUDED.completed_at
            """;
        command.Parameters.AddWithValue("@id", campaign.Id);
        command.Parameters.AddWithValue("@name", campaign.Name);
        command.Parameters.AddWithValue("@scope", campaign.ScopePattern);
        command.Parameters.AddWithValue("@opened", campaign.OpenedAt);
        command.Parameters.AddWithValue("@due", campaign.DueAt);
        command.Parameters.AddWithValue("@expiryAction", (int)campaign.ExpiryAction);
        command.Parameters.AddWithValue("@status", (int)campaign.Status);
        command.Parameters.AddWithValue("@completed", (object?)campaign.CompletedAt ?? DBNull.Value);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RecertificationItem>> ListItemsAsync(string campaignId, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, campaign_id, group_name, member_identity, member_display_name, reviewer_email,
                   decision, decision_reason, decided_by, decided_at, revocation_applied, revocation_error
            FROM recertification_items
            WHERE LOWER(campaign_id) = LOWER(@campaignId)
            ORDER BY group_name, member_display_name
            """;
        command.Parameters.AddWithValue("@campaignId", campaignId);

        var items = new List<RecertificationItem>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            items.Add(ReadItem(reader));
        }

        return Task.FromResult<IReadOnlyList<RecertificationItem>>(items);
    }

    public Task<RecertificationItem?> FindItemAsync(string id, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, campaign_id, group_name, member_identity, member_display_name, reviewer_email,
                   decision, decision_reason, decided_by, decided_at, revocation_applied, revocation_error
            FROM recertification_items
            WHERE id = @id
            """;
        command.Parameters.AddWithValue("@id", id);

        using var reader = command.ExecuteReader();
        return Task.FromResult(reader.Read() ? ReadItem(reader) : null);
    }

    public Task SaveItemAsync(RecertificationItem item, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO recertification_items
                (id, campaign_id, group_name, member_identity, member_display_name, reviewer_email,
                 decision, decision_reason, decided_by, decided_at, revocation_applied, revocation_error)
            VALUES
                (@id, @campaignId, @group, @memberId, @displayName, @reviewer,
                 @decision, @reason, @decidedBy, @decidedAt, @revoked, @revocationError)
            ON CONFLICT (id) DO UPDATE SET
                decision = EXCLUDED.decision,
                decision_reason = EXCLUDED.decision_reason,
                decided_by = EXCLUDED.decided_by,
                decided_at = EXCLUDED.decided_at,
                revocation_applied = EXCLUDED.revocation_applied,
                revocation_error = EXCLUDED.revocation_error
            """;
        command.Parameters.AddWithValue("@id", item.Id);
        command.Parameters.AddWithValue("@campaignId", item.CampaignId);
        command.Parameters.AddWithValue("@group", item.GroupName);
        command.Parameters.AddWithValue("@memberId", item.MemberIdentity);
        command.Parameters.AddWithValue("@displayName", item.MemberDisplayName);
        command.Parameters.AddWithValue("@reviewer", item.ReviewerEmail);
        command.Parameters.AddWithValue("@decision", (int)item.Decision);
        command.Parameters.AddWithValue("@reason", (object?)item.DecisionReason ?? DBNull.Value);
        command.Parameters.AddWithValue("@decidedBy", (object?)item.DecidedBy ?? DBNull.Value);
        command.Parameters.AddWithValue("@decidedAt", (object?)item.DecidedAt ?? DBNull.Value);
        command.Parameters.AddWithValue("@revoked", item.RevocationApplied);
        command.Parameters.AddWithValue("@revocationError", (object?)item.RevocationError ?? DBNull.Value);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    private static RecertificationCampaign ReadCampaign(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetFieldValue<DateTimeOffset>(3),
        reader.GetFieldValue<DateTimeOffset>(4),
        (RecertificationExpiryAction)reader.GetInt32(5),
        (RecertificationCampaignStatus)reader.GetInt32(6),
        reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7));

    private static RecertificationItem ReadItem(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        (RecertificationDecision)reader.GetInt32(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
        reader.GetBoolean(10),
        reader.IsDBNull(11) ? null : reader.GetString(11));
}
