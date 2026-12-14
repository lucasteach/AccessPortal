using Guichet.Acces.Application.Security;
using Guichet.Acces.Domain.AccessRequests;

namespace Guichet.Acces.Application.Approvals;

public sealed class ApprovalStepConfig
{
    public string Name { get; set; } = string.Empty;

    public string RequiredRole { get; set; } = AppRoles.Approver;

    public int SlaHours { get; set; } = 24;

    public string? AssignedApproverEmail { get; set; }

    public string? EscalationEmail { get; set; }
}

public sealed class ApprovalPolicyConfig
{
    public string ScopePattern { get; set; } = "*";

    public RequestRisk? MinRisk { get; set; }

    public List<ApprovalStepConfig> Steps { get; set; } = [];

    public bool Matches(string scope, RequestRisk risk)
    {
        if (MinRisk is { } minRisk && risk < minRisk)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(ScopePattern) || ScopePattern.Trim() == "*")
        {
            return true;
        }

        var pattern = ScopePattern.Trim();
        if (pattern.EndsWith('*'))
        {
            var prefix = pattern[..^1];
            return scope.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        return scope.Equals(pattern, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class ApprovalWorkflowOptions
{
    public bool AllowSameApproverAcrossSteps { get; set; }

    public string? DefaultEscalationEmail { get; set; }

    public List<ApprovalPolicyConfig> Policies { get; set; } = [];

    public IReadOnlyList<ApprovalStep> BuildSteps(string scope, RequestRisk risk, DateTimeOffset now)
    {
        var policy = Policies.FirstOrDefault(p => p.Steps.Count > 1 && p.Matches(scope, risk));
        if (policy is null)
        {
            return [];
        }

        var steps = new List<ApprovalStep>(policy.Steps.Count);
        var cursor = now;
        for (var i = 0; i < policy.Steps.Count; i++)
        {
            var cfg = policy.Steps[i];
            var slaHours = Math.Clamp(cfg.SlaHours, 1, 720);
            cursor = cursor.AddHours(slaHours);
            steps.Add(new ApprovalStep(
                Order: i + 1,
                Name: string.IsNullOrWhiteSpace(cfg.Name) ? $"Palier {i + 1}" : cfg.Name.Trim(),
                RequiredRole: string.IsNullOrWhiteSpace(cfg.RequiredRole) ? AppRoles.Approver : cfg.RequiredRole.Trim(),
                AssignedApproverEmail: string.IsNullOrWhiteSpace(cfg.AssignedApproverEmail) ? null : cfg.AssignedApproverEmail.Trim(),
                EscalationEmail: !string.IsNullOrWhiteSpace(cfg.EscalationEmail)
                    ? cfg.EscalationEmail.Trim()
                    : DefaultEscalationEmail,
                DueAt: cursor));
        }

        return steps;
    }
}
