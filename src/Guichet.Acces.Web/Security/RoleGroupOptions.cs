using Guichet.Acces.Application.Security;

namespace Guichet.Acces.Web.Security;

public sealed class RoleGroupOptions
{
    public List<string> Demandeur { get; set; } = [];

    public List<string> Approbateur { get; set; } = [];

    public List<string> Proprietaire { get; set; } = [];

    public List<string> Auditeur { get; set; } = [];

    public IEnumerable<(string Role, IReadOnlyList<string> Groups)> Mappings()
    {
        yield return (AppRoles.Requester, Demandeur);
        yield return (AppRoles.Approver, Approbateur);
        yield return (AppRoles.Owner, Proprietaire);
        yield return (AppRoles.Auditor, Auditeur);
    }
}
