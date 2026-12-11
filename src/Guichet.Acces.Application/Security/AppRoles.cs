namespace Guichet.Acces.Application.Security;

public static class AppRoles
{
    public const string Owner = "Proprietaire";
    public const string Approver = "Approbateur";
    public const string Auditor = "Auditeur";
    public const string Requester = "Demandeur";

    public static string Label(string role) => role switch
    {
        Owner => "Propriétaire",
        Approver => "Approbateur",
        Auditor => "Auditeur",
        Requester => "Demandeur",
        _ => role
    };
}
