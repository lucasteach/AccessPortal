using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Directory;
using Guichet.Acces.Infrastructure.Persistence;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class MembershipServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 21, 12, 0, 0, TimeSpan.Zero);
    private const string Group = "APP-Portail-Web-Éditeurs";

    [Fact]
    public async Task OwnerAdd_UpdatesDirectory_InvalidatesCache_AndAudits()
    {
        var harness = Create(Owner());
        await harness.Cache.ReadGroupAsync(Group);

        var result = await harness.Service.AddAsync(Group, "pascale.leclerc", "Besoin de publier le portail");

        Assert.True(result.Succeeded, result.Message);
        var details = await harness.Cache.ReadGroupAsync(Group);
        Assert.NotNull(details);
        Assert.Contains(details.Members, member => member.AccountName == "pascale.leclerc");
        Assert.Equal(6, details.Group.MemberCount);

        var entry = Assert.Single(await harness.Audit.SnapshotAsync());
        Assert.Equal("sophie.gagnon@exemple.org", entry.Actor);
        Assert.Equal("Ajout d'adhésion", entry.Action);
        Assert.Equal("succès", entry.Result);
        Assert.Equal("absent", entry.Before);
        Assert.Equal("membre", entry.After);
        Assert.Equal("Besoin de publier le portail", entry.Reason);
        Assert.True(harness.Audit.VerifyChain());
    }

    [Fact]
    public async Task Remove_KnownMember_UpdatesDirectoryAndAudits()
    {
        var harness = Create(Owner());

        var result = await harness.Service.RemoveAsync(Group, "thomas.bergeron", "Fin du mandat");

        Assert.True(result.Succeeded, result.Message);
        var details = await harness.Cache.ReadGroupAsync(Group);
        Assert.NotNull(details);
        Assert.DoesNotContain(details.Members, member => member.AccountName == "thomas.bergeron");
        Assert.Equal(4, details.Group.MemberCount);

        var entry = Assert.Single(await harness.Audit.SnapshotAsync());
        Assert.Equal("Retrait d'adhésion", entry.Action);
        Assert.Equal("membre", entry.Before);
        Assert.Equal("absent", entry.After);
        Assert.Equal("succès", entry.Result);
    }

    [Fact]
    public async Task OwnerAdd_WithoutReason_IsRefusedAndAudited()
    {
        var harness = Create(Owner());

        var result = await harness.Service.AddAsync(Group, "pascale.leclerc", "  ");

        Assert.False(result.Succeeded);
        Assert.Contains("motif", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            harness.Store.GetGroup(Group)!.Members,
            member => member.AccountName == "pascale.leclerc");

        var entry = Assert.Single(await harness.Audit.SnapshotAsync());
        Assert.Equal("refus", entry.Result);
        Assert.True(harness.Audit.VerifyChain());
    }

    [Fact]
    public async Task Add_WhenOwnerDoesNotMatchManagedBy_IsRefused()
    {
        var harness = Create(new CurrentUserContext(
            "autre.proprietaire@exemple.org",
            "Autre Propriétaire",
            "AP",
            new HashSet<string> { AppRoles.Owner },
            new HashSet<string> { Group }));

        var result = await harness.Service.AddAsync(Group, "pascale.leclerc", "Demande de l'équipe");

        Assert.False(result.Succeeded);
        Assert.Contains("propriétaire", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(await harness.Audit.SnapshotAsync());
    }

    [Fact]
    public async Task OwnerCannotAddSelf()
    {
        var harness = Create(Owner());

        var result = await harness.Service.AddAsync(Group, "sophie.gagnon@exemple.org", "Auto-ajout");

        Assert.False(result.Succeeded);
        Assert.Contains("lui-même", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(await harness.Audit.SnapshotAsync());
    }

    [Fact]
    public async Task OwnerCannotAddSelfByDistinguishedName()
    {
        var harness = Create(Owner());

        var result = await harness.Service.AddAsync(
            Group,
            "CN=Sophie Gagnon,OU=Utilisateurs,DC=exemple,DC=local",
            "Auto-ajout par DN");

        Assert.False(result.Succeeded);
        Assert.Contains("lui-même", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WritesDisabled_IsRefusedWithoutChangingDirectory()
    {
        var harness = Create(Owner(), writesEnabled: false);

        var result = await harness.Service.AddAsync(Group, "pascale.leclerc", "Test");

        Assert.False(result.Succeeded);
        Assert.Contains("désactivées", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(5, harness.Store.GetGroup(Group)!.Group.MemberCount);
        Assert.Single(await harness.Audit.SnapshotAsync());
    }

    [Fact]
    public async Task AuditChain_LinksEntriesAndVerifies()
    {
        var harness = Create(Owner());

        await harness.Service.AddAsync(Group, "pascale.leclerc", "Ajout temporaire");
        await harness.Service.RemoveAsync(Group, "pascale.leclerc", "Retrait temporaire");

        var entries = await harness.Audit.SnapshotAsync();
        Assert.Equal(2, entries.Count);
        Assert.Equal(entries[0].Hash, entries[1].PreviousHash);
        Assert.True(harness.Audit.VerifyChain());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task OwnerRemove_WithoutReason_IsRefusedAndAudited(string reason)
    {
        var harness = Create(Owner());

        var result = await harness.Service.RemoveAsync(Group, "thomas.bergeron", reason);

        Assert.False(result.Succeeded);
        Assert.Contains("motif", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            harness.Store.GetGroup(Group)!.Members,
            member => member.AccountName == "thomas.bergeron");

        var entry = Assert.Single(await harness.Audit.SnapshotAsync());
        Assert.Equal("Retrait d'adhésion", entry.Action);
        Assert.Equal("refus", entry.Result);
        Assert.Equal("membre", entry.Before);
        Assert.Equal("membre", entry.After);
        Assert.True(harness.Audit.VerifyChain());
    }

    [Fact]
    public async Task AddAndRemove_GroupOutsideManagedGroups_IsRefusedAndAudited()
    {
        var ownerWithoutScope = new CurrentUserContext(
            "sophie.gagnon@exemple.org",
            "Sophie Gagnon",
            "SG",
            new HashSet<string> { AppRoles.Owner },
            new HashSet<string>());
        var harness = Create(ownerWithoutScope);

        var addResult = await harness.Service.AddAsync(Group, "pascale.leclerc", "Ajout hors périmètre");
        var removeResult = await harness.Service.RemoveAsync(Group, "thomas.bergeron", "Retrait hors périmètre");

        Assert.False(addResult.Succeeded);
        Assert.Contains("périmètre", addResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(removeResult.Succeeded);
        Assert.Contains("périmètre", removeResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(5, harness.Store.GetGroup(Group)!.Group.MemberCount);

        var entries = await harness.Audit.SnapshotAsync();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry => Assert.Equal("refus", entry.Result));
        Assert.True(harness.Audit.VerifyChain());
    }

    [Fact]
    public async Task Remove_WhenOwnerDoesNotMatchManagedBy_IsRefusedAndAudited()
    {
        var otherOwner = new CurrentUserContext(
            "autre.proprietaire@exemple.org",
            "Autre Propriétaire",
            "AP",
            new HashSet<string> { AppRoles.Owner },
            new HashSet<string> { Group });
        var harness = Create(otherOwner);

        var result = await harness.Service.RemoveAsync(Group, "thomas.bergeron", "Tentative de retrait");

        Assert.False(result.Succeeded);
        Assert.Contains("propriétaire", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            harness.Store.GetGroup(Group)!.Members,
            member => member.AccountName == "thomas.bergeron");
        var entry = Assert.Single(await harness.Audit.SnapshotAsync());
        Assert.Equal("refus", entry.Result);
    }

    [Theory]
    [InlineData(AppRoles.Requester, false)]
    [InlineData(AppRoles.Requester, true)]
    [InlineData(AppRoles.Approver, true)]
    [InlineData(AppRoles.Auditor, false)]
    [InlineData(AppRoles.Auditor, true)]
    public async Task NonOwnerRoles_AreStrictlyRefusedForAddAndRemove(string role, bool groupInManagedScope)
    {
        var managedGroups = groupInManagedScope
            ? new HashSet<string> { Group }
            : new HashSet<string>();
        var user = new CurrentUserContext(
            $"{role.ToLowerInvariant()}@exemple.org",
            $"Utilisateur {role}",
            "UR",
            new HashSet<string> { role },
            managedGroups);
        var harness = Create(user);

        var addResult = await harness.Service.AddAsync(Group, "pascale.leclerc", "Tentative non autorisée");
        var removeResult = await harness.Service.RemoveAsync(Group, "thomas.bergeron", "Tentative non autorisée");

        Assert.False(addResult.Succeeded);
        Assert.False(removeResult.Succeeded);
        Assert.DoesNotContain(
            harness.Store.GetGroup(Group)!.Members,
            member => member.AccountName == "pascale.leclerc");
        Assert.Contains(
            harness.Store.GetGroup(Group)!.Members,
            member => member.AccountName == "thomas.bergeron");

        var entries = await harness.Audit.SnapshotAsync();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry => Assert.Equal("refus", entry.Result));
        Assert.True(harness.Audit.VerifyChain());
    }

    [Fact]
    public async Task UnauthenticatedUser_IsRefusedAndAuditedAsAnonymous()
    {
        var harness = Create(user: null);

        var addResult = await harness.Service.AddAsync(Group, "pascale.leclerc", "Sans session");
        var removeResult = await harness.Service.RemoveAsync(Group, "thomas.bergeron", "Sans session");

        Assert.False(addResult.Succeeded);
        Assert.Contains("Authentification", addResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(removeResult.Succeeded);
        var entries = await harness.Audit.SnapshotAsync();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry =>
        {
            Assert.Equal("anonyme", entry.Actor);
            Assert.Equal("refus", entry.Result);
        });
    }

    [Fact]
    public async Task EmptyGroupOrMember_IsRefusedAndAudited()
    {
        var harness = Create(Owner());

        var noGroup = await harness.Service.AddAsync("  ", "pascale.leclerc", "Motif valide");
        var noMember = await harness.Service.RemoveAsync(Group, "", "Motif valide");

        Assert.False(noGroup.Succeeded);
        Assert.False(noMember.Succeeded);
        Assert.Contains("requis", noGroup.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("requis", noMember.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, (await harness.Audit.SnapshotAsync()).Count);
    }

    [Fact]
    public async Task OwnerAddAndRemove_PersistsToSqliteAuditLogWithValidChain()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"guichet-membership-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var dbPath = Path.Combine(tempDir, "guichet.db");
            var database = new SqliteDatabase(dbPath);
            database.Initialize();
            var clock = new FixedTimeProvider(Now);
            var store = new DemoDirectoryStore(clock);
            var cache = new CachedDirectoryGroupReader(
                new DemoDirectoryGroupReader(store),
                clock,
                TimeSpan.FromMinutes(5));
            var accessor = new FakeCurrentUserAccessor(Owner());
            var groups = new DirectoryGroupService(cache, accessor, clock);
            var audit = new SqliteAuditLog(database, clock);
            var options = Options.Create(new DirectoryOptions
            {
                Mode = DirectoryMode.Demo,
                WritesEnabled = true
            });

            var service = new MembershipService(
                groups,
                new DemoDirectoryMembershipWriter(store),
                audit,
                accessor,
                cache,
                options);

            var added = await service.AddAsync(Group, "pascale.leclerc", "Intégration SQLite ajout");
            var removed = await service.RemoveAsync(Group, "pascale.leclerc", "Intégration SQLite retrait");

            Assert.True(added.Succeeded, added.Message);
            Assert.True(removed.Succeeded, removed.Message);

            var reopenedAudit = new SqliteAuditLog(new SqliteDatabase(dbPath), clock);
            var entries = await reopenedAudit.SnapshotAsync();
            Assert.Equal(2, entries.Count);
            Assert.Equal("Ajout d'adhésion", entries[0].Action);
            Assert.Equal("Retrait d'adhésion", entries[1].Action);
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

    private static Harness Create(CurrentUserContext? user, bool writesEnabled = true)
    {
        var clock = new FixedTimeProvider(Now);
        var store = new DemoDirectoryStore(clock);
        var cache = new CachedDirectoryGroupReader(
            new DemoDirectoryGroupReader(store),
            clock,
            TimeSpan.FromMinutes(5));
        var accessor = new FakeCurrentUserAccessor(user);
        var groups = new DirectoryGroupService(cache, accessor, clock);
        var audit = new InMemoryAuditLog(clock);
        var options = Options.Create(new DirectoryOptions
        {
            Mode = DirectoryMode.Demo,
            WritesEnabled = writesEnabled
        });

        var service = new MembershipService(
            groups,
            new DemoDirectoryMembershipWriter(store),
            audit,
            accessor,
            cache,
            options);

        return new Harness(service, audit, cache, store);
    }

    private static CurrentUserContext Owner() => new(
        "sophie.gagnon@exemple.org",
        "Sophie Gagnon",
        "SG",
        new HashSet<string> { AppRoles.Owner },
        new HashSet<string> { Group });

    private sealed record Harness(
        MembershipService Service,
        InMemoryAuditLog Audit,
        CachedDirectoryGroupReader Cache,
        DemoDirectoryStore Store);

    private sealed class FakeCurrentUserAccessor(CurrentUserContext? user) : ICurrentUserAccessor
    {
        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(user);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
