using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class NotificationOutboxTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(
        Path.GetTempPath(),
        $"guichet-outbox-tests-{Guid.NewGuid():N}.db");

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
    public async Task Outbox_SendsDueEmailAndMarksItSent()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero));
        var store = new SqliteNotificationStore(CreateDatabase());
        await store.AddAsync(Notification("n1", clock.GetUtcNow().AddMinutes(-1)));

        var sender = new FakeEmailSender();
        var service = CreateService(store, sender, clock);
        var result = await service.RunAsync();

        Assert.Equal(1, result.Sent);
        var item = Assert.Single(await store.ListForAsync("recette@example.org"));
        Assert.Equal("sent", item.EmailState);
        Assert.Equal(1, item.EmailAttempts);
        Assert.Equal(1, sender.Sent);
    }

    [Fact]
    public async Task Outbox_RetriesWithBackoffAndStopsAtMaxAttempts()
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero));
        var store = new SqliteNotificationStore(CreateDatabase());
        await store.AddAsync(Notification("n1", clock.GetUtcNow().AddMinutes(-1)));

        var sender = new FakeEmailSender { Fail = true };
        var service = CreateService(store, sender, clock);

        await service.RunAsync();
        var first = Assert.Single(await store.ListForAsync("recette@example.org"));
        Assert.Equal("failed", first.EmailState);
        Assert.Equal(1, first.EmailAttempts);
        Assert.Equal(clock.GetUtcNow().AddMinutes(5), first.EmailNextAttemptAt);

        clock.Advance(TimeSpan.FromMinutes(6));
        await service.RunAsync();
        var second = Assert.Single(await store.ListForAsync("recette@example.org"));
        Assert.Equal("failed", second.EmailState);
        Assert.Equal(2, second.EmailAttempts);
        Assert.Null(second.EmailNextAttemptAt);

        clock.Advance(TimeSpan.FromMinutes(30));
        var third = await service.RunAsync();
        Assert.Equal(0, third.Sent);
        Assert.Equal(0, third.Failed);
    }

    [Fact]
    public async Task Store_DeduplicatesNotificationsWithSameKey()
    {
        var store = new SqliteNotificationStore(CreateDatabase());
        var now = DateTimeOffset.UtcNow;

        Assert.True(await store.AddAsync(Notification("n1", now, "same-key")));
        Assert.False(await store.AddAsync(Notification("n2", now, "same-key")));
        Assert.Single(await store.ListForAsync("recette@example.org"));
    }

    private NotificationOutboxService CreateService(
        INotificationStore store,
        IEmailSender sender,
        TimeProvider clock) =>
        new(
            store,
            sender,
            Options.Create(new EmailOptions
            {
                Enabled = true,
                MaxAttempts = 2,
                RetryMinutes = 5
            }),
            Options.Create(new NotificationOptions { BatchSize = 50 }),
            clock,
            NullLogger<NotificationOutboxService>.Instance);

    private SqliteDatabase CreateDatabase()
    {
        var database = new SqliteDatabase(_databasePath);
        database.Initialize();
        return database;
    }

    private static AccessNotification Notification(
        string id,
        DateTimeOffset due,
        string? dedupeKey = null) => new(
        id,
        "recette@example.org",
        "Titre",
        "Contenu",
        "D-2026-1000",
        NotificationKind.RequestSubmitted,
        due,
        null,
        "pending",
        null,
        dedupeKey,
        0,
        due);

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now = _now.Add(by);
    }

    private sealed class FakeEmailSender : IEmailSender
    {
        public bool Fail { get; set; }
        public int Sent { get; private set; }

        public Task SendAsync(
            string recipientEmail,
            string subject,
            string body,
            CancellationToken cancellationToken = default)
        {
            if (Fail)
            {
                throw new InvalidOperationException("SMTP indisponible.");
            }

            Sent++;
            return Task.CompletedTask;
        }
    }
}
