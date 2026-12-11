using System.Net;
using System.Text;
using Guichet.Acces.Application.Approvals;
using Guichet.Acces.Application.Itsm;
using Guichet.Acces.Application.Notifications;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Domain.AccessRequests;
using Guichet.Acces.Infrastructure.Directory;
using Guichet.Acces.Infrastructure.Itsm;
using Guichet.Acces.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class ItsmConnectorsP4Tests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-p4-tests-{Guid.NewGuid():N}");

    public ItsmConnectorsP4Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void ItsmOptions_IsOptInByDefaultAndFailsClosedWhenEnabledIncomplete()
    {
        var defaults = new ItsmOptions();
        Assert.False(defaults.Enabled);
        Assert.Empty(defaults.Validate());
        Assert.False(defaults.RequiresTicket("APP-Finance-Validation", RequestRisk.High));

        var invalid = new ItsmOptions
        {
            Enabled = true,
            Provider = ItsmProvider.None,
            BaseUrl = "http://servicenow.exemple.org",
            ApiToken = ""
        };
        var errors = invalid.Validate();
        Assert.Contains(errors, e => e.Contains("Provider", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("BaseUrl", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("ApiToken", StringComparison.Ordinal));

        var valid = new ItsmOptions
        {
            Enabled = true,
            Provider = ItsmProvider.ServiceNow,
            BaseUrl = "https://itsm.exemple.org",
            ApiToken = "secret-token",
            RequiredTicketScopePatterns = ["APP-Finance-*"],
            RequireTicketForHighRisk = true
        };
        Assert.Empty(valid.Validate());
        Assert.True(valid.RequiresTicket("APP-Finance-Validation", RequestRisk.Low));
        Assert.True(valid.RequiresTicket("APP-RH-Consultation", RequestRisk.High));
        Assert.False(valid.RequiresTicket("APP-RH-Consultation", RequestRisk.Low));
    }

    [Fact]
    public async Task ServiceNowConnector_ValidatesOpenChangeRejectsClosedOrWrongRequesterAndPostsWorkNotes()
    {
        string? lastPatchBody = null;
        string? lastPatchUrl = null;

        var handler = new StubHttpMessageHandler((request, body) =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Get && url.Contains("CHG0012345"))
            {
                return JsonResponse("""
                    {
                      "result": [{
                        "sys_id": { "value": "sys-chg-123" },
                        "state": { "value": "-3", "display_value": "Authorize" },
                        "short_description": { "display_value": "Accès Finance trimestriel" },
                        "requested_by": { "display_value": "amina.benali@exemple.org" }
                      }]
                    }
                    """);
            }

            if (request.Method == HttpMethod.Get && url.Contains("INC0099999"))
            {
                return JsonResponse("""
                    {
                      "result": [{
                        "sys_id": { "value": "sys-inc-999" },
                        "state": { "value": "7", "display_value": "Closed" },
                        "requested_by": { "display_value": "amina.benali@exemple.org" }
                      }]
                    }
                    """);
            }

            if (request.Method == HttpMethod.Patch && url.Contains("/change_request/sys-chg-123"))
            {
                lastPatchUrl = url;
                lastPatchBody = body;
                return JsonResponse("""{ "result": { "sys_id": "sys-chg-123" } }""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var options = Options.Create(new ItsmOptions
        {
            Enabled = true,
            Provider = ItsmProvider.ServiceNow,
            BaseUrl = "https://itsm.exemple.org",
            Username = "svc.guichet",
            ApiToken = "token-demo"
        });

        var connector = new ServiceNowItsmConnector(new HttpClient(handler), options);

        var ok = await connector.ValidateTicketAsync("CHG0012345", "amina.benali@exemple.org");
        Assert.True(ok.IsValid, ok.Error);
        Assert.Equal("Authorize", ok.Status);

        var wrongUser = await connector.ValidateTicketAsync("CHG0012345", "autre.utilisateur@exemple.org");
        Assert.False(wrongUser.IsValid);

        var closed = await connector.ValidateTicketAsync("INC0099999", "amina.benali@exemple.org");
        Assert.False(closed.IsValid);

        var commented = await connector.AddAuditCommentAsync("CHG0012345", "Approbation finale enregistrée.");
        Assert.True(commented.Succeeded, commented.Error);
        Assert.NotNull(lastPatchUrl);
        Assert.Contains("work_notes", lastPatchBody!);
    }

    [Fact]
    public async Task JiraConnector_ValidatesOpenIssueRejectsDoneOrMissingAndPostsAdfComment()
    {
        string? postedCommentBody = null;

        var handler = new StubHttpMessageHandler((request, body) =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Get && url.Contains("/issue/ITSM-42"))
            {
                return JsonResponse("""
                    {
                      "key": "ITSM-42",
                      "fields": {
                        "summary": "Demande d'accès finance",
                        "status": {
                          "name": "In Progress",
                          "statusCategory": { "key": "indeterminate" }
                        },
                        "reporter": { "emailAddress": "amina.benali@exemple.org" }
                      }
                    }
                    """);
            }

            if (request.Method == HttpMethod.Get && url.Contains("/issue/ITSM-99"))
            {
                return JsonResponse("""
                    {
                      "key": "ITSM-99",
                      "fields": {
                        "summary": "Billet terminé",
                        "status": {
                          "name": "Done",
                          "statusCategory": { "key": "done" }
                        },
                        "reporter": { "emailAddress": "amina.benali@exemple.org" }
                      }
                    }
                    """);
            }

            if (request.Method == HttpMethod.Post && url.Contains("/issue/ITSM-42/comment"))
            {
                postedCommentBody = body;
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{"id":"10001"}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var options = Options.Create(new ItsmOptions
        {
            Enabled = true,
            Provider = ItsmProvider.JiraServiceManagement,
            BaseUrl = "https://jira.exemple.org",
            Username = "svc.guichet@exemple.org",
            ApiToken = "jira-token"
        });

        var connector = new JiraServiceManagementConnector(new HttpClient(handler), options);

        var ok = await connector.ValidateTicketAsync("ITSM-42", "amina.benali@exemple.org");
        Assert.True(ok.IsValid, ok.Error);
        Assert.Equal("In Progress", ok.Status);

        var done = await connector.ValidateTicketAsync("ITSM-99", "amina.benali@exemple.org");
        Assert.False(done.IsValid);

        var missing = await connector.ValidateTicketAsync("ITSM-404", "amina.benali@exemple.org");
        Assert.False(missing.IsValid);

        var commented = await connector.AddAuditCommentAsync("ITSM-42", "Provisionnement AD réussi.");
        Assert.True(commented.Succeeded, commented.Error);
        Assert.NotNull(postedCommentBody);
        Assert.Contains("\"type\":\"doc\"", postedCommentBody);
        Assert.Contains("Provisionnement AD", postedCommentBody);
    }

    [Fact]
    public async Task AccessRequestAndApproval_EnforcesTicketFailClosedAndIsolatesItsmOutageOnAuditPublish()
    {
        var db = new SqliteDatabase(Path.Combine(_root, $"guichet-p4-{Guid.NewGuid():N}.db"));
        db.Initialize();
        var repo = new SqliteAccessRequestRepository(db);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero));
        var directory = new DemoDirectoryGroupReader(new DemoDirectoryStore(clock));
        var userAccessor = new MutableUserAccessor
        {
            User = new CurrentUserContext(
                "amina.benali@exemple.org",
                "Amina Benali",
                "AB",
                new HashSet<string>([AppRoles.Requester], StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase))
        };

        var itsmOptions = Options.Create(new ItsmOptions
        {
            Enabled = true,
            Provider = ItsmProvider.ServiceNow,
            BaseUrl = "https://itsm.exemple.org",
            ApiToken = "token",
            RequiredTicketScopePatterns = ["APP-Finance-*"]
        });

        // Connecteur qui valide CHG00555 mais simule une panne totale lors de la publication de commentaires.
        var flakyConnector = new FlakyCommentItsmConnector("CHG00555");
        var bridge = new ItsmAuditBridge(flakyConnector, NullLogger<ItsmAuditBridge>.Instance);

        var requestService = new AccessRequestService(
            repo,
            directory,
            userAccessor,
            new NoOpNotifier(),
            Options.Create(new ApprovalOptions()),
            clock,
            itsmConnector: flakyConnector,
            itsmOptions: itsmOptions,
            itsmBridge: bridge);

        // Sans billet -> bloqué (fail-closed).
        var missingTicket = await requestService.SubmitGroupAccessAsync(
            "APP-Finance-Validation",
            "Validation financière trimestrielle requise pour le dossier.",
            "30 jours",
            RequestRisk.Medium);
        Assert.False(missingTicket.Succeeded);
        Assert.Contains("billet ITSM", missingTicket.Error!, StringComparison.OrdinalIgnoreCase);

        // Avec billet valide -> accepté et stocké.
        var submitted = await requestService.SubmitGroupAccessAsync(
            "APP-Finance-Validation",
            "Validation financière trimestrielle requise pour le dossier.",
            "30 jours",
            RequestRisk.Medium,
            ticketNumber: "CHG00555");
        Assert.True(submitted.Succeeded, submitted.Error);
        Assert.Equal("CHG00555", submitted.Request!.TicketNumber);

        // Approbation : même si le serveur ITSM est en panne sur AddAuditCommentAsync,
        // l'approbation et le provisionnement réussissent sans exception.
        userAccessor.User = new CurrentUserContext(
            "approbateur@exemple.org",
            "Approbateur",
            "AP",
            new HashSet<string>([AppRoles.Approver], StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(["APP-Finance-Validation"], StringComparer.OrdinalIgnoreCase));

        var provisioning = new SpyProvisioningService();
        var approvalService = new ApprovalService(
            repo,
            provisioning,
            clock,
            userAccessor,
            new NoOpNotifier(),
            itsmBridge: bridge);

        var decision = await approvalService.ApproveAsync(submitted.Request.Id, "Conforme");
        Assert.True(decision.Succeeded, decision.Error);
        Assert.Equal(RequestStatus.Approved, decision.Request!.Status);
        Assert.Equal(1, provisioning.Calls);
        Assert.True(flakyConnector.CommentAttempts >= 2);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, string?, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request, body);
        }
    }

    private sealed class FlakyCommentItsmConnector(string validTicket) : IItsmConnector
    {
        public int CommentAttempts { get; private set; }
        public bool IsEnabled => true;
        public ItsmProvider Provider => ItsmProvider.ServiceNow;

        public Task<ItsmTicketValidationResult> ValidateTicketAsync(
            string ticketNumber,
            string expectedRequesterEmail,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ticketNumber.Equals(validTicket, StringComparison.OrdinalIgnoreCase)
                ? ItsmTicketValidationResult.Valid(ticketNumber, "Authorize", expectedRequesterEmail, "OK")
                : ItsmTicketValidationResult.Invalid(ticketNumber, "Billet inconnu."));

        public Task<ItsmCommentResult> AddAuditCommentAsync(
            string ticketNumber,
            string comment,
            CancellationToken cancellationToken = default)
        {
            CommentAttempts++;
            throw new HttpRequestException("ServiceNow temporairement indisponible.");
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class MutableUserAccessor : ICurrentUserAccessor
    {
        public CurrentUserContext? User { get; set; }
        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(User);
    }

    private sealed class NoOpNotifier : IAccessRequestNotifier
    {
        public Task NotifySubmittedAsync(AccessRequest request, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task NotifyDecisionAsync(AccessRequest request, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> NotifyReminderAsync(AccessRequest request, string recipientEmail, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class SpyProvisioningService : IAccessProvisioningService
    {
        public int Calls { get; private set; }
        public Task<ProvisioningResult> ProvisionAsync(string requestId, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ProvisioningResult(true, true, "Adhésion appliquée."));
        }

        public Task<ReconciliationResult> ReconcileAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReconciliationResult(0, 0, 0, 0, DateTimeOffset.UtcNow));
    }
}
