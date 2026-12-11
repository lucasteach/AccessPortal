using Guichet.Acces.Application.Maintenance;
using Guichet.Acces.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class BackupTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-backup-tests-{Guid.NewGuid():N}");

    public BackupTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Backup_CreatesVerifiedCopyAndKeepsLatest()
    {
        var databasePath = Path.Combine(_root, "guichet.db");
        var database = new SqliteDatabase(databasePath);
        database.Initialize();
        await new SqliteAccessRequestRepository(database).SaveAsync(Request());

        var backupDirectory = Path.Combine(_root, "backups");
        var service = new SqliteBackupService(
            database,
            Options.Create(new BackupOptions
            {
                Enabled = true,
                Directory = backupDirectory,
                RetentionDays = 14
            }),
            TimeProvider.System,
            NullLogger<SqliteBackupService>.Instance);

        var result = await service.CreateAsync();

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(result.Path);
        Assert.True(File.Exists(result.Path));
        Assert.True(result.Bytes > 0);
        var latest = service.GetLatest();
        Assert.NotNull(latest);
        Assert.Equal(result.Path, latest.Path);

        using var connection = new SqliteConnection($"Data Source={result.Path};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM access_requests";
        Assert.Equal(1, Convert.ToInt32(command.ExecuteScalar()));
    }

    private static Guichet.Acces.Domain.AccessRequests.AccessRequest Request() => new()
    {
        Id = "D-2026-2001",
        Kind = Guichet.Acces.Domain.AccessRequests.RequestKind.Group,
        Title = "Accès au groupe",
        Scope = "APP-Test",
        RequesterName = "Amina Benali",
        RequesterInitials = "AB",
        RequesterRole = "Demandeuse",
        RequesterEmail = "amina@example.org",
        TypeLabel = "Groupe AD · Test",
        Duration = "30 jours",
        DueAt = DateTimeOffset.UtcNow.AddHours(48),
        Risk = Guichet.Acces.Domain.AccessRequests.RequestRisk.Low,
        Justification = "Besoin de test.",
        SubmittedAt = DateTimeOffset.UtcNow
    };
}
