using Guichet.Acces.Domain.AccessRequests;

namespace Guichet.Acces.Application.Governance;

public interface ISodRuleStore
{
    Task<IReadOnlyList<SodRule>> ListAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(SodRule rule, CancellationToken cancellationToken = default);

    Task DeleteAsync(string id, CancellationToken cancellationToken = default);
}

public sealed class SodRuleConfig
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string LeftScope { get; set; } = string.Empty;

    public string RightScope { get; set; } = string.Empty;

    public SodEnforcementMode Mode { get; set; } = SodEnforcementMode.Block;

    public string Description { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public SodRule ToDomain() => new(
        string.IsNullOrWhiteSpace(Id) ? $"SOD-{Guid.NewGuid():N}"[..12] : Id.Trim(),
        string.IsNullOrWhiteSpace(Name) ? $"{LeftScope} / {RightScope}" : Name.Trim(),
        LeftScope.Trim(),
        RightScope.Trim(),
        Mode,
        string.IsNullOrWhiteSpace(Description)
            ? $"Combinaison incompatible entre {LeftScope} et {RightScope}."
            : Description.Trim(),
        Enabled);
}

public sealed class SodOptions
{
    public int WarningMinimumJustificationLength { get; set; } = 30;

    public List<SodRuleConfig> Rules { get; set; } = [];
}

public sealed record SodEvaluationResult(IReadOnlyList<SodViolation> Violations)
{
    public static readonly SodEvaluationResult Clean = new([]);

    public bool HasViolations => Violations.Count > 0;

    public bool HasBlockingViolations => Violations.Any(v => v.Mode == SodEnforcementMode.Block);

    public IReadOnlyList<SodViolation> BlockingViolations =>
        Violations.Where(v => v.Mode == SodEnforcementMode.Block).ToArray();

    public IReadOnlyList<SodViolation> Warnings =>
        Violations.Where(v => v.Mode == SodEnforcementMode.Warning).ToArray();
}

public interface ISodEvaluator
{
    Task<SodEvaluationResult> EvaluateAsync(
        string actorEmail,
        string targetEmail,
        string requestedScope,
        string? excludeRequestId = null,
        CancellationToken cancellationToken = default);
}
