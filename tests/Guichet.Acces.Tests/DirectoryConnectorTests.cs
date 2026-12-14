using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Infrastructure.Directory;

namespace Guichet.Acces.Tests;

public sealed class DirectoryConnectorTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Cache_ReusesSnapshotUntilExpiry()
    {
        var clock = new MutableTimeProvider(Now);
        var inner = new CountingReader(Snapshot(Group("APP-A"), Group("APP-B")));
        var cache = new CachedDirectoryGroupReader(inner, clock, TimeSpan.FromMinutes(5));

        await cache.ReadGroupsAsync();
        await cache.ReadGroupsAsync();

        Assert.Equal(1, inner.SnapshotCalls);

        clock.Now = Now.AddMinutes(5);
        await cache.ReadGroupsAsync();

        Assert.Equal(2, inner.SnapshotCalls);
    }

    [Fact]
    public async Task Cache_ReusesGroupDetailsUntilExpiry()
    {
        var clock = new MutableTimeProvider(Now);
        var inner = new CountingReader(Snapshot(Group("APP-A")), Details(Group("APP-A")));
        var cache = new CachedDirectoryGroupReader(inner, clock, TimeSpan.FromMinutes(5));

        await cache.ReadGroupAsync("APP-A");
        await cache.ReadGroupAsync("APP-A");

        Assert.Equal(1, inner.GroupCalls);

        clock.Now = Now.AddMinutes(6);
        await cache.ReadGroupAsync("APP-A");

        Assert.Equal(2, inner.GroupCalls);
    }

    [Fact]
    public async Task Service_ShowsAllGroupsToAuditorAndScopedGroupsToOwner()
    {
        var reader = new CountingReader(Snapshot(Group("APP-A"), Group("APP-B")));
        var owner = User(AppRoles.Owner, "APP-A");
        var auditor = User(AppRoles.Auditor);
        var readerForOwner = new DirectoryGroupService(reader, new FakeCurrentUserAccessor(owner), new FixedTimeProvider(Now));
        var readerForAuditor = new DirectoryGroupService(reader, new FakeCurrentUserAccessor(auditor), new FixedTimeProvider(Now));

        var ownerGroups = await readerForOwner.GetVisibleAsync();
        var auditorGroups = await readerForAuditor.GetVisibleAsync();

        Assert.Equal(["APP-A"], ownerGroups.Groups.Select(group => group.Name));
        Assert.Equal(2, auditorGroups.Groups.Count);
    }

    [Fact]
    public async Task Service_HidesDetailsOutsideScope()
    {
        var reader = new CountingReader(Snapshot(Group("APP-A"), Group("APP-B")), Details(Group("APP-B")));
        var service = new DirectoryGroupService(
            reader,
            new FakeCurrentUserAccessor(User(AppRoles.Owner, "APP-A")),
            new FixedTimeProvider(Now));

        var details = await service.GetGroupAsync("APP-B");

        Assert.Null(details);
    }

    [Fact]
    public async Task DemoReader_ExposesConsistentGroupsAndMembers()
    {
        var reader = new DemoDirectoryGroupReader(new DemoDirectoryStore(new FixedTimeProvider(Now)));

        var snapshot = await reader.ReadGroupsAsync();
        var details = await reader.ReadGroupAsync("app-portail-web-éditeurs");

        Assert.Equal(7, snapshot.Groups.Count);
        Assert.All(snapshot.Groups, group => Assert.False(string.IsNullOrWhiteSpace(group.OwnerName)));
        Assert.NotNull(details);
        Assert.Equal(details.Group.MemberCount, details.Members.Count);
        Assert.All(details.Members, member => Assert.True(member.Enabled));
        Assert.Equal("APP-Portail-Web-Éditeurs", details.Group.Name);
    }

    [Fact]
    public void LdapFilter_EscapesSpecialCharacters()
    {
        var escaped = LdapDirectoryGroupReader.EscapeFilterValue("a*b(c)\\d\0");

        Assert.Equal("a\\2ab\\28c\\29\\5cd\\00", escaped);
        Assert.Equal("APP-Éditeurs", LdapDirectoryGroupReader.EscapeFilterValue("APP-Éditeurs"));
    }

    [Fact]
    public void Options_RequireLdapEndpointInLdapModeButNotInDemoMode()
    {
        var ldap = new DirectoryOptions { Mode = DirectoryMode.Ldap };
        var demo = new DirectoryOptions { Mode = DirectoryMode.Demo };

        var errors = ldap.Validate();

        Assert.Contains(errors, error => error.Contains("Server"));
        Assert.Contains(errors, error => error.Contains("SearchBase"));
        Assert.Empty(demo.Validate());

        ldap.AuthenticationType = "Basic";
        ldap.UseSsl = false;
        Assert.Contains(ldap.Validate(), error => error.Contains("Basic"));
    }

    private static DirectorySnapshot Snapshot(params DirectoryGroupSummary[] groups) =>
        new(groups, Now);

    private static DirectoryGroupDetails Details(DirectoryGroupSummary group) =>
        new(group, [], Now);

    private static DirectoryGroupSummary Group(string name) => new(
        name,
        $"CN={name},OU=Groupes,DC=example,DC=local",
        "Groupe de test",
        "OU=Groupes,DC=example,DC=local",
        "Propriétaire Test",
        "proprietaire.test",
        2,
        Now);

    private static CurrentUserContext User(string role, params string[] managedGroups) => new(
        "user@example.org",
        "Utilisateur Test",
        "UT",
        new HashSet<string> { role },
        new HashSet<string>(managedGroups));

    private sealed class CountingReader(
        DirectorySnapshot snapshot,
        DirectoryGroupDetails? details = null) : IDirectoryGroupReader
    {
        public int SnapshotCalls { get; private set; }

        public int GroupCalls { get; private set; }

        public Task<DirectorySnapshot> ReadGroupsAsync(CancellationToken cancellationToken = default)
        {
            SnapshotCalls++;
            return Task.FromResult(snapshot);
        }

        public Task<DirectoryGroupDetails?> ReadGroupAsync(
            string name,
            CancellationToken cancellationToken = default)
        {
            GroupCalls++;
            return Task.FromResult(details);
        }

        public Task<IReadOnlySet<string>> GetManagedGroupsAsync(
            string accountName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    }

    private sealed class FakeCurrentUserAccessor(CurrentUserContext? user) : ICurrentUserAccessor
    {
        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(user);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
