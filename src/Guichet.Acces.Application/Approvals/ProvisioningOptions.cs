namespace Guichet.Acces.Application.Approvals;

public sealed class ProvisioningOptions
{
    public bool Enabled { get; set; } = true;

    public bool RunOnStartup { get; set; } = true;

    public int ReconcileMinutes { get; set; } = 15;

    public IReadOnlyList<string> Validate()
    {
        if (ReconcileMinutes is < 1 or > 1440)
        {
            return ["Guichet:Provisioning:ReconcileMinutes doit être compris entre 1 et 1440."];
        }

        return [];
    }
}
