using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Domain.AccessRequests;
using Guichet.Acces.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class NotificationReminderTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(
        Path.GetTempPath(),
        $"guichet-reminder-tests-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = _databasePath + suffix;
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Reminder_IsSentOncePerDayPerRecipient()
    {
        var now = new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);
        var database = new SqliteDatabase(_databasePath);
        database.Initialize();
        var store = new SqliteNotificationStore(database);
        var notifier = new NotificationService(
            store,
            new FakeEmailSender(),
            Options.Create(new EmailOptions { Enabled = false }),
            new FakeProfiles(),
            new FakeDirectory(now),
            new FakeCurrentUser(),
            clock,
            NullLogger<NotificationService>.Instance);
        var service = new NotificationReminderService(
            new FakeRepository(Request(now)),
            notifier,
            Options.Create(new NotificationOptions
            {
                RemindersEnabled = true,
                ReminderAfterHours = 24
            }),
            clock,
            NullLogger<NotificationReminderService>.Instance);

        var first = await service.RunAsync();
        var second = await service.RunAsync();

        Assert.Equal(1, first.Sent);
        Assert.Equal(0, second.Sent);
        Assert.Single(await store.ListForAsync("approver@example.org"));

        clock.Advance(TimeSpan.FromDays(1));
        var third = await service.RunAsync();

        Assert.Equal(1, third.Sent);
        Assert.Equal(2, (await store.ListForAsync("approver@example.org")).Count);
    }

    private static AccessRequest Request(DateTimeOffset now) => new()
    {
        Id = "D-2026-3001",
        Kind = RequestKind.Role,
        Title = "Accès temporaire",
        Scope = "Rôle de validateur",
        RequesterName = "Amina Benali",
        RequesterInitials = "AB",
        RequesterRole = "Demandeuse",
        RequesterEmail = "amina.benali@exemple.org",
        TypeLabel = "Rôle · Validation",
        Duration = "30 jours",
        DueAt = now.AddHours(48),
        Risk = RequestRisk.Low,
        Justification = "Besoin de validation.",
        SubmittedAt = now.AddHours(-30)
    };

    private sealed class FakeRepository(AccessRequest request) : IAccessRequestRepository
    {
        public Task<IReadOnlyList<AccessRequest>> ListAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AccessRequest>>([request]);

        public Task<AccessRequest?> FindAsync(
            string id,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<AccessRequest?>(id == request.Id ? request : null);

        public Task SaveAsync(
            AccessRequest request,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeProfiles : IUserProfileStore
    {
        private static readonly UserProfile Approver = new(
            "approver@example.org",
            "Approbateur",
            "AP",
            new HashSet<string> { AppRoles.Approver },
            new HashSet<string>());

        public Task<UserProfile?> FindAsync(
            string identity,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<UserProfile?>(null);

        public Task<IReadOnlyList<UserProfile>> ListAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UserProfile>>([Approver]);
    }

    private sealed class FakeDirectory(DateTimeOffset now) : IDirectoryGroupReader
    {
        public Task<DirectorySnapshot> ReadGroupsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new DirectorySnapshot([], now));

        public Task<DirectoryGroupDetails?> ReadGroupAsync(
            string name,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<DirectoryGroupDetails?>(null);

        public Task<IReadOnlySet<string>> GetManagedGroupsAsync(
            string accountName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    }

    private sealed class FakeCurrentUser : ICurrentUserAccessor
    {
        public Task<CurrentUserContext?> GetAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentUserContext?>(null);
    }

    private sealed class FakeEmailSender : IEmailSender
    {
        public Task SendAsync(
            string recipientEmail,
            string subject,
            string body,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now = _now.Add(by);
    }
}
