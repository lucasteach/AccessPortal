using Guichet.Acces.Application.Expirations;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Domain.AccessRequests;
using Guichet.Acces.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace Guichet.Acces.Tests;

public sealed class PersistenceTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(
        Path.GetTempPath(),
        $"guichet-tests-{Guid.NewGuid():N}.db");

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
    public async Task AccessRequests_SurviveRepositoryRecreation()
    {
        var first = CreateDatabase();
        var repository = new SqliteAccessRequestRepository(first);
        var request = Request("D-2026-0001");
        await repository.SaveAsync(request);

        var second = CreateDatabase();
        var reopened = new SqliteAccessRequestRepository(second);
        var loaded = await reopened.FindAsync(request.Id);

        Assert.NotNull(loaded);
        Assert.Equal(RequestKind.Group, loaded.Kind);
        Assert.Equal(RequestRisk.Medium, loaded.Risk);
        Assert.Equal("Besoin de test.", loaded.Justification);
        Assert.Single(await reopened.ListAsync());
    }

    [Fact]
    public async Task AccessRequests_UpdateKeepsSingleRow()
    {
        var database = CreateDatabase();
        var repository = new SqliteAccessRequestRepository(database);
        var request = Request("D-2026-0002");
        await repository.SaveAsync(request);

        var decided = request.Approve("approver@example.org", "Validé.", DateTimeOffset.UtcNow).Request!;
        await repository.SaveAsync(decided);

        var all = await repository.ListAsync();
        Assert.Single(all);
        Assert.Equal(RequestStatus.Approved, all[0].Status);
        Assert.Equal("Validé.", all[0].DecisionReason);
    }

    [Fact]
    public async Task Notifications_ArePersistedAndReadStateIsScopedToRecipient()
    {
        var database = CreateDatabase();
        var store = new SqliteNotificationStore(database);
        await store.AddAsync(Notification("n1", "amina@example.org", NotificationKind.RequestSubmitted));
        await store.AddAsync(Notification("n2", "amina@example.org", NotificationKind.RequestApproved));
        await store.AddAsync(Notification("n3", "autre@example.org", NotificationKind.RequestSubmitted));

        var reopened = new SqliteNotificationStore(CreateDatabase());
        Assert.Equal(2, await reopened.CountUnreadAsync("amina@example.org"));
        Assert.Single(await reopened.ListForAsync("autre@example.org"));

        var readAt = DateTimeOffset.UtcNow;
        await reopened.MarkReadAsync("n1", "amina@example.org", readAt);
        await reopened.MarkReadAsync("n2", "autre@example.org", readAt);

        Assert.Equal(1, await reopened.CountUnreadAsync("amina@example.org"));
        var mine = await reopened.ListForAsync("amina@example.org");
        Assert.Equal("n2", mine[0].Id);
        Assert.NotNull(mine[1].ReadAt);
    }

    [Fact]
    public async Task Notifications_EmailStateIsUpdated()
    {
        var database = CreateDatabase();
        var store = new SqliteNotificationStore(database);
        await store.AddAsync(Notification("n1", "amina@example.org", NotificationKind.RequestSubmitted));

        await store.UpdateEmailAsync("n1", "failed", "SMTP indisponible");

        var notification = (await store.ListForAsync("amina@example.org")).Single();
        Assert.Equal("failed", notification.EmailState);
        Assert.Equal("SMTP indisponible", notification.EmailError);
    }

    [Fact]
    public async Task MembershipExpirations_SurviveRecreationAndActiveLookup()
    {
        var store = new SqliteMembershipExpirationStore(CreateDatabase());
        var expiration = new MembershipExpiration(
            "EXP-TEST",
            "APP-Test",
            "amina.benali",
            "Amina Benali",
            DateTimeOffset.UtcNow.AddDays(7),
            "Fin du mandat.",
            MembershipExpirationStatus.Scheduled,
            DateTimeOffset.UtcNow,
            null,
            null,
            null);

        await store.SaveAsync(expiration);

        var reopened = new SqliteMembershipExpirationStore(CreateDatabase());
        var active = await reopened.FindActiveAsync("APP-Test", "amina.benali");
        var all = await reopened.ListAsync();

        Assert.NotNull(active);
        Assert.Equal("Amina Benali", active.MemberDisplayName);
        Assert.Single(all);
        Assert.Equal(MembershipExpirationStatus.Scheduled, all[0].Status);
    }

    private SqliteDatabase CreateDatabase()
    {
        var database = new SqliteDatabase(_databasePath);
        database.Initialize();
        return database;
    }

    private static AccessNotification Notification(
        string id,
        string recipient,
        NotificationKind kind) => new(
        id,
        recipient,
        "Titre",
        "Contenu",
        "D-2026-0001",
        kind,
        DateTimeOffset.UtcNow,
        null,
        "disabled",
        null);

    private static AccessRequest Request(string id) => new()
    {
        Id = id,
        Kind = RequestKind.Group,
        Title = "Accès au groupe",
        Scope = "APP-Test",
        RequesterName = "Amina Benali",
        RequesterInitials = "AB",
        RequesterRole = "Demandeuse",
        RequesterEmail = "amina@example.org",
        TypeLabel = "Groupe AD · Test",
        Duration = "30 jours",
        DueAt = DateTimeOffset.UtcNow.AddHours(48),
        Risk = RequestRisk.Medium,
        Justification = "Besoin de test.",
        SubmittedAt = DateTimeOffset.UtcNow
    };
}
