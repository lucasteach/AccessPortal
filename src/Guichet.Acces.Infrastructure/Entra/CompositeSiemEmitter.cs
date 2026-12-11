using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Guichet.Acces.Application.Entra;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Infrastructure.Entra;

public sealed class CompositeSiemEmitter(
    HttpClient httpClient,
    IOptions<SiemOptions> options,
    TimeProvider clock,
    ILogger<CompositeSiemEmitter> logger) : ISiemEmitter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SiemOptions _options = options.Value;
    private readonly Lock _fileLock = new();
    private DateOnly _lastCleanupDate;

    public async Task EmitAsync(SiemEvent @event, CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled)
        {
            return;
        }

        var json = JsonSerializer.Serialize(@event, JsonOptions);

        if (!string.IsNullOrWhiteSpace(_options.FilePath))
        {
            WriteJsonLine(json);
        }

        if (!string.IsNullOrWhiteSpace(_options.WebhookUrl))
        {
            await SendWebhookAsync(json, @event.EventId, cancellationToken);
        }
    }

    private void WriteJsonLine(string json)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var directory = Path.GetFullPath(_options.FilePath);

        lock (_fileLock)
        {
            try
            {
                System.IO.Directory.CreateDirectory(directory);
                var file = Path.Combine(directory, $"siem-{today:yyyyMMdd}.jsonl");
                File.AppendAllText(file, json + Environment.NewLine, Encoding.UTF8);

                if (_lastCleanupDate != today)
                {
                    CleanupOldFiles(directory, today);
                    _lastCleanupDate = today;
                }
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Impossible d'écrire l'événement SIEM dans {Directory}.", directory);
            }
        }
    }

    private void CleanupOldFiles(string directory, DateOnly today)
    {
        var cutoff = today.AddDays(-_options.RetainedDays);
        foreach (var file in System.IO.Directory.EnumerateFiles(directory, "siem-*.jsonl"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Length != "siem-yyyyMMdd".Length)
            {
                continue;
            }

            if (DateOnly.TryParseExact(
                    name["siem-".Length..],
                    "yyyyMMdd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var fileDate)
                && fileDate < cutoff)
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                }
            }
        }
    }

    private async Task SendWebhookAsync(
        string json,
        string eventId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _options.WebhookUrl);
            if (!string.IsNullOrWhiteSpace(_options.WebhookBearerToken))
            {
                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", _options.WebhookBearerToken);
            }

            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await httpClient.SendAsync(request, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Échec de transmission de l'événement SIEM {EventId} vers le webhook : HTTP {StatusCode}.",
                    eventId,
                    (int)response.StatusCode);
            }
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Erreur réseau lors de l'envoi de l'événement SIEM {EventId} vers le webhook.",
                eventId);
        }
    }
}
