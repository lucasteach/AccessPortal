using Guichet.Acces.Application.Maintenance;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Infrastructure.Persistence;

public sealed class SqlServerBackupService(
    SqlServerDatabase database,
    IOptions<BackupOptions> options,
    TimeProvider clock,
    ILogger<SqlServerBackupService> logger) : IBackupService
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
            var fileName = $"guichet-{createdAt:yyyyMMdd-HHmmss-fff}.bak";
            var path = Path.Combine(BackupDirectory, fileName);

            var databaseName = GetDatabaseName();

            using (var connection = database.Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    @"BACKUP DATABASE @db TO DISK = @path WITH NOFORMAT, NOINIT, NAME = @name, SKIP, NOREWIND, NOUNLOAD, STATS = 10";
                command.Parameters.AddWithValue("@db", databaseName);
                command.Parameters.AddWithValue("@path", path);
                command.Parameters.AddWithValue("@name", $"Backup_{createdAt:yyyyMMdd_HHmmss}");
                var result = command.ExecuteNonQuery();
                logger.LogInformation(
                    "Commande BACKUP DATABASE exécutée ({RowsAffected} lignes).",
                    result);
            }

            var integrity = Verify(databaseName, path);
            if (!integrity)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                return BackupResult.Failure("La copie de sauvegarde est invalide.");
            }

            var bytes = new FileInfo(path).Length;
            Cleanup(createdAt);

            logger.LogInformation(
                "Sauvegarde SQL Server créée : {Path} ({Bytes} octets).",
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
            logger.LogError(exception, "Échec de la sauvegarde SQL Server.");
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
            .EnumerateFiles(BackupDirectory, "guichet-*.bak")
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .Select(file => new BackupFile(file.FullName, file.Length, file.LastWriteTimeUtc))
            .FirstOrDefault();
    }

    private string GetDatabaseName()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DB_NAME()";
        return (string)(command.ExecuteScalar() ?? "master");
    }

    private bool Verify(string databaseName, string path)
    {
        try
        {
            using var connection = database.Open();
            using var command = connection.CreateCommand();

            command.CommandText =
                @"RESTORE VERIFYONLY FROM DISK = @path WITH FILE = 1";
            command.Parameters.AddWithValue("@path", path);
            command.ExecuteNonQuery();

            return true;
        }
        catch
        {
            return false;
        }
    }

    private void Cleanup(DateTimeOffset now)
    {
        var cutoff = now.AddDays(-_options.RetentionDays).UtcDateTime;
        foreach (var file in System.IO.Directory.EnumerateFiles(BackupDirectory, "guichet-*.bak"))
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
