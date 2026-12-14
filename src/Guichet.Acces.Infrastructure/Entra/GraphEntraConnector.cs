using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml;
using Guichet.Acces.Application.Entra;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Infrastructure.Entra;

public sealed class GraphEntraConnector(
    HttpClient httpClient,
    IEntraTokenProvider tokenProvider,
    IOptions<EntraOptions> options,
    TimeProvider clock,
    ILogger<GraphEntraConnector> logger) : IEntraGraphConnector
{
    private readonly EntraOptions _options = options.Value;
    private string BaseUrl => _options.GraphBaseUrl.TrimEnd('/');

    public async Task<string> CheckConnectivityAsync(CancellationToken cancellationToken = default)
    {
        using var doc = await SendJsonAsync(
            HttpMethod.Get,
            $"{BaseUrl}/organization?$select=id,displayName&$top=1",
            payload: null,
            cancellationToken);

        if (doc.RootElement.TryGetProperty("value", out var values)
            && values.ValueKind == JsonValueKind.Array
            && values.GetArrayLength() > 0)
        {
            var name = GetString(values[0], "displayName");
            return string.IsNullOrWhiteSpace(name) ? "Tenant Entra ID accessible." : $"Connecté au tenant Entra ID « {name} ».";
        }

        return "API Microsoft Graph accessible.";
    }

    public async Task<IReadOnlyList<EntraGroupSummary>> ListGroupsAsync(CancellationToken cancellationToken = default)
    {
        using var doc = await SendJsonAsync(
            HttpMethod.Get,
            $"{BaseUrl}/groups?$select=id,displayName,description,onPremisesSyncEnabled,securityEnabled,mailEnabled&$top=100",
            payload: null,
            cancellationToken);

        var groups = new List<EntraGroupSummary>();
        if (doc.RootElement.TryGetProperty("value", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in values.EnumerateArray())
            {
                groups.Add(ParseGroup(item));
            }
        }

        return groups.OrderBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<EntraGroupSummary?> GetGroupAsync(
        string groupIdOrName,
        CancellationToken cancellationToken = default)
    {
        var groups = await ListGroupsAsync(cancellationToken);
        return groups.FirstOrDefault(g =>
            string.Equals(g.Id, groupIdOrName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(g.DisplayName, groupIdOrName, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<EntraGroupWriteResult> AddCloudGroupMemberAsync(
        string groupId,
        string memberUpn,
        CancellationToken cancellationToken = default)
    {
        if (!_options.WritesEnabled)
        {
            return new EntraGroupWriteResult(false, "Les écritures Entra ID sont désactivées.");
        }

        var userId = await ResolveUserIdAsync(memberUpn, cancellationToken);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return new EntraGroupWriteResult(false, $"Utilisateur Entra « {memberUpn} » introuvable.");
        }

        var body = new Dictionary<string, object>
        {
            ["@odata.id"] = $"{BaseUrl}/directoryObjects/{userId}"
        };

        await SendNoContentAsync(
            HttpMethod.Post,
            $"{BaseUrl}/groups/{Uri.EscapeDataString(groupId)}/members/$ref",
            body,
            cancellationToken);

        return new EntraGroupWriteResult(true, $"Membre {memberUpn} ajouté au groupe Entra Cloud.");
    }

    public async Task<IReadOnlyList<PimEligibility>> ListPimEligibilitiesAsync(
        string? principalUpn = null,
        CancellationToken cancellationToken = default)
    {
        using var doc = await SendJsonAsync(
            HttpMethod.Get,
            $"{BaseUrl}/roleManagement/directory/roleEligibilityScheduleInstances?$expand=roleDefinition,principal&$top=100",
            payload: null,
            cancellationToken);

        var items = new List<PimEligibility>();
        if (doc.RootElement.TryGetProperty("value", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in values.EnumerateArray())
            {
                var roleDef = item.TryGetProperty("roleDefinition", out var rd) ? rd : default;
                var principal = item.TryGetProperty("principal", out var pr) ? pr : default;
                var upn = GetString(principal, "userPrincipalName");

                if (!string.IsNullOrWhiteSpace(principalUpn)
                    && !string.Equals(upn, principalUpn, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                items.Add(new PimEligibility(
                    Id: GetString(item, "id"),
                    RoleDefinitionId: GetString(item, "roleDefinitionId"),
                    RoleDisplayName: GetString(roleDef, "displayName"),
                    PrincipalId: GetString(item, "principalId"),
                    PrincipalUpn: upn,
                    PrincipalDisplayName: GetString(principal, "displayName"),
                    IsPrivileged: GetBool(roleDef, "isPrivileged", defaultValue: true),
                    MaxActivationHours: _options.MaxActivationHours,
                    EligibilityExpiresAt: GetDateTimeOffset(item, "endDateTime")));
            }
        }

        return items;
    }

    public async Task<IReadOnlyList<PimActivationRecord>> ListPimActivationsAsync(
        CancellationToken cancellationToken = default)
    {
        using var doc = await SendJsonAsync(
            HttpMethod.Get,
            $"{BaseUrl}/roleManagement/directory/roleAssignmentScheduleRequests?$top=50&$orderby=createdDateTime desc",
            payload: null,
            cancellationToken);

        var records = new List<PimActivationRecord>();
        if (doc.RootElement.TryGetProperty("value", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in values.EnumerateArray())
            {
                var ticket = item.TryGetProperty("ticketInfo", out var ti)
                    ? GetString(ti, "ticketNumber")
                    : "";

                var activatedAt = GetDateTimeOffset(item, "createdDateTime") ?? clock.GetUtcNow();
                var (expiresAt, isBreakGlass) = ParseScheduleExpiration(item, activatedAt);

                records.Add(new PimActivationRecord(
                    Id: GetString(item, "id"),
                    RoleDefinitionId: GetString(item, "roleDefinitionId"),
                    RoleDisplayName: GetString(item, "roleDefinitionId"),
                    PrincipalUpn: GetString(item, "principalId"),
                    Justification: GetString(item, "justification"),
                    TicketNumber: ticket,
                    MfaConfirmed: true,
                    ActivatedAt: activatedAt,
                    ExpiresAt: expiresAt,
                    Status: GetString(item, "status"),
                    IsBreakGlass: isBreakGlass));
            }
        }

        return records;
    }

    public async Task<PimActivationRecord> ActivatePimRoleAsync(
        PimActivationRequest request,
        bool isBreakGlass,
        CancellationToken cancellationToken = default)
    {
        if (!_options.WritesEnabled)
        {
            throw new InvalidOperationException("Les écritures Entra ID sont désactivées.");
        }

        var principalId = await ResolveUserIdAsync(request.PrincipalUpn, cancellationToken)
            ?? throw new InvalidOperationException($"Utilisateur Entra « {request.PrincipalUpn} » introuvable.");

        var now = clock.GetUtcNow();
        object expiration = isBreakGlass
            ? new { type = "noExpiration" }
            : new { type = "afterDuration", duration = $"PT{request.DurationHours}H" };

        var body = new
        {
            action = isBreakGlass ? "adminAssign" : "selfActivate",
            justification = request.Justification,
            roleDefinitionId = request.RoleDefinitionId,
            directoryScopeId = "/",
            principalId,
            scheduleInfo = new
            {
                startDateTime = now.ToString("O"),
                expiration
            },
            ticketInfo = new
            {
                ticketNumber = request.TicketNumber,
                ticketSystem = "GuichetAcces"
            }
        };

        using var doc = await SendJsonAsync(
            HttpMethod.Post,
            $"{BaseUrl}/roleManagement/directory/roleAssignmentScheduleRequests",
            body,
            cancellationToken);

        var id = GetString(doc.RootElement, "id");
        var status = GetString(doc.RootElement, "status");
        return new PimActivationRecord(
            Id: string.IsNullOrWhiteSpace(id) ? $"PIM-{Guid.NewGuid():N}"[..14] : id,
            RoleDefinitionId: request.RoleDefinitionId,
            RoleDisplayName: request.RoleDisplayName,
            PrincipalUpn: request.PrincipalUpn,
            Justification: request.Justification,
            TicketNumber: request.TicketNumber,
            MfaConfirmed: request.MfaConfirmed,
            ActivatedAt: now,
            ExpiresAt: isBreakGlass ? null : now.AddHours(request.DurationHours),
            Status: string.IsNullOrWhiteSpace(status) ? "Provisioned" : status,
            IsBreakGlass: isBreakGlass);
    }

    public async Task<IReadOnlyList<AccessPackageSummary>> ListAccessPackagesAsync(
        CancellationToken cancellationToken = default)
    {
        using var doc = await SendJsonAsync(
            HttpMethod.Get,
            $"{BaseUrl}/identityGovernance/entitlementManagement/accessPackages?$expand=catalog&$top=100",
            payload: null,
            cancellationToken);

        var packages = new List<AccessPackageSummary>();
        if (doc.RootElement.TryGetProperty("value", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in values.EnumerateArray())
            {
                var catalog = item.TryGetProperty("catalog", out var c) ? GetString(c, "displayName") : "Catalogue";
                packages.Add(new AccessPackageSummary(
                    Id: GetString(item, "id"),
                    DisplayName: GetString(item, "displayName"),
                    CatalogName: catalog,
                    Description: GetString(item, "description"),
                    ExpirationDays: 90,
                    RequiresApproval: true,
                    ManagerDisplayName: "Gestionnaire Entitlement Management"));
            }
        }

        return packages;
    }

    public async Task<AccessPackageRequestResult> RequestAccessPackageAsync(
        string packageId,
        string requestorUpn,
        string justification,
        CancellationToken cancellationToken = default)
    {
        if (!_options.WritesEnabled)
        {
            return new AccessPackageRequestResult(false, "Les écritures Entra ID sont désactivées.");
        }

        var userId = await ResolveUserIdAsync(requestorUpn, cancellationToken);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return new AccessPackageRequestResult(false, $"Utilisateur Entra « {requestorUpn} » introuvable.");
        }

        var body = new
        {
            requestType = "adminAdd",
            justification,
            assignment = new
            {
                targetId = userId,
                accessPackageId = packageId
            }
        };

        using var doc = await SendJsonAsync(
            HttpMethod.Post,
            $"{BaseUrl}/identityGovernance/entitlementManagement/assignmentRequests",
            body,
            cancellationToken);

        var id = GetString(doc.RootElement, "id");
        return new AccessPackageRequestResult(
            true,
            $"Demande de paquet d'accès créée dans Entitlement Management ({id}).",
            id,
            clock.GetUtcNow().AddDays(90));
    }

    public async Task<IReadOnlyList<AccessReviewSummary>> ListAccessReviewsAsync(
        CancellationToken cancellationToken = default)
    {
        using var doc = await SendJsonAsync(
            HttpMethod.Get,
            $"{BaseUrl}/identityGovernance/accessReviews/definitions?$top=50",
            payload: null,
            cancellationToken);

        var reviews = new List<AccessReviewSummary>();
        if (doc.RootElement.TryGetProperty("value", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in values.EnumerateArray())
            {
                reviews.Add(new AccessReviewSummary(
                    Id: GetString(item, "id"),
                    DisplayName: GetString(item, "displayName"),
                    ScopeName: GetString(item, "descriptionForAdmins"),
                    OwnerUpn: "",
                    DueAt: GetDateTimeOffset(item, "lastModifiedDateTime")?.AddDays(14) ?? clock.GetUtcNow().AddDays(14),
                    Status: GetString(item, "status"),
                    TotalDecisions: 0,
                    PendingDecisions: 0,
                    CertifiedCount: 0,
                    RevokedCount: 0));
            }
        }

        return reviews;
    }

    public async Task<IReadOnlyList<AccessReviewDecisionItem>> ListAccessReviewDecisionsAsync(
        string reviewId,
        CancellationToken cancellationToken = default)
    {
        using var instances = await SendJsonAsync(
            HttpMethod.Get,
            $"{BaseUrl}/identityGovernance/accessReviews/definitions/{Uri.EscapeDataString(reviewId)}/instances?$top=1",
            payload: null,
            cancellationToken);

        if (!instances.RootElement.TryGetProperty("value", out var arr)
            || arr.ValueKind != JsonValueKind.Array
            || arr.GetArrayLength() == 0)
        {
            return [];
        }

        var instanceId = GetString(arr[0], "id");
        using var decisions = await SendJsonAsync(
            HttpMethod.Get,
            $"{BaseUrl}/identityGovernance/accessReviews/definitions/{Uri.EscapeDataString(reviewId)}/instances/{Uri.EscapeDataString(instanceId)}/decisions?$top=100",
            payload: null,
            cancellationToken);

        var list = new List<AccessReviewDecisionItem>();
        if (decisions.RootElement.TryGetProperty("value", out var dArr) && dArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in dArr.EnumerateArray())
            {
                var principal = item.TryGetProperty("principal", out var p) ? p : default;
                var resource = item.TryGetProperty("resource", out var r) ? r : default;
                var decisionStr = GetString(item, "decision");
                var kind = decisionStr.Equals("Approve", StringComparison.OrdinalIgnoreCase)
                    ? AccessReviewDecisionKind.Approved
                    : decisionStr.Equals("Deny", StringComparison.OrdinalIgnoreCase)
                        ? AccessReviewDecisionKind.Denied
                        : AccessReviewDecisionKind.Pending;

                list.Add(new AccessReviewDecisionItem(
                    Id: $"{instanceId}:{GetString(item, "id")}",
                    ReviewId: reviewId,
                    PrincipalUpn: GetString(principal, "userPrincipalName"),
                    PrincipalDisplayName: GetString(principal, "displayName"),
                    AccessName: GetString(resource, "displayName"),
                    Decision: kind,
                    Justification: GetString(item, "justification"),
                    DecidedBy: item.TryGetProperty("reviewedBy", out var rb) ? GetString(rb, "userPrincipalName") : null,
                    DecidedAt: GetDateTimeOffset(item, "reviewedDateTime")));
            }
        }

        return list;
    }

    public async Task<AccessReviewDecisionItem?> SubmitAccessReviewDecisionAsync(
        string reviewId,
        string decisionId,
        AccessReviewDecisionKind decision,
        string justification,
        string reviewerUpn,
        CancellationToken cancellationToken = default)
    {
        if (!_options.WritesEnabled)
        {
            throw new InvalidOperationException("Les écritures Entra ID sont désactivées.");
        }

        var parts = decisionId.Split(':', 2);
        if (parts.Length != 2)
        {
            return null;
        }

        var instanceId = parts[0];
        var rawDecisionId = parts[1];
        var graphDecision = decision == AccessReviewDecisionKind.Approved ? "Approve" : "Deny";

        var body = new
        {
            decision = graphDecision,
            justification
        };

        await SendNoContentAsync(
            HttpMethod.Patch,
            $"{BaseUrl}/identityGovernance/accessReviews/definitions/{Uri.EscapeDataString(reviewId)}/instances/{Uri.EscapeDataString(instanceId)}/decisions/{Uri.EscapeDataString(rawDecisionId)}",
            body,
            cancellationToken);

        return new AccessReviewDecisionItem(
            Id: decisionId,
            ReviewId: reviewId,
            PrincipalUpn: reviewerUpn,
            PrincipalDisplayName: reviewerUpn,
            AccessName: reviewId,
            Decision: decision,
            Justification: justification,
            DecidedBy: reviewerUpn,
            DecidedAt: clock.GetUtcNow());
    }

    private async Task<string?> ResolveUserIdAsync(string upn, CancellationToken cancellationToken)
    {
        var token = await tokenProvider.GetAccessTokenAsync(cancellationToken);
        var url = $"{BaseUrl}/users/{Uri.EscapeDataString(upn)}?$select=id,userPrincipalName";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Erreur Microsoft Graph {Method} {Url} : HTTP {StatusCode}.", HttpMethod.Get, url, (int)response.StatusCode);
            throw new InvalidOperationException(
                $"Microsoft Graph a retourné HTTP {(int)response.StatusCode}.");
        }

        using var doc = string.IsNullOrWhiteSpace(body)
            ? JsonDocument.Parse("{}")
            : JsonDocument.Parse(body);

        var id = GetString(doc.RootElement, "id");
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    private async Task<JsonDocument> SendJsonAsync(
        HttpMethod method,
        string url,
        object? payload,
        CancellationToken cancellationToken)
    {
        var token = await tokenProvider.GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (payload is not null)
        {
            var json = JsonSerializer.Serialize(payload);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Erreur Microsoft Graph {Method} {Url} : HTTP {StatusCode}.", method, url, (int)response.StatusCode);
            throw new InvalidOperationException(
                $"Microsoft Graph a retourné HTTP {(int)response.StatusCode}.");
        }

        return string.IsNullOrWhiteSpace(body)
            ? JsonDocument.Parse("{}")
            : JsonDocument.Parse(body);
    }

    private async Task SendNoContentAsync(
        HttpMethod method,
        string url,
        object payload,
        CancellationToken cancellationToken)
    {
        var token = await tokenProvider.GetAccessTokenAsync(cancellationToken);
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var json = JsonSerializer.Serialize(payload);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Erreur Microsoft Graph {Method} {Url} : HTTP {StatusCode}.", method, url, (int)response.StatusCode);
            throw new InvalidOperationException(
                $"Microsoft Graph a retourné HTTP {(int)response.StatusCode}.");
        }
    }

    private static EntraGroupSummary ParseGroup(JsonElement item) => new(
        Id: GetString(item, "id"),
        DisplayName: GetString(item, "displayName"),
        Description: GetString(item, "description"),
        OnPremisesSyncEnabled: GetBool(item, "onPremisesSyncEnabled", defaultValue: false),
        SecurityEnabled: GetBool(item, "securityEnabled", defaultValue: true),
        MailEnabled: GetBool(item, "mailEnabled", defaultValue: false));

    private static string GetString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static bool GetBool(JsonElement element, string property, bool defaultValue) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : defaultValue;

    private static (DateTimeOffset? ExpiresAt, bool IsBreakGlass) ParseScheduleExpiration(
        JsonElement item,
        DateTimeOffset fallbackStart)
    {
        if (!item.TryGetProperty("scheduleInfo", out var scheduleInfo)
            || scheduleInfo.ValueKind != JsonValueKind.Object)
        {
            return (null, false);
        }

        var start = GetDateTimeOffset(scheduleInfo, "startDateTime") ?? fallbackStart;
        if (!scheduleInfo.TryGetProperty("expiration", out var expiration)
            || expiration.ValueKind != JsonValueKind.Object)
        {
            return (null, false);
        }

        var type = GetString(expiration, "type");
        if (string.Equals(type, "noExpiration", StringComparison.OrdinalIgnoreCase))
        {
            return (null, true);
        }

        var endDateTime = GetDateTimeOffset(expiration, "endDateTime");
        if (endDateTime is not null)
        {
            return (endDateTime, false);
        }

        var duration = GetString(expiration, "duration");
        if (!string.IsNullOrWhiteSpace(duration))
        {
            try
            {
                return (start.Add(XmlConvert.ToTimeSpan(duration)), false);
            }
            catch (FormatException)
            {
            }
        }

        return (null, false);
    }

    private static DateTimeOffset? GetDateTimeOffset(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(value.GetString(), out var parsed)
            ? parsed
            : null;
}
