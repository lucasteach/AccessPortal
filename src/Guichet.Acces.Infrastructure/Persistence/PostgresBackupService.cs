using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Guichet.Acces.Application.Maintenance;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class PostgresBackupService(
    PostgresDatabase database,
    IOptions<BackupOptions> options,
    TimeProvider clock,
    ILogger<PostgresBackupService> logger) : IBackupService
{
    private static readonly string[] Tables =
    [
        "access_requests",
        "notifications",
        "membership_expirations",
        "audit_entries"
    ];

    private readonly BackupOptions _options = options.Value;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string BackupDirectory => Path.GetFullPath(_options.Directory);

    public async Task<BackupResult> CreateAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.Enabled)
        {
            return BackupResult.Failure("Les sauvegardes sont désactivées.");
        }

        if (!await _gate.WaitAsync(0, cancellationToken))
        {
            return BackupResult.Failure("Une sauvegarde est déjà en cours.");
        }

        try
        {
            System.IO.Directory.CreateDirectory(BackupDirectory);
            var createdAt = clock.GetUtcNow();
            var fileName = $"guichet-{createdAt:yyyyMMdd-HHmmss-fff}.pgsnap.json";
            var path = Path.Combine(BackupDirectory, fileName);

            var snapshot = new Dictionary<string, object?>
            {
                ["engine"] = "postgresql",
                ["createdAtUtc"] = createdAt.ToString("O"),
                ["tables"] = ExportTables()
            };

            var payload = JsonSerializer.SerializeToUtf8Bytes(
                snapshot,
                new JsonSerializerOptions { WriteIndented = false });

            await File.WriteAllBytesAsync(path, payload, cancellationToken);
            var sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            await File.WriteAllTextAsync($"{path}.sha256", $"{sha256}  {fileName}\n", cancellationToken);

            if (!Verify(path, sha256))
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                return BackupResult.Failure("La copie de sauvegarde PostgreSQL est invalide.");
            }

            var bytes = new FileInfo(path).Length;
            Cleanup(createdAt);

            logger.LogInformation(
                "Sauvegarde PostgreSQL créée et vérifiée : {Path} ({Bytes} octets, SHA-256 {Hash}).",
                path,
                bytes,
                sha256[..12]);

            return new BackupResult(
                true,
                "La sauvegarde PostgreSQL a été créée et vérifiée.",
                path,
                bytes,
                createdAt);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Échec de la sauvegarde PostgreSQL.");
            return BackupResult.Failure(exception.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public BackupFile? GetLatest()
    {
        if (!System.IO.Directory.Exists(BackupDirectory))
        {
            return null;
        }

        return System.IO.Directory
            .EnumerateFiles(BackupDirectory, "guichet-*.pgsnap.json")
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .Select(file => new BackupFile(file.FullName, file.Length, file.LastWriteTimeUtc))
            .FirstOrDefault();
    }

    private Dictionary<string, List<Dictionary<string, object?>>> ExportTables()
    {
        var result = new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.Ordinal);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);

        foreach (var table in Tables)
        {
            var rows = new List<Dictionary<string, object?>>();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT * FROM {table}";

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var row = new Dictionary<string, object?>(reader.FieldCount, StringComparer.Ordinal);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }

                rows.Add(row);
            }

            result[table] = rows;
        }

        transaction.Commit();
        return result;
    }

    private static bool Verify(string path, string expectedSha256)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!actual.Equals(expectedSha256, StringComparison.Ordinal))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(bytes);
            return doc.RootElement.TryGetProperty("tables", out _);
        }
        catch
        {
            return false;
        }
    }

    private void Cleanup(DateTimeOffset now)
    {
        var cutoff = now.AddDays(-_options.RetentionDays).UtcDateTime;
        foreach (var file in System.IO.Directory.EnumerateFiles(BackupDirectory, "guichet-*.pgsnap.json"))
        {
            var info = new FileInfo(file);
            if (info.LastWriteTimeUtc >= cutoff)
            {
                continue;
            }

            try
            {
                info.Delete();
                var hashFile = $"{file}.sha256";
                if (File.Exists(hashFile))
                {
                    File.Delete(hashFile);
                }
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Impossible de supprimer l'ancienne sauvegarde {Path}.", file);
            }
        }
    }
}
