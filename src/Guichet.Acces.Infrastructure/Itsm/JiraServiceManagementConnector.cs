using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Guichet.Acces.Application.Itsm;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Infrastructure.Itsm;

public sealed class JiraServiceManagementConnector(
    HttpClient httpClient,
    IOptions<ItsmOptions> options) : IItsmConnector
{
    private readonly ItsmOptions _options = options.Value;

    public bool IsEnabled => _options.Enabled && _options.Provider == ItsmProvider.JiraServiceManagement;

    public ItsmProvider Provider => ItsmProvider.JiraServiceManagement;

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
            return ItsmTicketValidationResult.Invalid(normalized, "La clé de billet Jira Service Management est requise.");
        }

        try
        {
            var url = $"{TrimBaseUrl()}/rest/api/3/issue/{Uri.EscapeDataString(normalized)}?fields=status,summary,reporter";
            using var request = CreateRequest(HttpMethod.Get, url);
            using var response = await httpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return ItsmTicketValidationResult.Invalid(
                    normalized,
                    $"Le billet Jira « {normalized} » est introuvable.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return ItsmTicketValidationResult.Invalid(
                    normalized,
                    $"Jira Service Management a répondu avec le statut HTTP {(int)response.StatusCode}.");
            }

            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            if (!doc.RootElement.TryGetProperty("fields", out var fields))
            {
                return ItsmTicketValidationResult.Invalid(
                    normalized,
                    $"Réponse Jira incomplète pour le billet « {normalized} ».");
            }

            string? statusName = null;
            string? statusCategoryKey = null;
            if (fields.TryGetProperty("status", out var statusObj))
            {
                if (statusObj.TryGetProperty("name", out var nameEl))
                {
                    statusName = nameEl.GetString();
                }

                if (statusObj.TryGetProperty("statusCategory", out var catEl)
                    && catEl.TryGetProperty("key", out var keyEl))
                {
                    statusCategoryKey = keyEl.GetString();
                }
            }

            var summary = fields.TryGetProperty("summary", out var summaryEl) ? summaryEl.GetString() : null;
            string? reporterEmail = null;
            if (fields.TryGetProperty("reporter", out var reporterObj) && reporterObj.ValueKind == JsonValueKind.Object)
            {
                if (reporterObj.TryGetProperty("emailAddress", out var emailEl))
                {
                    reporterEmail = emailEl.GetString();
                }
                else if (reporterObj.TryGetProperty("displayName", out var displayEl))
                {
                    reporterEmail = displayEl.GetString();
                }
            }

            if (string.Equals(statusCategoryKey, "done", StringComparison.OrdinalIgnoreCase)
                || !_options.IsStateAllowed(statusName))
            {
                return ItsmTicketValidationResult.Invalid(
                    normalized,
                    $"Le billet Jira « {normalized} » n'est pas dans un état ouvert/autorisé ({statusName ?? "inconnu"}).");
            }

            if (_options.RequireRequesterMatch
                && !string.IsNullOrWhiteSpace(expectedRequesterEmail)
                && (string.IsNullOrWhiteSpace(reporterEmail)
                    || !reporterEmail.Trim().Equals(expectedRequesterEmail.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                return ItsmTicketValidationResult.Invalid(
                    normalized,
                    $"Le billet Jira « {normalized} » ne correspond pas au demandeur ({expectedRequesterEmail}).");
            }

            return ItsmTicketValidationResult.Valid(normalized, statusName, reporterEmail, summary);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return ItsmTicketValidationResult.Invalid(
                normalized,
                $"Validation Jira Service Management impossible : {exception.Message}");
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
            return ItsmCommentResult.Failure("Clé de billet Jira vide.");
        }

        try
        {
            var url = $"{TrimBaseUrl()}/rest/api/3/issue/{Uri.EscapeDataString(normalized)}/comment";
            using var request = CreateRequest(HttpMethod.Post, url);

            // Format Atlassian Document Format (ADF) requis par l'API REST Jira v3.
            var adfPayload = new
            {
                body = new
                {
                    type = "doc",
                    version = 1,
                    content = new[]
                    {
                        new
                        {
                            type = "paragraph",
                            content = new[]
                            {
                                new { type = "text", text = comment }
                            }
                        }
                    }
                }
            };

            request.Content = new StringContent(
                JsonSerializer.Serialize(adfPayload),
                Encoding.UTF8,
                "application/json");

            using var response = await httpClient.SendAsync(request, cancellationToken);
            return response.IsSuccessStatusCode
                ? ItsmCommentResult.Ok
                : ItsmCommentResult.Failure($"Commentaire Jira HTTP {(int)response.StatusCode}.");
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
}
