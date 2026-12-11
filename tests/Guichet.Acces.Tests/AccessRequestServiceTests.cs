using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Domain.AccessRequests;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class AccessRequestServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 21, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SubmitGroupAccess_CreatesNumberedRequestWithTargetDelay()
    {
        var repository = new FakeRepository();
        var notifier = new FakeNotifier();
        var service = CreateService(repository, notifier);

        var result = await service.SubmitGroupAccessAsync(
            "APP-Portail-Web",
            "Publication des publications officielles.",
            "90 jours",
            RequestRisk.Medium);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Request);
        Assert.Equal("D-2026-0001", result.Request.Id);
        Assert.Equal(Now.AddHours(48), result.Request.DueAt);
        Assert.Equal(RequestStatus.Pending, result.Request.Status);
        Assert.Equal("amina.benali@exemple.org", result.Request.RequesterEmail);
        Assert.Single(repository.Saved);
        Assert.Equal(1, notifier.SubmittedCount);
    }

    [Fact]
    public async Task SubmitGroupAccess_IncrementsExistingSequence()
    {
        var repository = new FakeRepository(
            Existing("D-2026-0004") with { RequesterEmail = "autre@example.org" },
            Existing("D-2023-0010") with { RequesterEmail = "autre@example.org" });
        var service = CreateService(repository, new FakeNotifier());

        var result = await service.SubmitGroupAccessAsync(
            "APP-Portail-Web",
            "Publication des publications officielles.",
            "30 jours",
            RequestRisk.Low);

        Assert.Equal("D-2026-0005", result.Request?.Id);
    }

    [Fact]
    public async Task SubmitGroupAccess_RejectsDuplicatePendingRequest()
    {
        var repository = new FakeRepository(Existing("D-2026-0001"));
        var service = CreateService(repository, new FakeNotifier());

        var result = await service.SubmitGroupAccessAsync(
            "APP-Portail-Web",
            "Publication des publications officielles.",
            "30 jours",
            RequestRisk.Low);

        Assert.False(result.Succeeded);
        Assert.Equal("Une demande est déjà en attente pour ce groupe.", result.Error);
    }

    [Fact]
    public async Task SubmitGroupAccess_RequiresJustification()
    {
        var service = CreateService(new FakeRepository(), new FakeNotifier());

        var result = await service.SubmitGroupAccessAsync(
            "APP-Portail-Web",
            "Trop court",
            "30 jours",
            RequestRisk.Low);

        Assert.False(result.Succeeded);
        Assert.Contains("15 caractères", result.Error);
    }

    [Fact]
    public async Task SubmitGroupAccess_RejectsUnknownGroup()
    {
        var service = CreateService(new FakeRepository(), new FakeNotifier());

        var result = await service.SubmitGroupAccessAsync(
            "APP-Inconnu",
            "Publication des publications officielles.",
            "30 jours",
            RequestRisk.Low);

        Assert.False(result.Succeeded);
        Assert.Contains("n'existe pas", result.Error);
    }

    [Fact]
    public async Task SubmitGroupAccess_RejectsUserWithoutRequesterRole()
    {
        var service = CreateService(
            new FakeRepository(),
            new FakeNotifier(),
            new CurrentUserContext(
                "approver@example.org",
                "Approbateur Test",
                "AT",
                new HashSet<string> { AppRoles.Approver },
                new HashSet<string>()));

        var result = await service.SubmitGroupAccessAsync(
            "APP-Portail-Web",
            "Publication des publications officielles.",
            "30 jours",
            RequestRisk.Low);

        Assert.False(result.Succeeded);
        Assert.Contains("rôle", result.Error);
    }

    [Fact]
    public async Task GetMine_ReturnsOnlyCurrentUserRequests()
    {
        var mine = Existing("D-2026-0001");
        var other = Existing("D-2026-0002") with { RequesterEmail = "autre@example.org" };
        var service = CreateService(new FakeRepository(mine, other), new FakeNotifier());

        var requests = await service.GetMineAsync();

        Assert.Equal(["D-2026-0001"], requests.Select(request => request.Id));
    }

    private static AccessRequestService CreateService(
        IAccessRequestRepository repository,
        IAccessRequestNotifier notifier,
        CurrentUserContext? user = null) => new(
        repository,
        new FakeDirectory(),
        new FakeCurrentUserAccessor(user ?? Requester),
        notifier,
        Options.Create(new ApprovalOptions { TargetHours = 48 }),
        new FixedTimeProvider());

    private static AccessRequest Existing(string id) => new()
    {
        Id = id,
        Kind = RequestKind.Group,
        Title = "Accès au groupe",
        Scope = "APP-Portail-Web",
        RequesterName = "Amina Benali",
        RequesterInitials = "AB",
        RequesterRole = "Demandeuse",
        RequesterEmail = "amina.benali@exemple.org",
        TypeLabel = "Groupe AD · Portail web",
        Duration = "30 jours",
        DueAt = Now.AddHours(6),
        Risk = RequestRisk.Low,
        Justification = "Publication des publications officielles.",
        SubmittedAt = Now.AddHours(-2)
    };

    private sealed class FakeRepository(params AccessRequest[] requests) : IAccessRequestRepository
    {
        private readonly Dictionary<string, AccessRequest> _requests = requests
            .ToDictionary(request => request.Id, StringComparer.OrdinalIgnoreCase);

        public IReadOnlyCollection<AccessRequest> Saved => _requests.Values;

        public Task<IReadOnlyList<AccessRequest>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AccessRequest>>(_requests.Values.ToArray());

        public Task<AccessRequest?> FindAsync(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_requests.GetValueOrDefault(id));

        public Task SaveAsync(AccessRequest request, CancellationToken cancellationToken = default)
        {
            _requests[request.Id] = request;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeDirectory : IDirectoryGroupReader
    {
        private static readonly DirectoryGroupSummary Summary = new(
            "APP-Portail-Web",
            "CN=APP-Portail-Web,OU=Portail web,DC=exemple,DC=local",
            "Édition du portail web",
            "OU=Portail web,DC=exemple,DC=local",
            "Sophie Gagnon",
            "sophie.gagnon",
            12,
            Now);

        public Task<DirectorySnapshot> ReadGroupsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DirectorySnapshot([Summary], Now));

        public Task<DirectoryGroupDetails?> ReadGroupAsync(
            string name,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<DirectoryGroupDetails?>(
                name.Equals(Summary.Name, StringComparison.OrdinalIgnoreCase)
                    ? new DirectoryGroupDetails(Summary, [], Now)
                    : null);

        public Task<IReadOnlySet<string>> GetManagedGroupsAsync(
            string accountName,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    }

    private static readonly CurrentUserContext Requester = new(
        "amina.benali@exemple.org",
        "Amina Benali",
        "AB",
        new HashSet<string> { AppRoles.Requester },
        new HashSet<string>());

    private sealed class FakeCurrentUserAccessor(CurrentUserContext user) : ICurrentUserAccessor
    {
        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentUserContext?>(user);
    }

    private sealed class FakeNotifier : IAccessRequestNotifier
    {
        public int SubmittedCount { get; private set; }
        public int DecisionCount { get; private set; }

        public Task NotifySubmittedAsync(
            AccessRequest request,
            CancellationToken cancellationToken = default)
        {
            SubmittedCount++;
            return Task.CompletedTask;
        }

        public Task NotifyDecisionAsync(
            AccessRequest request,
            CancellationToken cancellationToken = default)
        {
            DecisionCount++;
            return Task.CompletedTask;
        }

        public Task<bool> NotifyReminderAsync(
            AccessRequest request,
            string recipientEmail,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
