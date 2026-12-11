namespace Guichet.Acces.Application.Approvals;

public sealed record ProvisioningAlert(
    int Failed,
    int Drift,
    string? FailedExampleId,
    string? DriftExampleId)
{
    public bool Any => Failed > 0 || Drift > 0;
}

public interface IProvisioningAlertReader
{
    Task<ProvisioningAlert> ReadAsync(CancellationToken cancellationToken = default);
}
