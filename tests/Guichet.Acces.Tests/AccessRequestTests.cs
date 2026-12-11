using Guichet.Acces.Domain.AccessRequests;

namespace Guichet.Acces.Tests;

public sealed class AccessRequestTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Approve_WhenPending_SetsStatusAndAddsTimeline()
    {
        var request = CreateRequest();

        var result = request.Approve("approver@example.org", "  Accès validé.  ", Now);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Request);
        Assert.Equal(RequestStatus.Approved, result.Request.Status);
        Assert.Equal("Accès validé.", result.Request.DecisionReason);
        Assert.Equal("approver@example.org", result.Request.DecidedBy);
        Assert.Equal(Now, result.Request.DecidedAt);
        Assert.Contains(result.Request.Timeline, entry => entry.Label.Contains("Approuvé"));
    }

    [Fact]
    public void Refuse_WhenPendingWithoutReason_Fails()
    {
        var request = CreateRequest();

        var result = request.Refuse("approver@example.org", "   ", Now);

        Assert.False(result.Succeeded);
        Assert.Equal("Un motif est requis pour refuser une demande.", result.Error);
        Assert.Null(result.Request);
    }

    [Fact]
    public void Refuse_WhenPendingWithReason_SetsStatus()
    {
        var request = CreateRequest();

        var result = request.Refuse("approver@example.org", "Le besoin ne justifie pas cet accès.", Now);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Request);
        Assert.Equal(RequestStatus.Refused, result.Request.Status);
        Assert.Equal("Le besoin ne justifie pas cet accès.", result.Request.DecisionReason);
    }

    [Fact]
    public void Decide_WhenRequesterIsApprover_Fails()
    {
        var request = CreateRequest();

        var result = request.Approve("requester@example.org", null, Now);

        Assert.False(result.Succeeded);
        Assert.Equal("Le demandeur ne peut pas approuver sa propre demande.", result.Error);
    }

    [Fact]
    public void Decide_WhenAlreadyDecided_Fails()
    {
        var request = CreateRequest() with { Status = RequestStatus.Approved };

        var result = request.Refuse("approver@example.org", "Motif.", Now);

        Assert.False(result.Succeeded);
        Assert.Equal("Ce dossier a déjà été traité.", result.Error);
    }

    private static AccessRequest CreateRequest() => new()
    {
        Id = "D-TEST-0001",
        Kind = RequestKind.Group,
        Title = "Accès au groupe",
        Scope = "APP-Test",
        RequesterName = "Demandeur Test",
        RequesterInitials = "DT",
        RequesterRole = "Analyste",
        RequesterEmail = "requester@example.org",
        TypeLabel = "Groupe AD · Test",
        Duration = "30 jours",
        DueAt = Now.AddHours(2),
        Risk = RequestRisk.Low,
        Justification = "Besoin de test.",
        SubmittedAt = Now.AddHours(-1),
        Checks = ["Compte actif"],
        Timeline = [new TimelineEntry(Now.AddHours(-1), "Soumis par Demandeur Test")]
    };
}
