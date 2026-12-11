namespace Guichet.Acces.Application.Approvals;

public sealed class ApprovalOptions
{
    public int TargetHours { get; set; } = 48;

    public IReadOnlyList<string> Validate()
    {
        if (TargetHours is < 1 or > 720)
        {
            return ["Guichet:Approvals:TargetHours doit être compris entre 1 et 720."];
        }

        return [];
    }
}
