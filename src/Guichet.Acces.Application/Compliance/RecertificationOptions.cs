using Guichet.Acces.Domain.Compliance;

namespace Guichet.Acces.Application.Compliance;

public sealed class RecertificationScheduleConfig
{
    public string Name { get; set; } = string.Empty;

    public string ScopePattern { get; set; } = "*";

    public int FrequencyDays { get; set; } = 90;

    public int WindowDays { get; set; } = 14;

    public RecertificationExpiryAction ExpiryAction { get; set; } = RecertificationExpiryAction.NotificationSeulement;

    public string DefaultReviewerEmail { get; set; } = "securite@exemple.org";
}

public sealed class RecertificationOptions
{
    public bool Enabled { get; set; } = true;

    public bool RunOnStartup { get; set; }

    public int CheckMinutes { get; set; } = 60;

    public List<RecertificationScheduleConfig> Schedules { get; set; } = [];
}

public interface IRecertificationStore
{
    Task<IReadOnlyList<RecertificationCampaign>> ListCampaignsAsync(CancellationToken cancellationToken = default);

    Task<RecertificationCampaign?> FindCampaignAsync(string id, CancellationToken cancellationToken = default);

    Task SaveCampaignAsync(RecertificationCampaign campaign, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RecertificationItem>> ListItemsAsync(string campaignId, CancellationToken cancellationToken = default);

    Task<RecertificationItem?> FindItemAsync(string id, CancellationToken cancellationToken = default);

    Task SaveItemAsync(RecertificationItem item, CancellationToken cancellationToken = default);
}
