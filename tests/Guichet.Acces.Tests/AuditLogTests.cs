using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace Guichet.Acces.Tests;

public sealed class AuditLogTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(
        Path.GetTempPath(),
        $"guichet-audit-tests-{Guid.NewGuid():N}.db");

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
    public async Task AuditEntries_PersistAndChainSurvivesRecreation()
    {
        var first = CreateDatabase();
        var log = new SqliteAuditLog(first, TimeProvider.System);
        var one = await log.AppendAsync(Draft("alice@example.org", "Ajout d'adhésion", "APP-A", "Succès"));
        var two = await log.AppendAsync(Draft("bob@example.org", "Retrait d'adhésion", "APP-B", "Échec"));

        Assert.Equal("GENESE", one.PreviousHash);
        Assert.Equal(one.Hash, two.PreviousHash);

        var reopened = new SqliteAuditLog(CreateDatabase(), TimeProvider.System);
        var snapshot = await reopened.SnapshotAsync();

        Assert.Equal(2, snapshot.Count);
        Assert.True(reopened.VerifyChain());
        Assert.Equal(one.Id, snapshot[0].Id);
        Assert.Equal(two.Id, snapshot[1].Id);
        Assert.Equal("alice@example.org", snapshot[0].Actor);
    }

    [Fact]
    public async Task AuditQuery_AppliesActorGroupActionResultDateAndLimitFilters()
    {
        var database = CreateDatabase();
        var log = new SqliteAuditLog(database, TimeProvider.System);
        var now = DateTimeOffset.UtcNow;
        await log.AppendAsync(Draft("alice@example.org", "Ajout d'adhésion", "APP-A", "Succès"));
        await log.AppendAsync(Draft("bob@example.org", "Retrait d'adhésion", "APP-B", "Échec"));
        await log.AppendAsync(Draft("Alice Martin", "Ajout d'adhésion", "APP-A", "Succès"));

        Assert.Equal(2, (await log.QueryAsync(new AuditFilter(Actor: "alice"), 0)).Count);
        Assert.Equal(2, (await log.QueryAsync(new AuditFilter(GroupName: "app-a"), 0)).Count);
        Assert.Single(await log.QueryAsync(new AuditFilter(Result: "Échec"), 0));
        Assert.Single(await log.QueryAsync(new AuditFilter(Action: "retrait"), 0));
        Assert.Empty(await log.QueryAsync(new AuditFilter(From: now.AddMinutes(1)), 0));
        Assert.Empty(await log.QueryAsync(new AuditFilter(ToExclusive: now.AddMinutes(-1)), 0));
        Assert.Single(await log.QueryAsync(new AuditFilter(), 1));
        Assert.True(log.VerifyChain());
    }

    [Fact]
    public async Task AuditQueryPage_ReturnsBoundedPageAndSummary()
    {
        var log = new SqliteAuditLog(CreateDatabase(), TimeProvider.System);
        await log.AppendAsync(Draft("alice@example.org", "Ajout d'adhésion", "APP-A", "Succès"));
        await log.AppendAsync(Draft("bob@example.org", "Retrait d'adhésion", "APP-B", "Échec"));
        await log.AppendAsync(Draft("carol@example.org", "Ajout d'adhésion", "APP-C", "Succès"));

        var first = await log.QueryPageAsync(new AuditFilter(), 1, 2);
        var second = await log.QueryPageAsync(new AuditFilter(), 2, 2);

        Assert.Equal(3, first.Total);
        Assert.Equal(2, first.SuccessCount);
        Assert.Equal(1, first.FailureCount);
        Assert.Equal(2, first.PageCount);
        Assert.Equal(2, first.Entries.Count);
        Assert.Equal(1, first.Page);
        Assert.Single(second.Entries);
        Assert.Equal(2, second.Page);
    }

    [Fact]
    public async Task AuditEntries_CannotBeUpdatedOrDeleted()
    {
        var database = CreateDatabase();
        var log = new SqliteAuditLog(database, TimeProvider.System);
        await log.AppendAsync(Draft("alice@example.org", "Ajout d'adhésion", "APP-A", "Succès"));

        using var connection = database.Open();
        using var update = connection.CreateCommand();
        update.CommandText = "UPDATE audit_entries SET actor = 'intrus'";

        var updateError = Assert.Throws<SqliteException>(() => update.ExecuteNonQuery());
        Assert.Contains("immuable", updateError.Message, StringComparison.OrdinalIgnoreCase);

        using var delete = connection.CreateCommand();
        delete.CommandText = "DELETE FROM audit_entries";

        var deleteError = Assert.Throws<SqliteException>(() => delete.ExecuteNonQuery());
        Assert.Contains("immuable", deleteError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(log.VerifyChain());
    }

    [Fact]
    public async Task AuditChain_DetectsTampering()
    {
        var database = CreateDatabase();
        var log = new SqliteAuditLog(database, TimeProvider.System);
        var entry = await log.AppendAsync(Draft("alice@example.org", "Ajout d'adhésion", "APP-A", "Succès"));

        using (var connection = database.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                DROP TRIGGER trg_audit_entries_no_update;
                UPDATE audit_entries SET actor = 'intrus' WHERE id = $id;
                """;
            command.Parameters.AddWithValue("$id", entry.Id);
            command.ExecuteNonQuery();
        }

        Assert.False(log.VerifyChain());
    }

    [Fact]
    public void AuditCsv_QuotesValuesAndNeutralizesFormulas()
    {
        var entry = new AuditEntry(
            "abc",
            new DateTimeOffset(2026, 10, 21, 12, 30, 0, TimeSpan.Zero),
            "=cmd|' /C calc'!A0",
            "Ajout \"test\"",
            "APP-A",
            null,
            "Cible;deux",
            null,
            "absent",
            "membre",
            "+formule",
            "Succès",
            "ligne 1\nligne 2",
            "precedent",
            "empreinte");

        var csv = AuditCsv.Build([entry]);

        Assert.Contains("Horodatage UTC", csv);
        Assert.Contains("\"'=cmd|' /C calc'!A0\"", csv);
        Assert.Contains("\"Ajout \"\"test\"\"\"", csv);
        Assert.Contains("\"Cible;deux\"", csv);
        Assert.Contains("\"'+formule\"", csv);
        Assert.Contains("\"ligne 1\nligne 2\"", csv);
        Assert.Contains("2026-10-21 12:30:00 UTC", csv);
    }

    private SqliteDatabase CreateDatabase()
    {
        var database = new SqliteDatabase(_databasePath);
        database.Initialize();
        return database;
    }

    private static AuditDraft Draft(
        string actor,
        string action,
        string group,
        string result) => new(
        actor,
        action,
        group,
        $"CN={group},OU=Groupes,DC=test",
        "amina.benali",
        "CN=Amina Benali,OU=Utilisateurs,DC=test",
        "absent",
        "membre",
        "Motif de test.",
        result,
        "Détail de test.");
}
