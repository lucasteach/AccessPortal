using System.Globalization;
using Guichet.Acces.Application.Compliance;
using Guichet.Acces.Domain.Compliance;
using Microsoft.Data.SqlClient;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqlServerRecertificationStore(SqlServerDatabase database) : IRecertificationStore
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
            WHERE id = @id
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
            MERGE recertification_campaigns WITH (HOLDLOCK) AS target
            USING (SELECT @id AS id, @name AS name, @scope AS scope_pattern, @opened AS opened_at,
                          @due AS due_at, @expiryAction AS expiry_action, @status AS status, @completed AS completed_at) AS source
            ON target.id = source.id
            WHEN MATCHED THEN
                UPDATE SET name = source.name, scope_pattern = source.scope_pattern,
                           opened_at = source.opened_at, due_at = source.due_at,
                           expiry_action = source.expiry_action, status = source.status,
                           completed_at = source.completed_at
            WHEN NOT MATCHED THEN
                INSERT (id, name, scope_pattern, opened_at, due_at, expiry_action, status, completed_at)
                VALUES (source.id, source.name, source.scope_pattern, source.opened_at,
                        source.due_at, source.expiry_action, source.status, source.completed_at);
            """;
        command.Parameters.AddWithValue("@id", campaign.Id);
        command.Parameters.AddWithValue("@name", campaign.Name);
        command.Parameters.AddWithValue("@scope", campaign.ScopePattern);
        command.Parameters.AddWithValue("@opened", campaign.OpenedAt.UtcDateTime);
        command.Parameters.AddWithValue("@due", campaign.DueAt.UtcDateTime);
        command.Parameters.AddWithValue("@expiryAction", (int)campaign.ExpiryAction);
        command.Parameters.AddWithValue("@status", (int)campaign.Status);
        command.Parameters.AddWithValue("@completed", (object?)campaign.CompletedAt?.UtcDateTime ?? DBNull.Value);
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
            WHERE campaign_id = @campaignId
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
            MERGE recertification_items WITH (HOLDLOCK) AS target
            USING (SELECT @id AS id, @campaignId AS campaign_id, @group AS group_name,
                          @memberId AS member_identity, @displayName AS member_display_name,
                          @reviewer AS reviewer_email, @decision AS decision, @reason AS decision_reason,
                          @decidedBy AS decided_by, @decidedAt AS decided_at,
                          @revoked AS revocation_applied, @revocationError AS revocation_error) AS source
            ON target.id = source.id
            WHEN MATCHED THEN
                UPDATE SET decision = source.decision, decision_reason = source.decision_reason,
                           decided_by = source.decided_by, decided_at = source.decided_at,
                           revocation_applied = source.revocation_applied, revocation_error = source.revocation_error
            WHEN NOT MATCHED THEN
                INSERT (id, campaign_id, group_name, member_identity, member_display_name, reviewer_email,
                        decision, decision_reason, decided_by, decided_at, revocation_applied, revocation_error)
                VALUES (source.id, source.campaign_id, source.group_name, source.member_identity,
                        source.member_display_name, source.reviewer_email, source.decision, source.decision_reason,
                        source.decided_by, source.decided_at, source.revocation_applied, source.revocation_error);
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
        command.Parameters.AddWithValue("@decidedAt", (object?)item.DecidedAt?.UtcDateTime ?? DBNull.Value);
        command.Parameters.AddWithValue("@revoked", item.RevocationApplied);
        command.Parameters.AddWithValue("@revocationError", (object?)item.RevocationError ?? DBNull.Value);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    private static RecertificationCampaign ReadCampaign(SqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        ReadDateTimeOffset(reader, 3),
        ReadDateTimeOffset(reader, 4),
        (RecertificationExpiryAction)reader.GetInt32(5),
        (RecertificationCampaignStatus)reader.GetInt32(6),
        reader.IsDBNull(7) ? null : ReadDateTimeOffset(reader, 7));

    private static RecertificationItem ReadItem(SqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        (RecertificationDecision)reader.GetInt32(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.IsDBNull(9) ? null : ReadDateTimeOffset(reader, 9),
        reader.GetBoolean(10),
        reader.IsDBNull(11) ? null : reader.GetString(11));

    private static DateTimeOffset ReadDateTimeOffset(SqlDataReader reader, int ordinal)
    {
        var value = reader.GetValue(ordinal);
        return value switch
        {
            DateTimeOffset dto => dto,
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            string s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            _ => DateTimeOffset.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
        };
    }
}
