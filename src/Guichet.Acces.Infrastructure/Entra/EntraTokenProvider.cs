using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Guichet.Acces.Application.Entra;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Infrastructure.Entra;

public interface IEntraTokenProvider
{
    Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default);
}

public sealed class EntraTokenProvider(
    HttpClient httpClient,
    IOptions<EntraOptions> options,
    TimeProvider clock) : IEntraTokenProvider
{
    private readonly EntraOptions _options = options.Value;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _cachedToken;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        if (!string.IsNullOrEmpty(_cachedToken) && now < _expiresAt.AddMinutes(-2))
        {
            return _cachedToken;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            now = clock.GetUtcNow();
            if (!string.IsNullOrEmpty(_cachedToken) && now < _expiresAt.AddMinutes(-2))
            {
                return _cachedToken;
            }

            var tokenEndpoint =
                $"{_options.AuthorityBaseUrl.TrimEnd('/')}/{Uri.EscapeDataString(_options.TenantId)}/oauth2/v2.0/token";

            var fields = new Dictionary<string, string>
            {
                ["client_id"] = _options.ClientId,
                ["scope"] = "https://graph.microsoft.com/.default",
                ["grant_type"] = "client_credentials"
            };

            if (!string.IsNullOrWhiteSpace(_options.CertificatePath))
            {
                fields["client_assertion_type"] =
                    "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
                fields["client_assertion"] = BuildCertificateAssertion(tokenEndpoint, now);
            }
            else if (!string.IsNullOrWhiteSpace(_options.ClientSecret))
            {
                fields["client_secret"] = _options.ClientSecret;
            }
            else
            {
                throw new InvalidOperationException(
                    "Aucun justificatif Entra configuré (CertificatePath ou ClientSecret).");
            }

            using var content = new FormUrlEncodedContent(fields);
            using var response = await httpClient.PostAsync(tokenEndpoint, content, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Échec d'acquisition du jeton Entra ID (HTTP {(int)response.StatusCode}).");
            }

            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var accessToken = root.GetProperty("access_token").GetString();
            var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;

            if (string.IsNullOrWhiteSpace(accessToken))
            {
                throw new InvalidOperationException("Réponse Entra ID invalide : access_token absent.");
            }

            _cachedToken = accessToken;
            _expiresAt = now.AddSeconds(expiresIn);
            return accessToken;
        }
        finally
        {
            _gate.Release();
        }
    }

    private string BuildCertificateAssertion(string audience, DateTimeOffset now)
    {
        using var cert = X509CertificateLoader.LoadPkcs12FromFile(
            _options.CertificatePath!,
            _options.CertificatePassword);

        using var rsa = cert.GetRSAPrivateKey()
            ?? throw new InvalidOperationException("Le certificat Entra ne contient pas de clé privée RSA.");

        var thumbprint = Base64UrlEncode(cert.GetCertHash(HashAlgorithmName.SHA1));
        var headerJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["alg"] = "RS256",
            ["typ"] = "JWT",
            ["x5t"] = thumbprint
        });

        var payloadJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["aud"] = audience,
            ["iss"] = _options.ClientId,
            ["sub"] = _options.ClientId,
            ["jti"] = Guid.NewGuid().ToString("D"),
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.AddMinutes(10).ToUnixTimeSeconds()
        });

        var signingInput = $"{Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson))}.{Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson))}";
        var signature = rsa.SignData(
            Encoding.UTF8.GetBytes(signingInput),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        return $"{signingInput}.{Base64UrlEncode(signature)}";
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}
