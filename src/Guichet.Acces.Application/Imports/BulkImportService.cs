using System.Text;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Security;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Application.Imports;

public sealed class BulkImportService(
    DirectoryGroupService groups,
    IDirectoryMemberResolver resolver,
    IDirectoryMembershipWriter writer,
    IAuditLog audit,
    ICurrentUserAccessor currentUserAccessor,
    IDirectoryCacheInvalidator cacheInvalidator,
    IOptions<DirectoryOptions> directoryOptions,
    IOptions<ImportOptions> importOptions,
    TimeProvider clock)
{
    private readonly DirectoryOptions _directory = directoryOptions.Value;
    private readonly ImportOptions _imports = importOptions.Value;

    public async Task<BulkImportPlan> SimulateAsync(
        string fileName,
        string content,
        CancellationToken cancellationToken = default)
    {
        var batchId = NewBatchId();
        var file = string.IsNullOrWhiteSpace(fileName) ? "import.csv" : fileName.Trim();
        var user = await currentUserAccessor.GetAsync(cancellationToken);

        if (user is null)
        {
            return ErrorPlan(batchId, file, "Authentification requise.");
        }

        if (!user.HasRole(AppRoles.Owner))
        {
            return ErrorPlan(batchId, file, "Seul un propriétaire de groupe peut importer des adhésions.");
        }

        if (!_directory.WritesEnabled)
        {
            return ErrorPlan(
                batchId,
                file,
                "Les écritures déléguées sont désactivées. Activez-les après la recette des droits AD.");
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return ErrorPlan(batchId, file, "Le fichier CSV est vide.");
        }

        if (Encoding.UTF8.GetByteCount(content) > _imports.MaxFileBytes)
        {
            return ErrorPlan(
                batchId,
                file,
                $"Le fichier dépasse la taille maximale de {_imports.MaxFileBytes / 1024} Ko.");
        }

        var parsed = BulkImportCsv.Parse(content);
        if (parsed.Document is null)
        {
            return ErrorPlan(batchId, file, parsed.Error ?? "Le fichier CSV est illisible.");
        }

        if (parsed.Document.Records.Count > _imports.MaxRows)
        {
            return ErrorPlan(
                batchId,
                file,
                $"Le fichier contient plus de {_imports.MaxRows} lignes. Découpez-le en lots.");
        }

        try
        {
            var rows = await ValidateRowsAsync(user, parsed.Document, cancellationToken);
            return new BulkImportPlan(batchId, file, clock.GetUtcNow(), rows, null);
        }
        catch (DirectoryUnavailableException exception)
        {
            return ErrorPlan(batchId, file, exception.Message);
        }
    }

    public async Task<BulkImportExecution> ExecuteAsync(
        string fileName,
        string content,
        CancellationToken cancellationToken = default)
    {
        var plan = await SimulateAsync(fileName, content, cancellationToken);
        var user = await currentUserAccessor.GetAsync(cancellationToken);
        if (!plan.CanExecute)
        {
            var reason = plan.Error ?? "Le lot contient des lignes invalides. Corrigez le fichier et simulez de nouveau.";
            await AuditSummaryAsync(
                user?.Email ?? "anonyme",
                plan,
                0,
                0,
                "refus",
                reason,
                cancellationToken);
            return new BulkImportExecution(false, plan, 0, 0, [], reason);
        }

        if (user is null)
        {
            const string reason = "Authentification requise.";
            await AuditSummaryAsync(
                "anonyme",
                plan,
                0,
                0,
                "refus",
                reason,
                cancellationToken);
            return new BulkImportExecution(false, plan, 0, 0, [], reason);
        }

        var applied = new List<BulkImportRow>();
        var notes = new List<string>();

        foreach (var row in plan.Rows)
        {
            var result = await WriteAsync(row, cancellationToken);

            if (!result.Succeeded)
            {
                await AuditRowAsync(user, plan, row, result, "refus", cancellationToken);
                var rolledBack = await RollbackAsync(user, plan, applied, notes, cancellationToken);

                await AuditSummaryAsync(
                    user.Email,
                    plan,
                    applied.Count,
                    rolledBack,
                    "refus",
                    $"Échec à la ligne {row.Line} : {result.Message}",
                    cancellationToken);

                if (applied.Count > 0 || rolledBack > 0)
                {
                    cacheInvalidator.Invalidate();
                }

                return new BulkImportExecution(
                    false,
                    plan,
                    applied.Count,
                    rolledBack,
                    notes,
                    $"Lot {plan.BatchId} annulé. {result.Message} "
                    + $"{rolledBack} opération(s) compensée(s).");
            }

            applied.Add(row);
            await AuditRowAsync(user, plan, row, result, "succès", cancellationToken);
        }

        await AuditSummaryAsync(
            user.Email,
            plan,
            applied.Count,
            0,
            "succès",
            $"{applied.Count} opération(s) appliquée(s).",
            cancellationToken);

        cacheInvalidator.Invalidate();

        return new BulkImportExecution(
            true,
            plan,
            applied.Count,
            0,
            notes,
            $"Lot {plan.BatchId} appliqué : {applied.Count} opération(s).");
    }

    private async Task<IReadOnlyList<BulkImportRow>> ValidateRowsAsync(
        CurrentUserContext user,
        CsvDocument document,
        CancellationToken cancellationToken)
    {
        var header = document.Header;
        var actionIndex = IndexOf(header, ["action", "operation"]);
        var groupIndex = IndexOf(header, ["groupe", "group"]);
        var memberIndex = IndexOf(header, ["membre", "member", "compte", "identite"]);
        var reasonIndex = IndexOf(header, ["motif", "reason", "justification"]);

        var groupCache = new Dictionary<string, GroupCheck>(StringComparer.OrdinalIgnoreCase);
        var memberCache = new Dictionary<string, DirectoryMember?>(StringComparer.OrdinalIgnoreCase);
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<BulkImportRow>();

        foreach (var record in document.Records)
        {
            var actionValue = Field(record, actionIndex);
            var groupValue = Field(record, groupIndex).Trim();
            var memberValue = Field(record, memberIndex).Trim();
            var reasonValue = Field(record, reasonIndex).Trim();
            var action = BulkImportCsv.ParseAction(actionValue);

            if (action is null)
            {
                rows.Add(Invalid(record.Line, action, groupValue, memberValue, reasonValue,
                    "Action invalide. Utilisez ajouter ou retirer."));
                continue;
            }

            if (groupValue.Length == 0 || memberValue.Length == 0 || reasonValue.Length == 0)
            {
                rows.Add(Invalid(record.Line, action, groupValue, memberValue, reasonValue,
                    "Le groupe, le membre et le motif sont requis."));
                continue;
            }

            var key = MembershipIdentity.Key(groupValue, memberValue);
            if (seen.TryGetValue(key, out var previousIndex))
            {
                var previous = rows[previousIndex];
                rows[previousIndex] = previous with
                {
                    IsValid = false,
                    Message = $"Doublon avec la ligne {record.Line}."
                };

                rows.Add(Invalid(record.Line, action, groupValue, memberValue, reasonValue,
                    $"Doublon avec la ligne {previous.Line}."));
                continue;
            }

            seen[key] = rows.Count;

            if (!groupCache.TryGetValue(groupValue, out var group))
            {
                var details = await groups.GetGroupAsync(groupValue, cancellationToken);
                var check = details is null
                    ? new GroupCheck(null, "Groupe introuvable ou hors de votre périmètre.")
                    : !user.CanManageMembers(details.Group)
                        ? new GroupCheck(details, "Vous n'êtes pas propriétaire de ce groupe.")
                        : new GroupCheck(details, null);

                groupCache[groupValue] = check;
                group = check;
            }

            if (group.Error is not null || group.Details is null)
            {
                rows.Add(Invalid(record.Line, action, groupValue, memberValue, reasonValue,
                    group.Error ?? "Groupe introuvable."));
                continue;
            }

            if (action == BulkImportAction.Add && MembershipIdentity.IsSelf(user, memberValue))
            {
                rows.Add(Invalid(record.Line, action, groupValue, memberValue, reasonValue,
                    "Un propriétaire ne peut pas s'ajouter lui-même à son groupe."));
                continue;
            }

            DirectoryMember? member;
            if (action == BulkImportAction.Add)
            {
                if (!memberCache.TryGetValue(memberValue, out member))
                {
                    member = await resolver.ResolveMemberAsync(memberValue, cancellationToken);
                    memberCache[memberValue] = member;
                }

                if (member is null)
                {
                    rows.Add(Invalid(record.Line, action, groupValue, memberValue, reasonValue,
                        "Aucun compte ne correspond à cette identité dans l'annuaire."));
                    continue;
                }

                if (group.Details.Members.Any(existing => MembershipIdentity.Matches(existing, member.AccountName)))
                {
                    rows.Add(Invalid(record.Line, action, groupValue, memberValue, reasonValue,
                        "Ce compte est déjà membre du groupe."));
                    continue;
                }
            }
            else
            {
                member = group.Details.Members
                    .FirstOrDefault(existing => MembershipIdentity.Matches(existing, memberValue));

                if (member is null)
                {
                    rows.Add(Invalid(record.Line, action, groupValue, memberValue, reasonValue,
                        "Ce compte n'est pas membre du groupe."));
                    continue;
                }
            }

            rows.Add(new BulkImportRow(
                record.Line,
                action,
                group.Details.Group.Name,
                memberValue,
                reasonValue,
                group.Details.Group.DistinguishedName,
                member.DistinguishedName,
                member.DisplayName,
                true,
                action == BulkImportAction.Add
                    ? "Ajout simulé."
                    : "Retrait simulé."));
        }

        return rows;
    }

    private async Task<MembershipWriteResult> WriteAsync(
        BulkImportRow row,
        CancellationToken cancellationToken)
    {
        try
        {
            return row.Action == BulkImportAction.Add
                ? await writer.AddMemberAsync(row.GroupName, row.MemberIdentity, cancellationToken)
                : await writer.RemoveMemberAsync(row.GroupName, row.MemberIdentity, cancellationToken);
        }
        catch (DirectoryUnavailableException exception)
        {
            return MembershipWriteResult.Failure(exception.Message);
        }
    }

    private async Task<int> RollbackAsync(
        CurrentUserContext user,
        BulkImportPlan plan,
        IReadOnlyList<BulkImportRow> applied,
        ICollection<string> notes,
        CancellationToken cancellationToken)
    {
        var rolledBack = 0;

        foreach (var row in applied.Reverse())
        {
            var inverse = row with
            {
                Action = row.Action == BulkImportAction.Add
                    ? BulkImportAction.Remove
                    : BulkImportAction.Add
            };

            var result = await WriteAsync(inverse, cancellationToken);
            await AuditRowAsync(user, plan, inverse, result, "compensation", cancellationToken);
            if (result.Succeeded)
            {
                rolledBack++;
            }
            else
            {
                notes.Add($"Ligne {row.Line} : compensation impossible — {result.Message}");
            }
        }

        return rolledBack;
    }

    private async Task AuditRowAsync(
        CurrentUserContext user,
        BulkImportPlan plan,
        BulkImportRow row,
        MembershipWriteResult result,
        string outcome,
        CancellationToken cancellationToken)
    {
        var add = row.Action == BulkImportAction.Add;
        var action = outcome == "compensation"
            ? $"Import CSV — compensation {(add ? "d'ajout" : "de retrait")}"
            : $"Import CSV — {(add ? "ajout" : "retrait")}";

        await audit.AppendAsync(
            new AuditDraft(
                user.Email,
                action,
                row.GroupName,
                result.GroupDistinguishedName ?? row.GroupDistinguishedName,
                row.MemberIdentity,
                result.MemberDistinguishedName ?? row.MemberDistinguishedName,
                add ? "absent" : "membre",
                result.Succeeded ? (add ? "membre" : "absent") : (add ? "absent" : "membre"),
                row.Reason,
                result.Succeeded ? "succès" : "refus",
                $"Lot {plan.BatchId}, ligne {row.Line} : {result.Message}"),
            cancellationToken);
    }

    private async Task AuditSummaryAsync(
        string actor,
        BulkImportPlan plan,
        int applied,
        int rolledBack,
        string outcome,
        string detail,
        CancellationToken cancellationToken)
    {
        var groups = string.Join(" ; ", plan.Rows
            .Select(row => row.GroupName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase));

        await audit.AppendAsync(
            new AuditDraft(
                actor,
                "Import CSV",
                groups.Length == 0 ? "lot vide" : groups,
                null,
                plan.FileName,
                null,
                "0 appliquée",
                $"{applied} appliquée(s), {rolledBack} compensée(s)",
                $"{plan.ValidCount} ligne(s) valide(s)",
                outcome,
                $"Lot {plan.BatchId} : {detail}"),
            cancellationToken);
    }

    private string NewBatchId() =>
        $"LOT-{clock.GetUtcNow():yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";

    private BulkImportPlan ErrorPlan(string batchId, string fileName, string error) =>
        new(batchId, fileName, clock.GetUtcNow(), [], error);

    private static BulkImportRow Invalid(
        int line,
        BulkImportAction? action,
        string groupName,
        string memberIdentity,
        string reason,
        string message) =>
        new(line, action, groupName, memberIdentity, reason, null, null, null, false, message);

    private static int IndexOf(IReadOnlyList<string> header, string[] names)
    {
        for (var index = 0; index < header.Count; index++)
        {
            if (names.Contains(header[index], StringComparer.Ordinal))
            {
                return index;
            }
        }

        return -1;
    }

    private static string Field(CsvRecord record, int index) =>
        index >= 0 && index < record.Fields.Count ? record.Fields[index] : "";

    private sealed record GroupCheck(DirectoryGroupDetails? Details, string? Error);
}
