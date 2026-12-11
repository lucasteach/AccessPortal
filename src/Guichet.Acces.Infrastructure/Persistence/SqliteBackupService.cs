using Guichet.Acces.Application.Maintenance;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqliteBackupService(
    SqliteDatabase database,
    IOptions<BackupOptions> options,
    TimeProvider clock,
    ILogger<SqliteBackupService> logger) : IBackupService
{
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
            var fileName = $"guichet-{createdAt:yyyyMMdd-HHmmss-fff}.db";
            var path = Path.Combine(BackupDirectory, fileName);

            using (var connection = database.Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "VACUUM INTO $path";
                command.Parameters.AddWithValue("$path", path);
                command.ExecuteNonQuery();
            }

            var integrity = Verify(path);
            if (!integrity.Equals("ok", StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(path);
                return BackupResult.Failure($"La copie de sauvegarde est invalide : {integrity}.");
            }

            var bytes = new FileInfo(path).Length;
            Cleanup(createdAt);

            logger.LogInformation(
                "Sauvegarde SQLite créée : {Path} ({Bytes} octets).",
                path,
                bytes);

            return new BackupResult(
                true,
                "La sauvegarde a été créée et vérifiée.",
                path,
                bytes,
                createdAt);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Échec de la sauvegarde SQLite.");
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
            .EnumerateFiles(BackupDirectory, "guichet-*.db")
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .Select(file => new BackupFile(file.FullName, file.Length, file.LastWriteTimeUtc))
            .FirstOrDefault();
    }

    private static string Verify(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        return command.ExecuteScalar() as string ?? "inconnu";
    }

    private void Cleanup(DateTimeOffset now)
    {
        var cutoff = now.AddDays(-_options.RetentionDays).UtcDateTime;
        foreach (var file in System.IO.Directory.EnumerateFiles(BackupDirectory, "guichet-*.db"))
        {
            var info = new FileInfo(file);
            if (info.LastWriteTimeUtc >= cutoff)
            {
                continue;
            }

            try
            {
                info.Delete();
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Impossible de supprimer l'ancienne sauvegarde {Path}.", file);
            }
        }
    }
}

