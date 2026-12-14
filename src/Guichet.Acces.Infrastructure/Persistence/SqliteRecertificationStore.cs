using System.Globalization;
using Guichet.Acces.Application.Compliance;
using Guichet.Acces.Domain.Compliance;
using Microsoft.Data.Sqlite;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqliteRecertificationStore(SqliteDatabase database) : IRecertificationStore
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
            WHERE id = $id
            """;
        command.Parameters.AddWithValue("$id", id);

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
                ($id, $name, $scope, $opened, $due, $expiryAction, $status, $completed)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                scope_pattern = excluded.scope_pattern,
                opened_at = excluded.opened_at,
                due_at = excluded.due_at,
                expiry_action = excluded.expiry_action,
                status = excluded.status,
                completed_at = excluded.completed_at
            """;
        command.Parameters.AddWithValue("$id", campaign.Id);
        command.Parameters.AddWithValue("$name", campaign.Name);
        command.Parameters.AddWithValue("$scope", campaign.ScopePattern);
        command.Parameters.AddWithValue("$opened", campaign.OpenedAt.ToString("O"));
        command.Parameters.AddWithValue("$due", campaign.DueAt.ToString("O"));
        command.Parameters.AddWithValue("$expiryAction", (int)campaign.ExpiryAction);
        command.Parameters.AddWithValue("$status", (int)campaign.Status);
        command.Parameters.AddWithValue("$completed", (object?)campaign.CompletedAt?.ToString("O") ?? DBNull.Value);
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
            WHERE campaign_id = $campaignId
            ORDER BY group_name, member_display_name
            """;
        command.Parameters.AddWithValue("$campaignId", campaignId);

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
            WHERE id = $id
            """;
        command.Parameters.AddWithValue("$id", id);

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
                ($id, $campaignId, $group, $memberId, $displayName, $reviewer,
                 $decision, $reason, $decidedBy, $decidedAt, $revoked, $revocationError)
            ON CONFLICT(id) DO UPDATE SET
                decision = excluded.decision,
                decision_reason = excluded.decision_reason,
                decided_by = excluded.decided_by,
                decided_at = excluded.decided_at,
                revocation_applied = excluded.revocation_applied,
                revocation_error = excluded.revocation_error
            """;
        command.Parameters.AddWithValue("$id", item.Id);
        command.Parameters.AddWithValue("$campaignId", item.CampaignId);
        command.Parameters.AddWithValue("$group", item.GroupName);
        command.Parameters.AddWithValue("$memberId", item.MemberIdentity);
        command.Parameters.AddWithValue("$displayName", item.MemberDisplayName);
        command.Parameters.AddWithValue("$reviewer", item.ReviewerEmail);
        command.Parameters.AddWithValue("$decision", (int)item.Decision);
        command.Parameters.AddWithValue("$reason", (object?)item.DecisionReason ?? DBNull.Value);
        command.Parameters.AddWithValue("$decidedBy", (object?)item.DecidedBy ?? DBNull.Value);
        command.Parameters.AddWithValue("$decidedAt", (object?)item.DecidedAt?.ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$revoked", item.RevocationApplied ? 1 : 0);
        command.Parameters.AddWithValue("$revocationError", (object?)item.RevocationError ?? DBNull.Value);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    private static RecertificationCampaign ReadCampaign(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        ParseDate(reader.GetString(3)),
        ParseDate(reader.GetString(4)),
        (RecertificationExpiryAction)reader.GetInt32(5),
        (RecertificationCampaignStatus)reader.GetInt32(6),
        reader.IsDBNull(7) ? null : ParseDate(reader.GetString(7)));

    private static RecertificationItem ReadItem(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        (RecertificationDecision)reader.GetInt32(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.IsDBNull(9) ? null : ParseDate(reader.GetString(9)),
        reader.GetInt32(10) != 0,
        reader.IsDBNull(11) ? null : reader.GetString(11));

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
