namespace Guichet.Acces.Application.Maintenance;

public sealed record BackupResult(
    bool Succeeded,
    string Message,
    string? Path,
    long Bytes,
    DateTimeOffset CreatedAt)
{
    public static BackupResult Failure(string message) =>
        new(false, message, null, 0, DateTimeOffset.MinValue);
}

public sealed record BackupFile(string Path, long Bytes, DateTime LastWriteAtUtc);

public interface IBackupService
{
    string BackupDirectory { get; }

    Task<BackupResult> CreateAsync(CancellationToken cancellationToken = default);

    BackupFile? GetLatest();
}
