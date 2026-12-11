using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Configuration;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Expirations;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Directory;
using Guichet.Acces.Infrastructure.Persistence;
using Guichet.Acces.Web.Formatting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class MembershipExpirationTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 21, 14, 0, 0, TimeSpan.Zero);
    private static readonly CurrentUserContext Owner = new(
        "sophie.gagnon@exemple.org",
        "Sophie Gagnon",
        "SG",
        new HashSet<string> { AppRoles.Owner },
        new HashSet<string> { "APP-Test" });

    [Fact]
    public async Task Schedule_RequiresOwnerAndExistingMember()
    {
        var store = new FakeStore();
        var service = CreateService(store: store);

        var success = await service.ScheduleAsync(
            "APP-Test",
            "amina.benali",
            Now.AddDays(30),
            "Fin du mandat.");

        var approver = Owner with
        {
            Email = "approbateur@example.org",
            Roles = new HashSet<string> { AppRoles.Approver }
        };
        var denied = await CreateService(user: approver).ScheduleAsync(
            "APP-Test",
            "amina.benali",
            Now.AddDays(30),
            "Tentative.");
        var unknown = await service.ScheduleAsync(
            "APP-Test",
            "inconnu",
            Now.AddDays(30),
            "Compte absent.");

        Assert.True(success.Succeeded);
        Assert.Single(store.Items);
        Assert.Equal("amina.benali", store.Items[0].MemberIdentity);
        Assert.Equal(MembershipExpirationStatus.Scheduled, store.Items[0].Status);
        Assert.False(denied.Succeeded);
        Assert.Contains("propriétaire", denied.Message);
        Assert.False(unknown.Succeeded);
        Assert.Contains("n'est pas membre", unknown.Message);
    }

    [Fact]
    public async Task Schedule_UpdatesExistingActiveExpirationAndResetsNotice()
    {
        var existing = Expiration(Now.AddDays(4)) with { NoticeSentAt = Now.AddDays(-1) };
        var store = new FakeStore([existing]);
        var service = CreateService(store: store);

        var result = await service.ScheduleAsync(
            "APP-Test",
            "amina.benali",
            Now.AddDays(20),
            "Prolongation.");

        Assert.True(result.Succeeded);
        var item = Assert.Single(store.Items);
        Assert.Equal(existing.Id, item.Id);
        Assert.Equal(Now.AddDays(20), item.EndsAt);
        Assert.Null(item.NoticeSentAt);
        Assert.Equal("Prolongation.", item.Reason);
    }

    [Fact]
    public async Task Run_SendsApproachingNoticeOnceWithinSevenDays()
    {
        var store = new FakeStore([Expiration(Now.AddDays(5))]);
        var notifier = new FakeNotifier();
        var service = CreateService(store: store, notifier: notifier);

        var first = await service.RunAsync();
        var second = await service.RunAsync();

        Assert.Equal(1, first.NoticesSent);
        Assert.Equal(0, second.NoticesSent);
        var notice = Assert.Single(notifier.Notices);
        Assert.Equal(ExpirationNoticeKind.Approaching, notice.Kind);
        Assert.Equal("sophie.gagnon@exemple.org", notice.Recipient);
        Assert.NotNull(store.Items[0].NoticeSentAt);
    }

    [Fact]
    public async Task Run_DoesNotSendNoticeBeyondSevenDays()
    {
        var store = new FakeStore([Expiration(Now.AddDays(10))]);
        var notifier = new FakeNotifier();
        var service = CreateService(store: store, notifier: notifier);

        var result = await service.RunAsync();

        Assert.Equal(0, result.NoticesSent);
        Assert.Empty(notifier.Notices);
        Assert.Null(store.Items[0].NoticeSentAt);
    }

    [Fact]
    public async Task Run_RemovesDueMembershipAndAudits()
    {
        var writer = new FakeWriter();
        var store = new FakeStore([Expiration(Now.AddHours(-1))]);
        var notifier = new FakeNotifier();
        var audit = new FakeAuditLog();
        var cache = new FakeCacheInvalidator();
        var service = CreateService(
            writer: writer,
            store: store,
            notifier: notifier,
            audit: audit,
            cache: cache);

        var result = await service.RunAsync();

        Assert.Equal(1, result.Removed);
        Assert.Equal(0, result.Failed);
        Assert.Contains("remove:APP-Test:amina.benali", writer.Calls);
        Assert.DoesNotContain("amina.benali", writer.Members("APP-Test"));
        Assert.Equal(MembershipExpirationStatus.Completed, store.Items[0].Status);
        Assert.NotNull(store.Items[0].CompletedAt);
        Assert.Equal(1, cache.Invalidations);
        Assert.Contains(audit.Drafts, draft => draft.Action == "Expiration d'adhésion" && draft.Result == "succès");
        Assert.Single(notifier.Notices);
        Assert.Equal(ExpirationNoticeKind.Removed, notifier.Notices[0].Kind);
    }

    [Fact]
    public async Task Run_FailedRemovalStaysScheduledAndNotifiesOnce()
    {
        var writer = new FakeWriter { FailOnMember = "amina.benali" };
        var store = new FakeStore([Expiration(Now.AddHours(-1))]);
        var notifier = new FakeNotifier();
        var audit = new FakeAuditLog();
        var service = CreateService(writer: writer, store: store, notifier: notifier, audit: audit);

        var first = await service.RunAsync();
        var second = await service.RunAsync();

        Assert.Equal(1, first.Failed);
        Assert.Equal(1, second.Failed);
        Assert.Equal(MembershipExpirationStatus.Scheduled, store.Items[0].Status);
        Assert.Equal("Échec simulé de l'annuaire.", store.Items[0].LastError);
        Assert.Single(notifier.Notices);
        Assert.Equal(ExpirationNoticeKind.RemovalFailed, notifier.Notices[0].Kind);
        Assert.Contains(audit.Drafts, draft => draft.Result == "refus");
    }

    [Fact]
    public async Task Run_AlreadyAbsentMembershipCompletesWithoutWriter()
    {
        var writer = new FakeWriter();
        var store = new FakeStore([Expiration(Now.AddHours(-1), member: "pascale.leclerc")]);
        var notifier = new FakeNotifier();
        var service = CreateService(writer: writer, store: store, notifier: notifier);

        var result = await service.RunAsync();

        Assert.Equal(1, result.Removed);
        Assert.Empty(writer.Calls);
        Assert.Equal(MembershipExpirationStatus.Completed, store.Items[0].Status);
        Assert.Single(notifier.Notices);
        Assert.Equal(ExpirationNoticeKind.Removed, notifier.Notices[0].Kind);
    }

    [Fact]
    public async Task Run_SkipsWhenWritesAreDisabled()
    {
        var writer = new FakeWriter();
        var store = new FakeStore([Expiration(Now.AddHours(-1))]);
        var service = CreateService(writer: writer, store: store, writesEnabled: false);

        var result = await service.RunAsync();

        Assert.False(result.Ran);
        Assert.Contains("désactivées", result.SkippedReason);
        Assert.Empty(writer.Calls);
        Assert.Equal(MembershipExpirationStatus.Scheduled, store.Items[0].Status);
    }

    [Fact]
    public async Task Cancel_ClosesExpirationAndKeepsMembership()
    {
        var writer = new FakeWriter();
        var store = new FakeStore([Expiration(Now.AddDays(2))]);
        var audit = new FakeAuditLog();
        var service = CreateService(writer: writer, store: store, audit: audit);

        var result = await service.CancelAsync("EXP-TEST", "Mandat prolongé.");
        var sweep = await service.RunAsync();

        Assert.True(result.Succeeded);
        var item = Assert.Single(store.Items);
        Assert.Equal(MembershipExpirationStatus.Cancelled, item.Status);
        Assert.Equal(Now, item.CancelledAt);
        Assert.Equal("Mandat prolongé.", item.CancellationReason);
        Assert.DoesNotContain("amina.benali", writer.Calls);
        Assert.Contains("amina.benali", writer.Members("APP-Test"));
        Assert.Equal(0, sweep.Removed);
        Assert.Contains(audit.Drafts, draft =>
            draft.Action == "Annulation d'expiration" && draft.Result == "succès");
    }

    [Fact]
    public async Task Cancel_RequiresOwnerActiveExpirationAndReason()
    {
        var completed = Expiration(Now.AddDays(2)) with
        {
            Status = MembershipExpirationStatus.Completed,
            CompletedAt = Now
        };
        var store = new FakeStore([Expiration(Now.AddDays(2)), completed with { Id = "EXP-AUTRE" }]);
        var service = CreateService(store: store);

        var approver = Owner with
        {
            Email = "approbateur@example.org",
            Roles = new HashSet<string> { AppRoles.Approver }
        };

        var noReason = await service.CancelAsync("EXP-TEST", "  ");
        var unknown = await service.CancelAsync("EXP-INCONNU", "Motif.");
        var closed = await service.CancelAsync("EXP-AUTRE", "Motif.");
        var denied = await CreateService(store: store, user: approver)
            .CancelAsync("EXP-TEST", "Motif.");

        Assert.False(noReason.Succeeded);
        Assert.Contains("motif", noReason.Message);
        Assert.False(unknown.Succeeded);
        Assert.Contains("introuvable", unknown.Message);
        Assert.False(closed.Succeeded);
        Assert.Contains("déjà clôturée", closed.Message);
        Assert.False(denied.Succeeded);
        Assert.Contains("propriétaire", denied.Message);
        Assert.Equal(MembershipExpirationStatus.Scheduled, store.Items[0].Status);
    }

    [Fact]
    public async Task Cancel_RejectsGroupOutsideScope()
    {
        var outside = Expiration(Now.AddDays(2)) with { GroupName = "APP-Autre" };
        var store = new FakeStore([outside]);
        var service = CreateService(store: store);

        var result = await service.CancelAsync("EXP-TEST", "Motif.");

        Assert.False(result.Succeeded);
        Assert.Contains("périmètre", result.Message);
        Assert.Equal(MembershipExpirationStatus.Scheduled, store.Items[0].Status);
    }

    [Fact]
    public async Task Extend_PostponesAndRearmsNotice()
    {
        var store = new FakeStore([Expiration(Now.AddDays(4)) with { NoticeSentAt = Now.AddDays(-1) }]);
        var audit = new FakeAuditLog();
        var service = CreateService(store: store, audit: audit);

        var result = await service.ExtendAsync(
            "EXP-TEST",
            Now.AddDays(20),
            "Projet reporté.");

        Assert.True(result.Succeeded);
        var item = Assert.Single(store.Items);
        Assert.Equal(Now.AddDays(20), item.EndsAt);
        Assert.Equal("Projet reporté.", item.Reason);
        Assert.Null(item.NoticeSentAt);
        Assert.Equal(MembershipExpirationStatus.Scheduled, item.Status);
        Assert.Contains(audit.Drafts, draft =>
            draft.Action == "Prolongation d'expiration" && draft.Result == "succès");
    }

    [Fact]
    public async Task Extend_RejectsPastEarlierDateAndMissingReason()
    {
        var store = new FakeStore([Expiration(Now.AddDays(4))]);
        var service = CreateService(store: store);

        var past = await service.ExtendAsync("EXP-TEST", Now.AddHours(-1), "Motif.");
        var earlier = await service.ExtendAsync("EXP-TEST", Now.AddDays(2), "Motif.");
        var noReason = await service.ExtendAsync("EXP-TEST", Now.AddDays(20), "");

        Assert.False(past.Succeeded);
        Assert.Contains("futur", past.Message);
        Assert.False(earlier.Succeeded);
        Assert.Contains("postérieure", earlier.Message);
        Assert.False(noReason.Succeeded);
        Assert.Contains("motif", noReason.Message);
        Assert.Equal(Now.AddDays(4), store.Items[0].EndsAt);
    }

    [Fact]
    public async Task Notifier_PersistsExpirationNoticeWithKind()
    {
        var store = new FakeNotificationStore();
        var service = new NotificationService(
            store,
            new FakeEmailSender(),
            Options.Create(new EmailOptions { Enabled = false }),
            new FakeProfileStore(),
            new FakeGroupReader(),
            new FakeCurrentUserAccessor(Owner),
            new FixedTimeProvider(),
            NullLogger<NotificationService>.Instance);

        await service.NotifyAsync(
            "sophie.gagnon@exemple.org",
            GroupSummary,
            "Thomas Bergeron",
            "thomas.bergeron",
            Now.AddDays(5),
            ExpirationNoticeKind.Approaching);

        var notification = Assert.Single(store.Items);
        Assert.Equal(NotificationKind.MembershipExpiring, notification.Kind);
        Assert.Equal("sophie.gagnon@exemple.org", notification.RecipientEmail);
        Assert.Contains("prend fin", notification.Body);
        Assert.Equal("disabled", notification.EmailState);
    }

    [Fact]
    public async Task Schedule_RejectsPastCurrentDefaultDatesAndMissingReason()
    {
        var store = new FakeStore();
        var audit = new FakeAuditLog();
        var service = CreateService(store: store, audit: audit);

        var past = await service.ScheduleAsync("APP-Test", "amina.benali", Now.AddMinutes(-1), "Motif valide");
        var exactNow = await service.ScheduleAsync("APP-Test", "amina.benali", Now, "Motif valide");
        var defaultDate = await service.ScheduleAsync("APP-Test", "amina.benali", default, "Motif valide");
        var emptyReason = await service.ScheduleAsync("APP-Test", "amina.benali", Now.AddDays(10), "");
        var whitespaceReason = await service.ScheduleAsync("APP-Test", "amina.benali", Now.AddDays(10), "   ");
        var missingGroup = await service.ScheduleAsync("", "amina.benali", Now.AddDays(10), "Motif valide");
        var missingMember = await service.ScheduleAsync("APP-Test", " ", Now.AddDays(10), "Motif valide");

        Assert.False(past.Succeeded);
        Assert.Contains("futur", past.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(exactNow.Succeeded);
        Assert.Contains("futur", exactNow.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(defaultDate.Succeeded);
        Assert.Contains("futur", defaultDate.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(emptyReason.Succeeded);
        Assert.Contains("motif", emptyReason.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(whitespaceReason.Succeeded);
        Assert.Contains("motif", whitespaceReason.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(missingGroup.Succeeded);
        Assert.False(missingMember.Succeeded);
        Assert.Empty(store.Items);
        Assert.Equal(7, audit.Drafts.Count);
        Assert.All(audit.Drafts, draft =>
        {
            Assert.Equal("Planification d'expiration", draft.Action);
            Assert.Equal("refus", draft.Result);
        });
    }

    [Theory]
    [InlineData(AppRoles.Requester, false)]
    [InlineData(AppRoles.Requester, true)]
    [InlineData(AppRoles.Approver, true)]
    [InlineData(AppRoles.Auditor, false)]
    [InlineData(AppRoles.Auditor, true)]
    public async Task NonOwnerRoles_AreStrictlyRefusedForScheduleExtendAndCancel(
        string role,
        bool groupInManagedScope)
    {
        var user = new CurrentUserContext(
            $"{role.ToLowerInvariant()}@exemple.org",
            $"Utilisateur {role}",
            "UR",
            new HashSet<string> { role },
            groupInManagedScope ? new HashSet<string> { "APP-Test" } : new HashSet<string>());
        var existing = Expiration(Now.AddDays(5));
        var store = new FakeStore([existing]);
        var audit = new FakeAuditLog();
        var service = CreateService(store: store, audit: audit, user: user);

        var schedule = await service.ScheduleAsync("APP-Test", "amina.benali", Now.AddDays(30), "Motif.");
        var extend = await service.ExtendAsync("EXP-TEST", Now.AddDays(20), "Motif.");
        var cancel = await service.CancelAsync("EXP-TEST", "Motif.");

        Assert.False(schedule.Succeeded);
        Assert.False(extend.Succeeded);
        Assert.False(cancel.Succeeded);
        var preserved = Assert.Single(store.Items);
        Assert.Equal(MembershipExpirationStatus.Scheduled, preserved.Status);
        Assert.Equal(Now.AddDays(5), preserved.EndsAt);
        Assert.Equal(3, audit.Drafts.Count);
        Assert.All(audit.Drafts, draft => Assert.Equal("refus", draft.Result));
        Assert.Equal("Planification d'expiration", audit.Drafts[0].Action);
        Assert.Equal("Prolongation d'expiration", audit.Drafts[1].Action);
        Assert.Equal("Annulation d'expiration", audit.Drafts[2].Action);
    }

    [Fact]
    public async Task ScheduleExtendCancel_RejectOwnerWhenManagedByDiffers()
    {
        var otherOwner = new CurrentUserContext(
            "autre.proprietaire@exemple.org",
            "Autre Propriétaire",
            "AP",
            new HashSet<string> { AppRoles.Owner },
            new HashSet<string> { "APP-Test" });
        var store = new FakeStore([Expiration(Now.AddDays(5))]);
        var service = CreateService(store: store, user: otherOwner);

        var schedule = await service.ScheduleAsync("APP-Test", "amina.benali", Now.AddDays(30), "Motif.");
        var extend = await service.ExtendAsync("EXP-TEST", Now.AddDays(20), "Motif.");
        var cancel = await service.CancelAsync("EXP-TEST", "Motif.");

        Assert.False(schedule.Succeeded);
        Assert.Contains("propriétaire", schedule.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(extend.Succeeded);
        Assert.Contains("propriétaire", extend.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(cancel.Succeeded);
        Assert.Contains("propriétaire", cancel.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(MembershipExpirationStatus.Scheduled, store.Items[0].Status);
    }

    [Fact]
    public async Task Run_SendsNoticeAtExactSevenDayBoundaryAndSkipsJustBeyond()
    {
        var exactSevenDays = Expiration(Now.AddDays(7)) with { Id = "EXP-J7" };
        var justBeyond = Expiration(Now.AddDays(7).AddMinutes(1), member: "pascale.leclerc") with { Id = "EXP-J7PLUS" };
        var store = new FakeStore([exactSevenDays, justBeyond]);
        var notifier = new FakeNotifier();
        var service = CreateService(store: store, notifier: notifier);

        var result = await service.RunAsync();

        Assert.Equal(1, result.NoticesSent);
        var notice = Assert.Single(notifier.Notices);
        Assert.Equal(ExpirationNoticeKind.Approaching, notice.Kind);
        Assert.Equal("amina.benali", notice.MemberIdentity);
        Assert.NotNull(store.Items.Single(item => item.Id == "EXP-J7").NoticeSentAt);
        Assert.Null(store.Items.Single(item => item.Id == "EXP-J7PLUS").NoticeSentAt);
    }

    [Fact]
    public async Task Run_WhenApproachingNotificationFails_DoesNotMarkNoticeSentAndRetries()
    {
        var store = new FakeStore([Expiration(Now.AddDays(5))]);
        var notifier = new FakeNotifier { ThrowOnApproaching = true };
        var service = CreateService(store: store, notifier: notifier);

        var first = await service.RunAsync();

        Assert.Equal(0, first.NoticesSent);
        Assert.Null(store.Items[0].NoticeSentAt);
        Assert.NotNull(store.Items[0].LastError);
        Assert.Empty(notifier.Notices);

        notifier.ThrowOnApproaching = false;
        var second = await service.RunAsync();

        Assert.Equal(1, second.NoticesSent);
        Assert.NotNull(store.Items[0].NoticeSentAt);
        Assert.Null(store.Items[0].LastError);
        Assert.Single(notifier.Notices);
    }

    [Fact]
    public async Task Extend_RearmsSevenDayNoticeAndTriggersNewNoticeBeforeNewDeadline()
    {
        var clock = new MutableTimeProvider(Now);
        var writer = new FakeWriter();
        var store = new FakeStore();
        var notifier = new FakeNotifier();
        var audit = new FakeAuditLog();
        var service = CreateService(
            writer: writer,
            store: store,
            notifier: notifier,
            audit: audit,
            clock: clock);

        // 1. Planification à J+5
        var scheduled = await service.ScheduleAsync("APP-Test", "amina.benali", Now.AddDays(5), "Mandat initial");
        Assert.True(scheduled.Succeeded);
        var id = Assert.Single(store.Items).Id;

        // 2. Premier balayage à J0 : préavis envoyé (dans la fenêtre de 7 jours)
        var firstSweep = await service.RunAsync();
        Assert.Equal(1, firstSweep.NoticesSent);
        Assert.NotNull(store.Items[0].NoticeSentAt);

        // 3. Prolongation à J+20 : préavis réarmé (NoticeSentAt == null)
        var extended = await service.ExtendAsync(id, Now.AddDays(20), "Mandat prolongé de 15 jours");
        Assert.True(extended.Succeeded);
        Assert.Null(store.Items[0].NoticeSentAt);

        // 4. Balayage immédiat à J0 : au-delà de 7 jours → aucun préavis
        var secondSweep = await service.RunAsync();
        Assert.Equal(0, secondSweep.NoticesSent);
        Assert.Null(store.Items[0].NoticeSentAt);

        // 5. Avance horloge à J+14 (J-6 avant nouvelle échéance) : nouveau préavis envoyé !
        clock.Advance(TimeSpan.FromDays(14));
        var thirdSweep = await service.RunAsync();
        Assert.Equal(1, thirdSweep.NoticesSent);
        Assert.Equal(Now.AddDays(14), store.Items[0].NoticeSentAt);
        Assert.Equal(2, notifier.Notices.Count(n => n.Kind == ExpirationNoticeKind.Approaching));

        // 6. Avance horloge au-delà de J+20 : retrait AD exécuté et échéance clôturée
        clock.Advance(TimeSpan.FromDays(7));
        var finalSweep = await service.RunAsync();
        Assert.Equal(1, finalSweep.Removed);
        Assert.Equal(MembershipExpirationStatus.Completed, store.Items[0].Status);
        Assert.DoesNotContain("amina.benali", writer.Members("APP-Test"));
    }

    [Fact]
    public async Task Extend_RejectsSameDateAndClosedExpirations()
    {
        var active = Expiration(Now.AddDays(5)) with { Id = "EXP-ACTIF" };
        var completed = Expiration(Now.AddDays(5)) with
        {
            Id = "EXP-TERMINE",
            Status = MembershipExpirationStatus.Completed,
            CompletedAt = Now
        };
        var cancelled = Expiration(Now.AddDays(5)) with
        {
            Id = "EXP-ANNULE",
            Status = MembershipExpirationStatus.Cancelled,
            CancelledAt = Now,
            CancellationReason = "Annulé."
        };
        var store = new FakeStore([active, completed, cancelled]);
        var service = CreateService(store: store);

        var sameDate = await service.ExtendAsync("EXP-ACTIF", Now.AddDays(5), "Même date.");
        var onCompleted = await service.ExtendAsync("EXP-TERMINE", Now.AddDays(30), "Déjà terminé.");
        var onCancelled = await service.ExtendAsync("EXP-ANNULE", Now.AddDays(30), "Déjà annulé.");

        Assert.False(sameDate.Succeeded);
        Assert.Contains("postérieure", sameDate.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(onCompleted.Succeeded);
        Assert.Contains("clôturée", onCompleted.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(onCancelled.Succeeded);
        Assert.Contains("clôturée", onCancelled.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Cancel_PreservesMembershipAfterDeadlinePassesAndRejectsDoubleCancel()
    {
        var clock = new MutableTimeProvider(Now);
        var writer = new FakeWriter();
        var store = new FakeStore([Expiration(Now.AddDays(2))]);
        var service = CreateService(writer: writer, store: store, clock: clock);

        var cancelled = await service.CancelAsync("EXP-TEST", "Besoin permanent validé.");
        Assert.True(cancelled.Succeeded);

        var secondCancel = await service.CancelAsync("EXP-TEST", "Nouvelle tentative.");
        Assert.False(secondCancel.Succeeded);
        Assert.Contains("clôturée", secondCancel.Message, StringComparison.OrdinalIgnoreCase);

        // Avance l'horloge bien après la date d'échéance initiale
        clock.Advance(TimeSpan.FromDays(10));
        var sweep = await service.RunAsync();

        Assert.Equal(0, sweep.Removed);
        Assert.Equal(0, sweep.NoticesSent);
        Assert.Empty(writer.Calls);
        Assert.Contains("amina.benali", writer.Members("APP-Test"));
    }

    [Fact]
    public async Task SqliteIntegration_ScheduleNoticeExtendCancel_PersistsStateAndValidAuditChain()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"guichet-exp-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var dbPath = Path.Combine(tempDir, "guichet.db");
            var database = new SqliteDatabase(dbPath);
            database.Initialize();
            var clock = new MutableTimeProvider(Now);
            var directoryStore = new DemoDirectoryStore(clock);
            var groupName = "APP-Portail-Web-Éditeurs";
            var owner = new CurrentUserContext(
                "sophie.gagnon@exemple.org",
                "Sophie Gagnon",
                "SG",
                new HashSet<string> { AppRoles.Owner },
                new HashSet<string> { groupName });

            var cache = new CachedDirectoryGroupReader(
                new DemoDirectoryGroupReader(directoryStore),
                clock,
                TimeSpan.FromMinutes(5));
            var accessor = new FakeCurrentUserAccessor(owner);
            var groups = new DirectoryGroupService(cache, accessor, clock);
            var sqliteStore = new SqliteMembershipExpirationStore(database);
            var sqliteAudit = new SqliteAuditLog(database, clock);
            var notifier = new FakeNotifier();

            var service = new MembershipExpirationService(
                groups,
                cache,
                new DemoDirectoryMembershipWriter(directoryStore),
                sqliteStore,
                notifier,
                sqliteAudit,
                new FakeProfileStore(),
                accessor,
                cache,
                new ExpirationRunGate(),
                Options.Create(new ExpirationOptions { Enabled = true, NoticeDays = 7 }),
                Options.Create(new DirectoryOptions { Mode = DirectoryMode.Demo, WritesEnabled = true }),
                clock,
                NullLogger<MembershipExpirationService>.Instance);

            var scheduled = await service.ScheduleAsync(groupName, "thomas.bergeron", Now.AddDays(5), "Stage été");
            Assert.True(scheduled.Succeeded, scheduled.Message);
            var active = await sqliteStore.FindActiveAsync(groupName, "thomas.bergeron");
            Assert.NotNull(active);

            var sweepNotice = await service.RunAsync();
            Assert.Equal(1, sweepNotice.NoticesSent);
            Assert.NotNull((await sqliteStore.FindAsync(active.Id))!.NoticeSentAt);

            var extended = await service.ExtendAsync(active.Id, Now.AddDays(25), "Stage prolongé");
            Assert.True(extended.Succeeded, extended.Message);
            var afterExtend = await sqliteStore.FindAsync(active.Id);
            Assert.NotNull(afterExtend);
            Assert.Null(afterExtend.NoticeSentAt);
            Assert.Equal(Now.AddDays(25), afterExtend.EndsAt);

            var cancelled = await service.CancelAsync(active.Id, "Embauche permanente");
            Assert.True(cancelled.Succeeded, cancelled.Message);

            // Rouvre SQLite et vérifie la persistance + intégrité de la chaîne d'audit + adhésion AD intacte
            var reopenedStore = new SqliteMembershipExpirationStore(new SqliteDatabase(dbPath));
            var reloaded = await reopenedStore.FindAsync(active.Id);
            Assert.NotNull(reloaded);
            Assert.Equal(MembershipExpirationStatus.Cancelled, reloaded.Status);
            Assert.Equal("Embauche permanente", reloaded.CancellationReason);
            Assert.Equal(Now, reloaded.CancelledAt);
            Assert.Null(await reopenedStore.FindActiveAsync(groupName, "thomas.bergeron"));
            Assert.Contains(
                directoryStore.GetGroup(groupName)!.Members,
                m => m.AccountName == "thomas.bergeron");

            var reopenedAudit = new SqliteAuditLog(new SqliteDatabase(dbPath), clock);
            var entries = await reopenedAudit.SnapshotAsync();
            Assert.Equal(3, entries.Count);
            Assert.Equal("Planification d'expiration", entries[0].Action);
            Assert.Equal("Prolongation d'expiration", entries[1].Action);
            Assert.Equal("Annulation d'expiration", entries[2].Action);
            Assert.True(reopenedAudit.VerifyChain());

            // Vérifie aussi que les refus (double annulation / prolongation sur échéance clôturée) sont audités en SQLite
            var refusedExtend = await service.ExtendAsync(active.Id, Now.AddDays(40), "Tentative sur clôturée");
            var refusedCancel = await service.CancelAsync(active.Id, "Double annulation");
            Assert.False(refusedExtend.Succeeded);
            Assert.False(refusedCancel.Succeeded);

            var entriesAfterRefusal = await reopenedAudit.SnapshotAsync();
            Assert.Equal(5, entriesAfterRefusal.Count);
            Assert.Equal("refus", entriesAfterRefusal[3].Result);
            Assert.Equal("Prolongation d'expiration", entriesAfterRefusal[3].Action);
            Assert.Equal("refus", entriesAfterRefusal[4].Result);
            Assert.Equal("Annulation d'expiration", entriesAfterRefusal[4].Action);
            Assert.True(reopenedAudit.VerifyChain());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ScheduleAndExtend_UseConfiguredDisplayTimeZoneRegardlessOfOsLocalTime()
    {
        var parisClock = new DisplayClock("Europe/Paris");
        var torontoClock = new DisplayClock("America/Toronto");

        // 2026-11-15 17:30 à Paris (CET = UTC+1) -> 16:30 UTC -> 11:30 à Toronto (EST = UTC-5)
        var parisInput = new DateTime(2026, 11, 15, 17, 30, 0, DateTimeKind.Unspecified);
        var endsAt = parisClock.FromDisplayLocal(parisInput);
        Assert.Equal(TimeSpan.FromHours(1), endsAt.Offset);
        Assert.Equal(new DateTimeOffset(2026, 11, 15, 16, 30, 0, TimeSpan.Zero), endsAt.ToUniversalTime());

        var store = new FakeStore();
        var parisService = CreateService(store: store, displayTimeZone: parisClock);
        var torontoService = CreateService(store: store, displayTimeZone: torontoClock);

        var scheduled = await parisService.ScheduleAsync("APP-Test", "amina.benali", endsAt, "Mandat Paris");
        Assert.True(scheduled.Succeeded, scheduled.Message);
        Assert.Contains("15 novembre 2026 à 17 h 30", scheduled.Message);

        // Prolongation au 2026-12-01 16:30 UTC -> 11 h 30 à Toronto (EST = UTC-5)
        var newEndsAtUtc = new DateTimeOffset(2026, 12, 1, 16, 30, 0, TimeSpan.Zero);
        var extended = await torontoService.ExtendAsync(store.Items[0].Id, newEndsAtUtc, "Prolongation Toronto");
        Assert.True(extended.Succeeded, extended.Message);
        Assert.Contains("1 décembre 2026 à 11 h 30", extended.Message);
    }

    private static MembershipExpiration Expiration(
        DateTimeOffset endsAt,
        string member = "amina.benali") => new(
        "EXP-TEST",
        "APP-Test",
        member,
        member == "amina.benali" ? "Amina Benali" : "Pascale Leclerc",
        endsAt,
        "Fin du mandat.",
        MembershipExpirationStatus.Scheduled,
        Now.AddDays(-20),
        null,
        null,
        null);

    private static MembershipExpirationService CreateService(
        FakeWriter? writer = null,
        FakeStore? store = null,
        FakeNotifier? notifier = null,
        FakeAuditLog? audit = null,
        FakeCacheInvalidator? cache = null,
        CurrentUserContext? user = null,
        bool writesEnabled = true,
        int noticeDays = 7,
        TimeProvider? clock = null,
        IDisplayTimeZoneProvider? displayTimeZone = null)
    {
        var accessor = new FakeCurrentUserAccessor(user ?? Owner);
        var effectiveClock = clock ?? new FixedTimeProvider();
        var reader = new FakeGroupReader();
        var groups = new DirectoryGroupService(reader, accessor, effectiveClock);

        return new MembershipExpirationService(
            groups,
            reader,
            writer ?? new FakeWriter(),
            store ?? new FakeStore(),
            notifier ?? new FakeNotifier(),
            audit ?? new FakeAuditLog(),
            new FakeProfileStore(),
            accessor,
            cache ?? new FakeCacheInvalidator(),
            new ExpirationRunGate(),
            Options.Create(new ExpirationOptions { Enabled = true, NoticeDays = noticeDays }),
            Options.Create(new DirectoryOptions { WritesEnabled = writesEnabled }),
            effectiveClock,
            NullLogger<MembershipExpirationService>.Instance,
            displayTimeZone);
    }

    private static readonly DirectoryGroupSummary GroupSummary = new(
        "APP-Test",
        "CN=APP-Test,OU=Groupes,DC=test",
        "Groupe de test",
        "OU=Groupes,DC=test",
        "Sophie Gagnon",
        "sophie.gagnon",
        2,
        Now);

    private sealed class FakeGroupReader : IDirectoryGroupReader
    {
        private static readonly DirectoryMember[] Members =
        [
            new("Amina Benali", "amina.benali", "amina.benali@exemple.org", "CN=Amina Benali,OU=Users,DC=test", true),
            new("Sophie Gagnon", "sophie.gagnon", "sophie.gagnon@exemple.org", "CN=Sophie Gagnon,OU=Users,DC=test", true)
        ];

        private static DirectoryGroupSummary Summary => GroupSummary with { MemberCount = Members.Length };

        public Task<DirectorySnapshot> ReadGroupsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DirectorySnapshot([Summary], Now));

        public Task<DirectoryGroupDetails?> ReadGroupAsync(
            string name,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<DirectoryGroupDetails?>(
                name.Equals(Summary.Name, StringComparison.OrdinalIgnoreCase)
                    ? new DirectoryGroupDetails(Summary, Members, Now)
                    : null);

        public Task<IReadOnlySet<string>> GetManagedGroupsAsync(
            string accountName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    }

    private sealed class FakeWriter : IDirectoryMembershipWriter
    {
        private readonly Dictionary<string, List<string>> _members =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["APP-Test"] = ["amina.benali", "sophie.gagnon"]
            };

        public string? FailOnMember { get; init; }

        public List<string> Calls { get; } = [];

        public IReadOnlyList<string> Members(string group) =>
            _members.GetValueOrDefault(group) ?? [];

        public Task<MembershipWriteResult> AddMemberAsync(
            string groupName,
            string memberIdentity,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Mutate(groupName, memberIdentity, add: true));

        public Task<MembershipWriteResult> RemoveMemberAsync(
            string groupName,
            string memberIdentity,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Mutate(groupName, memberIdentity, add: false));

        private MembershipWriteResult Mutate(string groupName, string memberIdentity, bool add)
        {
            Calls.Add($"{(add ? "add" : "remove")}:{groupName}:{memberIdentity}");

            if (memberIdentity.Equals(FailOnMember, StringComparison.OrdinalIgnoreCase))
            {
                return MembershipWriteResult.Failure("Échec simulé de l'annuaire.");
            }

            var members = _members[groupName];

            if (add)
            {
                members.Add(memberIdentity);
                return new MembershipWriteResult(true, "Ajout simulé.");
            }

            if (!members.Remove(memberIdentity))
            {
                return MembershipWriteResult.Failure("Ce compte n'est pas membre du groupe.");
            }

            return new MembershipWriteResult(
                true,
                "Retrait simulé.",
                "CN=APP-Test,OU=Groupes,DC=test",
                $"CN={memberIdentity},OU=Users,DC=test",
                memberIdentity);
        }
    }

    private sealed class FakeStore(IEnumerable<MembershipExpiration>? seed)
        : IMembershipExpirationStore
    {
        public FakeStore() : this(null)
        {
        }

        public List<MembershipExpiration> Items { get; } = seed?.ToList() ?? [];

        public Task<IReadOnlyList<MembershipExpiration>> ListAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MembershipExpiration>>(Items.ToArray());

        public Task<MembershipExpiration?> FindAsync(
            string id,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.FirstOrDefault(item => item.Id == id));

        public Task<MembershipExpiration?> FindActiveAsync(
            string groupName,
            string memberIdentity,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.FirstOrDefault(item =>
                item.IsActive
                && item.GroupName.Equals(groupName, StringComparison.OrdinalIgnoreCase)
                && item.MemberIdentity.Equals(memberIdentity, StringComparison.OrdinalIgnoreCase)));

        public Task SaveAsync(
            MembershipExpiration expiration,
            CancellationToken cancellationToken = default)
        {
            Items.RemoveAll(item => item.Id == expiration.Id);
            Items.Add(expiration);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeNotifier : IMembershipExpirationNotifier
    {
        public bool ThrowOnApproaching { get; set; }

        public List<Notice> Notices { get; } = [];

        public Task NotifyAsync(
            string recipientEmail,
            DirectoryGroupSummary group,
            string memberDisplayName,
            string memberIdentity,
            DateTimeOffset endsAt,
            ExpirationNoticeKind kind,
            string? detail = null,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnApproaching && kind == ExpirationNoticeKind.Approaching)
            {
                throw new InvalidOperationException("SMTP indisponible.");
            }

            Notices.Add(new Notice(recipientEmail, kind, memberIdentity, endsAt, detail));
            return Task.CompletedTask;
        }
    }

    private sealed record Notice(
        string Recipient,
        ExpirationNoticeKind Kind,
        string MemberIdentity,
        DateTimeOffset EndsAt,
        string? Detail);

    private sealed class FakeProfileStore : IUserProfileStore
    {
        private static readonly UserProfile Sophie = new(
            "sophie.gagnon@exemple.org",
            "Sophie Gagnon",
            "SG",
            new HashSet<string> { AppRoles.Owner },
            new HashSet<string> { "APP-Test" });

        public Task<UserProfile?> FindAsync(
            string identity,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<UserProfile?>(
                identity.Contains("sophie.gagnon", StringComparison.OrdinalIgnoreCase)
                    ? Sophie
                    : null);

        public Task<IReadOnlyList<UserProfile>> ListAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UserProfile>>([Sophie]);
    }

    private sealed class FakeAuditLog : IAuditLog
    {
        public List<AuditDraft> Drafts { get; } = [];

        public Task<AuditEntry> AppendAsync(
            AuditDraft draft,
            CancellationToken cancellationToken = default)
        {
            Drafts.Add(draft);
            return Task.FromResult(new AuditEntry(
                Guid.NewGuid().ToString("N"),
                Now,
                draft.Actor,
                draft.Action,
                draft.GroupName,
                draft.GroupDistinguishedName,
                draft.Target,
                draft.TargetDistinguishedName,
                draft.Before,
                draft.After,
                draft.Reason,
                draft.Result,
                draft.Detail,
                "precedent",
                "hash"));
        }

        public Task<IReadOnlyList<AuditEntry>> SnapshotAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AuditEntry>>([]);

        public Task<IReadOnlyList<AuditEntry>> QueryAsync(
            AuditFilter filter,
            int limit = 500,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AuditEntry>>([]);

        public Task<AuditPage> QueryPageAsync(
            AuditFilter filter,
            int page,
            int pageSize,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new AuditPage([], 0, 0, 0, 1, pageSize));

        public bool VerifyChain() => true;
    }

    private sealed class FakeCacheInvalidator : IDirectoryCacheInvalidator
    {
        public int Invalidations { get; private set; }

        public void Invalidate() => Invalidations++;
    }

    private sealed class FakeCurrentUserAccessor(CurrentUserContext user) : ICurrentUserAccessor
    {
        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentUserContext?>(user);
    }

    private sealed class FakeNotificationStore : INotificationStore
    {
        public List<AccessNotification> Items { get; } = [];

        public Task<bool> AddAsync(
            AccessNotification notification,
            CancellationToken cancellationToken = default)
        {
            Items.Add(notification);
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<AccessNotification>> ListForAsync(
            string recipientEmail,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AccessNotification>>(
                Items.Where(item => item.RecipientEmail == recipientEmail).ToArray());

        public Task<IReadOnlyList<AccessNotification>> ListDueEmailAsync(
            DateTimeOffset now,
            int limit,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AccessNotification>>([]);

        public Task<int> CountUnreadAsync(
            string recipientEmail,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Items.Count(item =>
                item.RecipientEmail == recipientEmail && item.ReadAt is null));

        public Task MarkReadAsync(
            string id,
            string recipientEmail,
            DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task MarkAllReadAsync(
            string recipientEmail,
            DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task UpdateEmailAsync(
            string id,
            string state,
            string? error,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task MarkEmailAttemptAsync(
            string id,
            string state,
            string? error,
            DateTimeOffset? nextAttemptAt,
            DateTimeOffset? sentAt,
            int attempts,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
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

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _current = initial;

        public override DateTimeOffset GetUtcNow() => _current;

        public void Advance(TimeSpan delta) => _current = _current.Add(delta);
    }
}
