using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Guichet.Acces.Application.Itsm;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Infrastructure.Itsm;

public sealed class ServiceNowItsmConnector(
    HttpClient httpClient,
    IOptions<ItsmOptions> options) : IItsmConnector
{
    private readonly ItsmOptions _options = options.Value;

    public bool IsEnabled => _options.Enabled && _options.Provider == ItsmProvider.ServiceNow;

    public ItsmProvider Provider => ItsmProvider.ServiceNow;

    public async Task<ItsmTicketValidationResult> ValidateTicketAsync(
        string ticketNumber,
        string expectedRequesterEmail,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return ItsmTicketValidationResult.Valid(ticketNumber, "Disabled", expectedRequesterEmail, null);
        }

        var normalized = ticketNumber?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return ItsmTicketValidationResult.Invalid(normalized, "Le numéro de billet ServiceNow est requis.");
        }

        try
        {
            var table = ResolveTable(normalized);
            var url = $"{TrimBaseUrl()}/api/now/table/{table}?sysparm_query=number%3D{Uri.EscapeDataString(normalized)}&sysparm_limit=1&sysparm_display_value=all";
            using var request = CreateRequest(HttpMethod.Get, url);
            using var response = await httpClient.SendAsync(request, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return ItsmTicketValidationResult.Invalid(
                    normalized,
                    $"ServiceNow a répondu avec le statut HTTP {(int)response.StatusCode}.");
            }

            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            if (!doc.RootElement.TryGetProperty("result", out var results)
                || results.ValueKind != JsonValueKind.Array
                || results.GetArrayLength() == 0)
            {
                return ItsmTicketValidationResult.Invalid(
                    normalized,
                    $"Le billet ServiceNow « {normalized} » est introuvable.");
            }

            var item = results[0];
            var stateDisplay = ReadFieldDisplayOrValue(item, "state", preferDisplay: true);
            var stateRaw = ReadFieldDisplayOrValue(item, "state", preferDisplay: false);
            var summary = ReadFieldDisplayOrValue(item, "short_description", preferDisplay: true);
            var requester = ReadFieldDisplayOrValue(item, "requested_by", preferDisplay: true)
                            ?? ReadFieldDisplayOrValue(item, "caller_id", preferDisplay: true)
                            ?? ReadFieldDisplayOrValue(item, "opened_by", preferDisplay: true);

            if (!_options.IsStateAllowed(stateDisplay) && !_options.IsStateAllowed(stateRaw))
            {
                return ItsmTicketValidationResult.Invalid(
                    normalized,
                    $"Le billet ServiceNow « {normalized} » n'est pas dans un état ouvert/autorisé ({stateDisplay ?? stateRaw ?? "inconnu"}).");
            }

            if (_options.RequireRequesterMatch
                && !string.IsNullOrWhiteSpace(expectedRequesterEmail)
                && (string.IsNullOrWhiteSpace(requester)
                    || !MatchesRequester(requester, expectedRequesterEmail)))
            {
                return ItsmTicketValidationResult.Invalid(
                    normalized,
                    $"Le billet ServiceNow « {normalized} » ne correspond pas au demandeur ({expectedRequesterEmail}).");
            }

            return ItsmTicketValidationResult.Valid(normalized, stateDisplay ?? stateRaw, requester, summary);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return ItsmTicketValidationResult.Invalid(
                normalized,
                $"Validation ServiceNow impossible : {exception.Message}");
        }
    }

    public async Task<ItsmCommentResult> AddAuditCommentAsync(
        string ticketNumber,
        string comment,
        CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
        {
            return ItsmCommentResult.Ok;
        }

        var normalized = ticketNumber?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return ItsmCommentResult.Failure("Numéro de billet ServiceNow vide.");
        }

        try
        {
            var table = ResolveTable(normalized);
            var lookupUrl = $"{TrimBaseUrl()}/api/now/table/{table}?sysparm_query=number%3D{Uri.EscapeDataString(normalized)}&sysparm_fields=sys_id&sysparm_limit=1";
            using var lookupRequest = CreateRequest(HttpMethod.Get, lookupUrl);
            using var lookupResponse = await httpClient.SendAsync(lookupRequest, cancellationToken);
            if (!lookupResponse.IsSuccessStatusCode)
            {
                return ItsmCommentResult.Failure($"Recherche ServiceNow HTTP {(int)lookupResponse.StatusCode}.");
            }

            using var lookupStream = await lookupResponse.Content.ReadAsStreamAsync(cancellationToken);
            using var lookupDoc = await JsonDocument.ParseAsync(lookupStream, cancellationToken: cancellationToken);
            if (!lookupDoc.RootElement.TryGetProperty("result", out var results)
                || results.ValueKind != JsonValueKind.Array
                || results.GetArrayLength() == 0)
            {
                return ItsmCommentResult.Failure($"Billet ServiceNow « {normalized} » introuvable.");
            }

            var sysId = ReadFieldDisplayOrValue(results[0], "sys_id", preferDisplay: false);
            if (string.IsNullOrWhiteSpace(sysId))
            {
                return ItsmCommentResult.Failure($"Identifiant sys_id absent pour « {normalized} ».");
            }

            var patchUrl = $"{TrimBaseUrl()}/api/now/table/{table}/{Uri.EscapeDataString(sysId)}";
            using var patchRequest = CreateRequest(HttpMethod.Patch, patchUrl);
            patchRequest.Content = new StringContent(
                JsonSerializer.Serialize(new { work_notes = comment }),
                Encoding.UTF8,
                "application/json");

            using var patchResponse = await httpClient.SendAsync(patchRequest, cancellationToken);
            return patchResponse.IsSuccessStatusCode
                ? ItsmCommentResult.Ok
                : ItsmCommentResult.Failure($"Mise à jour ServiceNow HTTP {(int)patchResponse.StatusCode}.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return ItsmCommentResult.Failure(exception.Message);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(_options.Username))
        {
            var raw = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.Username}:{_options.ApiToken}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", raw);
        }
        else if (!string.IsNullOrWhiteSpace(_options.ApiToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiToken);
        }

        return request;
    }

    private string TrimBaseUrl() => (_options.BaseUrl ?? string.Empty).Trim().TrimEnd('/');

    private static string ResolveTable(string ticketNumber)
    {
        if (ticketNumber.StartsWith("CHG", StringComparison.OrdinalIgnoreCase))
        {
            return "change_request";
        }

        if (ticketNumber.StartsWith("RITM", StringComparison.OrdinalIgnoreCase))
        {
            return "sc_req_item";
        }

        return "incident";
    }

    private static string? ReadFieldDisplayOrValue(JsonElement item, string propertyName, bool preferDisplay)
    {
        if (!item.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        if (prop.ValueKind == JsonValueKind.Object)
        {
            var primary = preferDisplay ? "display_value" : "value";
            var secondary = preferDisplay ? "value" : "display_value";
            if (prop.TryGetProperty(primary, out var p) && p.ValueKind == JsonValueKind.String)
            {
                return p.GetString();
            }

            if (prop.TryGetProperty(secondary, out var s) && s.ValueKind == JsonValueKind.String)
            {
                return s.GetString();
            }
        }

        return null;
    }

    private static bool MatchesRequester(string ticketRequester, string expectedEmail)
    {
        var req = ticketRequester.Trim();
        var exp = expectedEmail.Trim();
        if (req.Equals(exp, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (req.Contains('@', StringComparison.Ordinal))
        {
            return false;
        }

        var slash = req.LastIndexOf('\\');
        var normalizedReq = slash >= 0 ? req[(slash + 1)..] : req;
        var localPart = exp.Contains('@', StringComparison.Ordinal) ? exp[..exp.IndexOf('@')] : exp;
        return normalizedReq.Equals(localPart, StringComparison.OrdinalIgnoreCase);
    }
}
