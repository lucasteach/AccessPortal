using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Domain.AccessRequests;

namespace Guichet.Acces.Tests;

public sealed class ApprovalServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ApproveAsync_PersistsDecisionAndNotifies()
    {
        var request = CreateRequest("D-TEST-0001");
        var repository = new FakeRepository(request);
        var notifier = new FakeNotifier();
        var provisioning = new FakeProvisioningService();
        var service = CreateService(repository, Approver(), notifier, provisioning);
        var notified = false;
        service.Changed += () => notified = true;

        var result = await service.ApproveAsync(request.Id, "Validé.");

        Assert.True(result.Succeeded);
        Assert.Equal(RequestStatus.Approved, repository.Saved?.Status);
        Assert.Equal("approver@example.org", repository.Saved?.DecidedBy);
        Assert.True(notified);
        Assert.Equal(1, notifier.DecisionCount);
        Assert.Equal(1, provisioning.Calls);
    }

    [Fact]
    public async Task ApproveAsync_WhenMissing_ReturnsFailure()
    {
        var service = CreateService(new FakeRepository(), Approver());

        var result = await service.ApproveAsync("D-INCONNU", null);

        Assert.False(result.Succeeded);
        Assert.Equal("Dossier introuvable.", result.Error);
    }

    [Fact]
    public async Task ApproveAsync_WhenAuditor_ReturnsRoleDenial()
    {
        var request = CreateRequest("D-TEST-0002");
        var service = CreateService(new FakeRepository(request), User(AppRoles.Auditor));

        var result = await service.ApproveAsync(request.Id, "Validé.");

        Assert.False(result.Succeeded);
        Assert.Equal("Votre rôle ne permet pas de décider.", result.Error);
    }

    [Fact]
    public async Task ApproveAsync_WhenOwnerOutsideScope_ReturnsScopeDenial()
    {
        var request = CreateRequest("D-TEST-0003", "APP-Autre");
        var service = CreateService(new FakeRepository(request), User(AppRoles.Owner, "APP-Encore-Autre"));

        var result = await service.ApproveAsync(request.Id, "Validé.");

        Assert.False(result.Succeeded);
        Assert.Equal("Ce groupe est hors de votre périmètre.", result.Error);
    }

    [Fact]
    public async Task GetVisibleAsync_FiltersByScopeForApproverAndShowsAllForAuditor()
    {
        var inScope = CreateRequest("D-1", "APP-Test");
        var outOfScope = CreateRequest("D-2", "APP-Autre");
        var repository = new FakeRepository(inScope, outOfScope);

        var approverService = CreateService(repository, Approver());
        var auditorService = CreateService(repository, User(AppRoles.Auditor));

        var approverVisible = await approverService.GetVisibleAsync();
        var auditorVisible = await auditorService.GetVisibleAsync();

        Assert.Equal(["D-1"], approverVisible.Select(request => request.Id));
        Assert.Equal(2, auditorVisible.Count);
    }

    [Fact]
    public async Task GetStatsAsync_CountsOnlyVisibleRequests()
    {
        var overdue = CreateRequest("D-1") with { DueAt = Now.AddHours(-2) };
        var pending = CreateRequest("D-2") with { DueAt = Now.AddHours(4) };
        var approved = CreateRequest("D-3") with
        {
            Status = RequestStatus.Approved,
            DecidedAt = Now.AddDays(-1)
        };
        var outsideScope = CreateRequest("D-4", "APP-Autre") with { DueAt = Now.AddHours(-2) };
        var oldRefused = CreateRequest("D-5") with
        {
            Status = RequestStatus.Refused,
            DecidedAt = Now.AddDays(-10)
        };

        var service = CreateService(
            new FakeRepository(overdue, pending, approved, outsideScope, oldRefused),
            Approver());

        var stats = await service.GetStatsAsync();

        Assert.Equal(2, stats.Pending);
        Assert.Equal(1, stats.Overdue);
        Assert.Equal(1, stats.DecidedThisWeek);
        Assert.Equal(0, stats.PermanentRoles);
    }

    private static ApprovalService CreateService(
        IAccessRequestRepository repository,
        CurrentUserContext user,
        FakeNotifier? notifier = null,
        FakeProvisioningService? provisioning = null) =>
        new(
            repository,
            provisioning ?? new FakeProvisioningService(),
            new FixedTimeProvider(Now),
            new FakeCurrentUserAccessor(user),
            notifier ?? new FakeNotifier());

    private static CurrentUserContext Approver() => User(AppRoles.Approver, "APP-Test");

    private static CurrentUserContext User(string role, params string[] managedGroups) => new(
        "approver@example.org",
        "Approbateur Test",
        "AT",
        new HashSet<string> { role },
        new HashSet<string>(managedGroups));

    private static AccessRequest CreateRequest(string id, string scope = "APP-Test") => new()
    {
        Id = id,
        Kind = RequestKind.Group,
        Title = "Accès au groupe",
        Scope = scope,
        RequesterName = "Demandeur Test",
        RequesterInitials = "DT",
        RequesterRole = "Analyste",
        RequesterEmail = "requester@example.org",
        TypeLabel = "Groupe AD · Test",
        Duration = "30 jours",
        DueAt = Now.AddHours(2),
        Risk = RequestRisk.Low,
        Justification = "Besoin de test.",
        SubmittedAt = Now.AddHours(-1)
    };

    private sealed class FakeCurrentUserAccessor(CurrentUserContext user) : ICurrentUserAccessor
    {
        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentUserContext?>(user);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeNotifier : IAccessRequestNotifier
    {
        public int DecisionCount { get; private set; }

        public Task NotifySubmittedAsync(AccessRequest request, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task NotifyDecisionAsync(AccessRequest request, CancellationToken cancellationToken = default)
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

    private sealed class FakeProvisioningService : IAccessProvisioningService
    {
        public int Calls { get; private set; }

        public Task<ProvisioningResult> ProvisionAsync(
            string requestId,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(ProvisioningResult.Failure("Test."));
        }

        public Task<ReconciliationResult> ReconcileAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReconciliationResult(0, 0, 0, 0, Now));
    }

    private sealed class FakeRepository(params AccessRequest[] requests) : IAccessRequestRepository
    {
        private readonly Dictionary<string, AccessRequest> _requests = requests
            .ToDictionary(request => request.Id, StringComparer.OrdinalIgnoreCase);

        public AccessRequest? Saved { get; private set; }

        public Task<IReadOnlyList<AccessRequest>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AccessRequest>>(_requests.Values.ToArray());

        public Task<AccessRequest?> FindAsync(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_requests.GetValueOrDefault(id));

        public Task SaveAsync(AccessRequest request, CancellationToken cancellationToken = default)
        {
            Saved = request;
            _requests[request.Id] = request;
            return Task.CompletedTask;
        }
    }
}
