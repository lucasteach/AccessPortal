using System.Net;
using System.Text;
using System.Text.Json;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Entra;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Entra;
using Guichet.Acces.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

/// <summary>
/// Suite QA Itération 5 : intégrité de la chaîne d'audit SHA-256,
/// sécurité des exports CSV (neutralisation CSV Formula Injection, pagination 50 lignes, filtres),
/// et résilience de l'émission SIEM (CompositeSiemEmitter JSONL + tolérance aux pannes webhook).
/// </summary>
public sealed class AuditSiemCsvQaTests(GuichetWebTestHost host)
    : IClassFixture<GuichetWebTestHost>, IDisposable
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"guichet-qa-iter5-{Guid.NewGuid():N}");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch
            {
                // Nettoyage best-effort.
            }
        }
    }

    // -------------------------------------------------------------------------
    // 1. Chaîne de hachage SHA-256 (IAuditLog / audit_entries)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task AuditChain_EmptyAndIntactChains_LinkPreviousHashesAndVerifyValid()
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var sqliteLog = new SqliteAuditLog(CreateDatabase("intact.db"), clock);
        var memoryLog = new InMemoryAuditLog(clock);

        Assert.True(sqliteLog.VerifyChain());
        Assert.True(memoryLog.VerifyChain());

        var e1 = await sqliteLog.AppendAsync(Draft("alice@exemple.org", "Ajout d'adhésion", "APP-Finances", "Succès"));
        var e2 = await sqliteLog.AppendAsync(Draft("bob@exemple.org", "Retrait d'adhésion", "APP-RH", "Échec"));
        var e3 = await sqliteLog.AppendAsync(Draft("carol@exemple.org", "Approbation", "APP-TI", "Succès"));

        Assert.Equal("GENESE", e1.PreviousHash);
        Assert.Equal(e1.Hash, e2.PreviousHash);
        Assert.Equal(e2.Hash, e3.PreviousHash);

        foreach (var entry in new[] { e1, e2, e3 })
        {
            Assert.Equal(64, entry.Hash.Length);
            Assert.Matches("^[0-9a-f]{64}$", entry.Hash);
            Assert.Equal(AuditHash.Compute(entry, entry.PreviousHash), entry.Hash);
        }

        Assert.True(sqliteLog.VerifyChain());

        var m1 = await memoryLog.AppendAsync(Draft("alice@exemple.org", "Ajout d'adhésion", "APP-Finances", "Succès"));
        var m2 = await memoryLog.AppendAsync(Draft("bob@exemple.org", "Retrait d'adhésion", "APP-RH", "Échec"));
        Assert.Equal("GENESE", m1.PreviousHash);
        Assert.Equal(m1.Hash, m2.PreviousHash);
        Assert.True(memoryLog.VerifyChain());
    }

    [Fact]
    public async Task AuditChain_ConcurrentAppends_SerializeCleanlyAndRemainValid()
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 7, 11, 0, 0, TimeSpan.Zero));
        var log = new SqliteAuditLog(CreateDatabase("concurrent.db"), clock);

        var tasks = Enumerable.Range(1, 20)
            .Select(i => log.AppendAsync(Draft($"user{i}@exemple.org", "Ajout d'adhésion", $"APP-{i % 4}", "Succès")))
            .ToArray();

        var created = await Task.WhenAll(tasks);

        Assert.Equal(20, created.Select(e => e.Id).Distinct().Count());
        Assert.Equal(20, created.Select(e => e.Hash).Distinct().Count());
        Assert.True(log.VerifyChain());
    }

    [Theory]
    [InlineData("actor", "'intrus@exemple.org'")]
    [InlineData("action", "'Action falsifiée'")]
    [InlineData("group_name", "'APP-PIRATE'")]
    [InlineData("target", "'admin.cible'")]
    [InlineData("before_state", "'membre'")]
    [InlineData("after_state", "'absent'")]
    [InlineData("reason", "'Motif réécrit'")]
    [InlineData("result", "'Succès'")]
    [InlineData("detail", "'Détail altéré'")]
    [InlineData("timestamp", "'2026-12-07T23:59:59.0000000+00:00'")]
    [InlineData("previous_hash", "'0000000000000000000000000000000000000000000000000000000000000000'")]
    [InlineData("hash", "'ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff'")]
    public async Task AuditChain_AdversarialFieldMutation_DetectedImmediatelyByVerifyChain(
        string column,
        string forgedSqlLiteral)
    {
        var db = CreateDatabase($"tamper-col-{column}.db");
        var log = new SqliteAuditLog(db, new SteppingClock(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero)));

        await log.AppendAsync(Draft("alice@exemple.org", "Ajout d'adhésion", "APP-A", "Succès"));
        var middle = await log.AppendAsync(Draft("bob@exemple.org", "Retrait d'adhésion", "APP-B", "Échec"));
        await log.AppendAsync(Draft("carol@exemple.org", "Approbation", "APP-C", "Succès"));

        Assert.True(log.VerifyChain());

        using (var connection = db.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"""
                DROP TRIGGER trg_audit_entries_no_update;
                UPDATE audit_entries SET {column} = {forgedSqlLiteral} WHERE id = $id;
                """;
            command.Parameters.AddWithValue("$id", middle.Id);
            command.ExecuteNonQuery();
        }

        Assert.False(log.VerifyChain());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AuditChain_AdversarialRowDeletion_FirstOrMiddleRowDetectedImmediately(int indexToDelete)
    {
        var db = CreateDatabase($"tamper-delete-{indexToDelete}.db");
        var log = new SqliteAuditLog(db, new SteppingClock(new DateTimeOffset(2026, 12, 7, 12, 30, 0, TimeSpan.Zero)));

        var entries = new[]
        {
            await log.AppendAsync(Draft("u1@exemple.org", "Ajout d'adhésion", "APP-1", "Succès")),
            await log.AppendAsync(Draft("u2@exemple.org", "Ajout d'adhésion", "APP-2", "Succès")),
            await log.AppendAsync(Draft("u3@exemple.org", "Retrait d'adhésion", "APP-3", "Échec")),
            await log.AppendAsync(Draft("u4@exemple.org", "Approbation", "APP-4", "Succès"))
        };

        Assert.True(log.VerifyChain());

        using (var connection = db.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                DROP TRIGGER trg_audit_entries_no_delete;
                DELETE FROM audit_entries WHERE id = $id;
                """;
            command.Parameters.AddWithValue("$id", entries[indexToDelete].Id);
            command.ExecuteNonQuery();
        }

        Assert.False(log.VerifyChain());
    }

    [Fact]
    public async Task AuditChain_AdversarialRecomputedSingleRowHash_StillBrokenAtNextEntry()
    {
        var db = CreateDatabase("tamper-rehash.db");
        var log = new SqliteAuditLog(db, new SteppingClock(new DateTimeOffset(2026, 12, 7, 13, 0, 0, TimeSpan.Zero)));

        var first = await log.AppendAsync(Draft("alice@exemple.org", "Ajout d'adhésion", "APP-A", "Succès"));
        await log.AppendAsync(Draft("bob@exemple.org", "Retrait d'adhésion", "APP-B", "Échec"));

        var forgedFirst = first with { Reason = "Motif réécrit avec empreinte recalculée" };
        var forgedHash = AuditHash.Compute(forgedFirst, forgedFirst.PreviousHash);

        using (var connection = db.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                """
                DROP TRIGGER trg_audit_entries_no_update;
                UPDATE audit_entries SET reason = $reason, hash = $hash WHERE id = $id;
                """;
            command.Parameters.AddWithValue("$reason", forgedFirst.Reason);
            command.Parameters.AddWithValue("$hash", forgedHash);
            command.Parameters.AddWithValue("$id", first.Id);
            command.ExecuteNonQuery();
        }

        Assert.False(log.VerifyChain());
    }

    [Fact]
    public async Task AuditChain_AdversarialTamperedCopy_OriginalRemainsValidWhileCopyFails()
    {
        Directory.CreateDirectory(_root);
        var originalPath = Path.Combine(_root, "original.db");
        var copyPath = Path.Combine(_root, "tampered-copy.db");

        var originalDb = new SqliteDatabase(originalPath);
        originalDb.Initialize();
        var originalLog = new SqliteAuditLog(originalDb, new SteppingClock(new DateTimeOffset(2026, 12, 7, 13, 30, 0, TimeSpan.Zero)));

        var e1 = await originalLog.AppendAsync(Draft("alice@exemple.org", "Ajout d'adhésion", "APP-A", "Succès"));
        await originalLog.AppendAsync(Draft("bob@exemple.org", "Retrait d'adhésion", "APP-B", "Succès"));

        // Flush WAL vers le fichier principal avant copie physique.
        using (var conn = originalDb.Open())
        using (var checkpoint = conn.CreateCommand())
        {
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            checkpoint.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        File.Copy(originalPath, copyPath, overwrite: true);

        var copyDb = new SqliteDatabase(copyPath);
        using (var conn = copyDb.Open())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                """
                DROP TRIGGER trg_audit_entries_no_delete;
                DELETE FROM audit_entries WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", e1.Id);
            cmd.ExecuteNonQuery();
        }

        var copyLog = new SqliteAuditLog(copyDb, TimeProvider.System);
        Assert.True(originalLog.VerifyChain());
        Assert.False(copyLog.VerifyChain());
    }

    [Fact]
    public async Task AuditEntries_SqliteImmutabilityTriggers_RejectTargetedAndBulkUpdateAndDelete()
    {
        var db = CreateDatabase("triggers.db");
        var log = new SqliteAuditLog(db, new SteppingClock(new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero)));

        var e1 = await log.AppendAsync(Draft("alice@exemple.org", "Ajout d'adhésion", "APP-A", "Succès"));
        var e2 = await log.AppendAsync(Draft("bob@exemple.org", "Retrait d'adhésion", "APP-B", "Échec"));

        using var connection = db.Open();

        using (var targetedUpdate = connection.CreateCommand())
        {
            targetedUpdate.CommandText = "UPDATE audit_entries SET reason = 'falsifié' WHERE id = $id";
            targetedUpdate.Parameters.AddWithValue("$id", e1.Id);
            var ex = Assert.Throws<SqliteException>(() => targetedUpdate.ExecuteNonQuery());
            Assert.Contains("immuable", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        using (var bulkUpdate = connection.CreateCommand())
        {
            bulkUpdate.CommandText = "UPDATE audit_entries SET result = 'Succès'";
            var ex = Assert.Throws<SqliteException>(() => bulkUpdate.ExecuteNonQuery());
            Assert.Contains("immuable", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        using (var targetedDelete = connection.CreateCommand())
        {
            targetedDelete.CommandText = "DELETE FROM audit_entries WHERE id = $id";
            targetedDelete.Parameters.AddWithValue("$id", e2.Id);
            var ex = Assert.Throws<SqliteException>(() => targetedDelete.ExecuteNonQuery());
            Assert.Contains("immuable", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        using (var bulkDelete = connection.CreateCommand())
        {
            bulkDelete.CommandText = "DELETE FROM audit_entries";
            var ex = Assert.Throws<SqliteException>(() => bulkDelete.ExecuteNonQuery());
            Assert.Contains("immuable", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        var snapshot = await log.SnapshotAsync();
        Assert.Equal(2, snapshot.Count);
        Assert.Equal(e1.Reason, snapshot[0].Reason);
        Assert.Equal(e2.Result, snapshot[1].Result);
        Assert.True(log.VerifyChain());
    }

    // -------------------------------------------------------------------------
    // 2. Export CSV sécurisé (Formula Injection), pagination 50/page et filtres
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("=CMD|' /C calc'!A0", "\"'=CMD|' /C calc'!A0\"")]
    [InlineData("+1+1", "\"'+1+1\"")]
    [InlineData("-2+3+cmd|' /C calc'!A0", "\"'-2+3+cmd|' /C calc'!A0\"")]
    [InlineData("@SUM(1+1)*cmd|' /C calc'!A0", "\"'@SUM(1+1)*cmd|' /C calc'!A0\"")]
    [InlineData("\tpayload-tab", "\"'\tpayload-tab\"")]
    [InlineData("\t=1+1", "\"'\t=1+1\"")]
    [InlineData("\npayload-lf", "\"'\npayload-lf\"")]
    [InlineData("\n=1+1", "\"'\n=1+1\"")]
    [InlineData("\rpayload-cr", "\"'\rpayload-cr\"")]
    [InlineData("\r\n+CMD()", "\"'\r\n+CMD()\"")]
    [InlineData("   =HYPERLINK(\"http://evil\")", "\"'   =HYPERLINK(\"\"http://evil\"\")\"")]
    [InlineData("  +SUM(A1:A2)", "\"'  +SUM(A1:A2)\"")]
    [InlineData("  -100", "\"'  -100\"")]
    [InlineData("  @import", "\"'  @import\"")]
    public void AuditCsv_NeutralizesAllFormulaInjectionPrefixes_IncludingTabAndNewlines(
        string maliciousValue,
        string expectedCell)
    {
        var entry = new AuditEntry(
            "id-formula",
            new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero),
            maliciousValue,
            "Ajout d'adhésion",
            "APP-Test",
            null,
            "cible@exemple.org",
            null,
            "absent",
            "membre",
            maliciousValue,
            "Succès",
            maliciousValue,
            "GENESE",
            "hash-1");

        var csv = AuditCsv.Build([entry]);

        Assert.Contains(expectedCell, csv, StringComparison.Ordinal);
        // Vérifie que la cellule brute non neutralisée n'apparaît jamais en début de champ.
        var unescapedRawCell = $"\"{maliciousValue.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        Assert.DoesNotContain(unescapedRawCell, csv, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("=CMD|' /C calc'!A0", "'=CMD|' /C calc'!A0")]
    [InlineData("+1+1", "'+1+1")]
    [InlineData("-1+1", "'-1+1")]
    [InlineData("@SUM(A1:A2)", "'@SUM(A1:A2)")]
    [InlineData("\tpayload-tab", "'\tpayload-tab")]
    [InlineData("\t=1+1", "'\t=1+1")]
    [InlineData("\npayload-lf", "\"'\npayload-lf\"")]
    [InlineData("\rpayload-cr", "\"'\rpayload-cr\"")]
    [InlineData("\r\n=1+1", "\"'\r\n=1+1\"")]
    [InlineData("  =1+1", "'  =1+1")]
    public void AccessReviewCsv_NeutralizesAllFormulaInjectionPrefixes_AcrossReviewAndDecisionFields(
        string maliciousValue,
        string expectedFragment)
    {
        var review = new AccessReviewSummary(
            "rev-qa-5",
            maliciousValue,
            "Périmètre QA",
            "owner@exemple.org",
            new DateTimeOffset(2026, 12, 31, 23, 59, 0, TimeSpan.Zero),
            "En cours",
            1, 1, 0, 0);

        var decision = new AccessReviewDecisionItem(
            "dec-qa-5",
            "rev-qa-5",
            "membre@exemple.org",
            "Membre QA",
            "ENTRA-Sensible",
            AccessReviewDecisionKind.Approved,
            maliciousValue,
            "owner@exemple.org",
            new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero));

        var csv = AccessReviewCsv.Build(review, [decision]);
        var dataSection = csv[(csv.IndexOf('\n') + 1)..];

        Assert.Contains(expectedFragment, dataSection, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuditQueryPage_PaginatesAt50RowsPerPage_WithAccurateTotalsAndClamping()
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var log = new SqliteAuditLog(CreateDatabase("pagination.db"), clock);

        const int totalEntries = 123;
        var expectedFailures = 0;
        for (var i = 1; i <= totalEntries; i++)
        {
            var result = (i % 5) switch
            {
                0 => "Échec",
                3 => "Refus",
                _ => "Succès"
            };
            if (result is "Échec" or "Refus")
            {
                expectedFailures++;
            }

            await log.AppendAsync(Draft($"acteur-{i:D3}@exemple.org", "Ajout d'adhésion", $"APP-{i % 3}", result));
        }

        var page1 = await log.QueryPageAsync(new AuditFilter(), page: 1, pageSize: 50);
        var page2 = await log.QueryPageAsync(new AuditFilter(), page: 2, pageSize: 50);
        var page3 = await log.QueryPageAsync(new AuditFilter(), page: 3, pageSize: 50);
        var clampedLow = await log.QueryPageAsync(new AuditFilter(), page: 0, pageSize: 50);
        var clampedHigh = await log.QueryPageAsync(new AuditFilter(), page: 99, pageSize: 50);

        Assert.Equal(totalEntries, page1.Total);
        Assert.Equal(expectedFailures, page1.FailureCount);
        Assert.Equal(totalEntries - expectedFailures, page1.SuccessCount);
        Assert.Equal(3, page1.PageCount);
        Assert.Equal(50, page1.PageSize);

        Assert.Equal(50, page1.Entries.Count);
        Assert.Equal(1, page1.Page);
        Assert.Equal(50, page2.Entries.Count);
        Assert.Equal(2, page2.Page);
        Assert.Equal(23, page3.Entries.Count);
        Assert.Equal(3, page3.Page);

        Assert.Equal(1, clampedLow.Page);
        Assert.Equal(3, clampedHigh.Page);
        Assert.Equal(23, clampedHigh.Entries.Count);

        var allReturned = page1.Entries.Concat(page2.Entries).Concat(page3.Entries).ToList();
        Assert.Equal(totalEntries, allReturned.Select(e => e.Id).Distinct().Count());
        // Tri décroissant (plus récent au plus ancien).
        for (var i = 1; i < allReturned.Count; i++)
        {
            Assert.True(allReturned[i - 1].Timestamp >= allReturned[i].Timestamp);
        }
    }

    [Fact]
    public async Task AuditQuery_FiltersByActorGroupDateRangeActionResult_NonUtcOffsetsAndLikeWildcards()
    {
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
        var sqliteLog = new SqliteAuditLog(CreateDatabase("filters.db"), clock);
        var memoryLog = new InMemoryAuditLog(clock);

        async Task AppendBothAsync(DateTimeOffset at, AuditDraft draft)
        {
            clock.Set(at);
            await sqliteLog.AppendAsync(draft);
            await memoryLog.AppendAsync(draft);
        }

        await AppendBothAsync(
            new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero),
            Draft("alice.martin@exemple.org", "Ajout d'adhésion", "APP-Finances", "Succès"));
        await AppendBothAsync(
            new DateTimeOffset(2026, 12, 6, 15, 30, 0, TimeSpan.Zero),
            Draft("bob.tremblay@exemple.org", "Retrait d'adhésion", "APP-RH_100%", "Échec"));
        await AppendBothAsync(
            new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero), // 2026-12-06 21:00 -05:00
            Draft("alice.martin@exemple.org", "Activation PIM", "APP-TI", "Refus"));

        foreach (IAuditLog log in new IAuditLog[] { sqliteLog, memoryLog })
        {
            // Acteur (insensible à la casse, sous-chaîne)
            var byActor = await log.QueryAsync(new AuditFilter(Actor: "ALICE"), 0);
            Assert.Equal(2, byActor.Count);

            // Groupe + échappement des métacaractères LIKE (% et _)
            var byWildcardGroup = await log.QueryAsync(new AuditFilter(GroupName: "RH_100%"), 0);
            Assert.Single(byWildcardGroup);
            Assert.Equal("APP-RH_100%", byWildcardGroup[0].GroupName);

            // Action
            var byAction = await log.QueryAsync(new AuditFilter(Action: "Activation"), 0);
            Assert.Single(byAction);

            // Résultat
            var byResult = await log.QueryAsync(new AuditFilter(Result: "Refus"), 0);
            Assert.Single(byResult);

            // Plage de dates avec fuseau non-UTC (-05:00) :
            // [2026-12-06 20:00 -05:00 (= 2026-12-07 01:00Z), 2026-12-06 22:00 -05:00 (= 2026-12-07 03:00Z))
            // doit capturer uniquement l'entrée du 2026-12-07 02:00Z.
            var fromEst = new DateTimeOffset(2026, 12, 6, 20, 0, 0, TimeSpan.FromHours(-5));
            var toEst = new DateTimeOffset(2026, 12, 6, 22, 0, 0, TimeSpan.FromHours(-5));
            var byNonUtcRange = await log.QueryAsync(new AuditFilter(From: fromEst, ToExclusive: toEst), 0);
            Assert.Single(byNonUtcRange);
            Assert.Equal("Activation PIM", byNonUtcRange[0].Action);

            // Filtre combiné (acteur + groupe + résultat + plage)
            var combined = await log.QueryPageAsync(
                new AuditFilter(
                    Actor: "alice",
                    GroupName: "APP-Finances",
                    From: new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero),
                    ToExclusive: new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero),
                    Action: "Ajout",
                    Result: "Succès"),
                page: 1,
                pageSize: 50);
            Assert.Equal(1, combined.Total);
            Assert.Single(combined.Entries);
        }
    }

    [Fact]
    public async Task AuditExportEndpoint_ReturnsUtf8BomCsvWithFiltersAndEnforcesAuditorRbac()
    {
        using var auditor = await host.CreateAuthenticatedClientAsync("auditeur");
        using var response = await auditor.GetAsync("/audit/export.csv");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("text/csv", response.Content.Headers.ContentType?.MediaType, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("journal-audit-", response.Content.Headers.ContentDisposition?.FileNameStar
            ?? response.Content.Headers.ContentDisposition?.FileName ?? "", StringComparison.OrdinalIgnoreCase);

        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length >= 3);
        Assert.Equal(0xEF, bytes[0]);
        Assert.Equal(0xBB, bytes[1]);
        Assert.Equal(0xBF, bytes[2]);

        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.StartsWith("Horodatage UTC;Acteur;Action;Groupe;", text, StringComparison.Ordinal);

        // Filtre restrictif ne correspondant à aucun événement → en-tête seul.
        using var filtered = await auditor.GetAsync("/audit/export.csv?acteur=introuvable-qa-iter5&du=2020-01-01&au=2020-01-02");
        Assert.Equal(HttpStatusCode.OK, filtered.StatusCode);
        var filteredBytes = await filtered.Content.ReadAsByteArrayAsync();
        var filteredText = Encoding.UTF8.GetString(filteredBytes, 3, filteredBytes.Length - 3);
        var lines = filteredText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Single(lines);

        // RBAC : seul Auditeur peut exporter /audit/export.csv.
        foreach (var forbiddenPersona in new[] { "demandeur", "approbateur", "proprietaire" })
        {
            using var client = await host.CreateAuthenticatedClientAsync(forbiddenPersona);
            using var denied = await client.GetAsync("/audit/export.csv");
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
    }

    [Fact]
    public async Task AuditPage_ExposesRefusOutcomeFilterOption_AndExportEndpointAcceptsRefusFilter()
    {
        using var auditor = await host.CreateAuthenticatedClientAsync("auditeur");

        using var pageResponse = await auditor.GetAsync("/audit");
        Assert.Equal(HttpStatusCode.OK, pageResponse.StatusCode);
        var html = await pageResponse.Content.ReadAsStringAsync();

        Assert.Contains("id=\"audit-result\"", html, StringComparison.Ordinal);
        Assert.Contains("<option value=\"Refus\"", html, StringComparison.Ordinal);
        Assert.Contains("Exporter CSV", html, StringComparison.Ordinal);

        using var exportResponse = await auditor.GetAsync("/audit/export.csv?resultat=Refus");
        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        var bytes = await exportResponse.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length >= 3);
        var csv = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.StartsWith("Horodatage UTC;Acteur;Action;Groupe;", csv, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 3. Émission SIEM (CompositeSiemEmitter)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task CompositeSiemEmitter_WritesDailyJsonlRotatesByUtcDateAndCleansOldFiles()
    {
        var siemDir = Path.Combine(_root, "siem-daily");
        Directory.CreateDirectory(siemDir);

        // Fichier expiré (> 7 jours) et fichier encore dans la rétention.
        var expiredFile = Path.Combine(siemDir, "siem-20261120.jsonl");
        var retainedFile = Path.Combine(siemDir, "siem-20261205.jsonl");
        var unrelatedFile = Path.Combine(siemDir, "notes.txt");
        File.WriteAllText(expiredFile, "{}\n");
        File.WriteAllText(retainedFile, "{}\n");
        File.WriteAllText(unrelatedFile, "keep");

        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 7, 23, 50, 0, TimeSpan.Zero));
        var httpCalled = false;
        var handler = new FaultingHttpMessageHandler(_ =>
        {
            httpCalled = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var emitter = new CompositeSiemEmitter(
            new HttpClient(handler),
            Options.Create(new SiemOptions
            {
                Enabled = true,
                FilePath = siemDir,
                RetainedDays = 7,
                WebhookUrl = null
            }),
            clock,
            NullLogger<CompositeSiemEmitter>.Instance);

        await emitter.EmitAsync(CreateSiemEvent("SIEM-DAY1-A", clock.GetUtcNow()));
        await emitter.EmitAsync(CreateSiemEvent("SIEM-DAY1-B", clock.GetUtcNow()));

        clock.Set(new DateTimeOffset(2026, 12, 8, 0, 15, 0, TimeSpan.Zero));
        await emitter.EmitAsync(CreateSiemEvent("SIEM-DAY2-A", clock.GetUtcNow()));

        Assert.False(httpCalled);
        Assert.False(File.Exists(expiredFile));
        Assert.True(File.Exists(retainedFile));
        Assert.True(File.Exists(unrelatedFile));

        var day1File = Path.Combine(siemDir, "siem-20261207.jsonl");
        var day2File = Path.Combine(siemDir, "siem-20261208.jsonl");
        Assert.True(File.Exists(day1File));
        Assert.True(File.Exists(day2File));

        var day1Lines = File.ReadAllLines(day1File);
        Assert.Equal(2, day1Lines.Length);
        var parsed1 = JsonSerializer.Deserialize<SiemEvent>(day1Lines[0], WebJsonOptions);
        var parsed2 = JsonSerializer.Deserialize<SiemEvent>(day1Lines[1], WebJsonOptions);
        Assert.Equal("SIEM-DAY1-A", parsed1?.EventId);
        Assert.Equal("SIEM-DAY1-B", parsed2?.EventId);

        var day2Lines = File.ReadAllLines(day2File);
        Assert.Single(day2Lines);
        var parsed3 = JsonSerializer.Deserialize<SiemEvent>(day2Lines[0], WebJsonOptions);
        Assert.Equal("SIEM-DAY2-A", parsed3?.EventId);
    }

    [Fact]
    public async Task CompositeSiemEmitter_WhenDisabled_WritesNothingAndSkipsWebhook()
    {
        var siemDir = Path.Combine(_root, "siem-disabled");
        var webhookCalls = 0;
        var handler = new FaultingHttpMessageHandler(_ =>
        {
            webhookCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var emitter = new CompositeSiemEmitter(
            new HttpClient(handler),
            Options.Create(new SiemOptions
            {
                Enabled = false,
                FilePath = siemDir,
                WebhookUrl = "https://siem.example.invalid/events"
            }),
            new SteppingClock(new DateTimeOffset(2026, 12, 7, 16, 0, 0, TimeSpan.Zero)),
            NullLogger<CompositeSiemEmitter>.Instance);

        await emitter.EmitAsync(CreateSiemEvent("SIEM-DISABLED", new DateTimeOffset(2026, 12, 7, 16, 0, 0, TimeSpan.Zero)));

        Assert.Equal(0, webhookCalls);
        Assert.False(Directory.Exists(siemDir));
    }

    [Theory]
    [InlineData("http-500")]
    [InlineData("network-error")]
    [InlineData("timeout")]
    public async Task CompositeSiemEmitter_WhenWebhookFailsOrTimesOut_LocalJsonlStillRecordsEventWithoutThrowing(
        string failureMode)
    {
        var siemDir = Path.Combine(_root, $"siem-fault-{failureMode}");
        var now = new DateTimeOffset(2026, 12, 7, 16, 30, 0, TimeSpan.Zero);
        var attempts = 0;

        var handler = new FaultingHttpMessageHandler(async ct =>
        {
            attempts++;
            switch (failureMode)
            {
                case "http-500":
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                case "network-error":
                    throw new HttpRequestException("Connexion refusée vers le SIEM distant.");
                case "timeout":
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                default:
                    throw new InvalidOperationException(failureMode);
            }
        });

        using var httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMilliseconds(100)
        };

        var emitter = new CompositeSiemEmitter(
            httpClient,
            Options.Create(new SiemOptions
            {
                Enabled = true,
                FilePath = siemDir,
                WebhookUrl = "https://siem.example.invalid/ingest",
                WebhookBearerToken = "secret-token"
            }),
            new SteppingClock(now),
            NullLogger<CompositeSiemEmitter>.Instance);

        var eventId = $"SIEM-FAULT-{failureMode}";
        var exception = await Record.ExceptionAsync(() => emitter.EmitAsync(CreateSiemEvent(eventId, now)));

        Assert.Null(exception);
        Assert.Equal(1, attempts);

        var file = Path.Combine(siemDir, "siem-20261207.jsonl");
        Assert.True(File.Exists(file));
        var lines = File.ReadAllLines(file);
        Assert.Single(lines);
        var parsed = JsonSerializer.Deserialize<SiemEvent>(lines[0], WebJsonOptions);
        Assert.Equal(eventId, parsed?.EventId);
    }

    [Fact]
    public async Task CompositeSiemEmitter_WebhookTimeoutDoesNotBreakMainEntraOperationOrAuditChain()
    {
        var siemDir = Path.Combine(_root, "siem-entra-resilience");
        var clock = new SteppingClock(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        var auditLog = new SqliteAuditLog(CreateDatabase("siem-resilience.db"), clock);

        var timeoutHandler = new FaultingHttpMessageHandler(async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var httpClient = new HttpClient(timeoutHandler)
        {
            Timeout = TimeSpan.FromMilliseconds(100)
        };

        var siem = new CompositeSiemEmitter(
            httpClient,
            Options.Create(new SiemOptions
            {
                Enabled = true,
                FilePath = siemDir,
                WebhookUrl = "https://siem.example.invalid/slow-endpoint"
            }),
            clock,
            NullLogger<CompositeSiemEmitter>.Instance);

        var entraService = new EntraGovernanceService(
            new DemoEntraConnector(),
            siem,
            auditLog,
            new FixedUserAccessor(new CurrentUserContext(
                "sophie.gagnon@exemple.org",
                "Sophie Gagnon",
                "SG",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AppRoles.Owner },
                new HashSet<string>(StringComparer.OrdinalIgnoreCase))),
            Options.Create(new EntraOptions
            {
                Mode = EntraMode.Demo,
                WritesEnabled = true,
                MaxActivationHours = 8
            }),
            clock);

        var eligibilities = await entraService.ListPimEligibilitiesAsync("sophie.gagnon@exemple.org");
        Assert.NotEmpty(eligibilities);

        var result = await entraService.RequestPimActivationAsync(
            new PimActivationRequest(
                eligibilities[0].RoleDefinitionId,
                eligibilities[0].RoleDisplayName,
                "sophie.gagnon@exemple.org",
                "Intervention planifiée de maintenance",
                "CHG-2026-5001",
                MfaConfirmed: true,
                DurationHours: 2));

        Assert.True(result.Succeeded, result.Message);
        Assert.True(auditLog.VerifyChain());
        Assert.Single(await auditLog.SnapshotAsync());

        var jsonlFile = Path.Combine(siemDir, "siem-20261207.jsonl");
        Assert.True(File.Exists(jsonlFile));
        var lines = File.ReadAllLines(jsonlFile);
        Assert.Single(lines);
        Assert.Contains("CHG-2026-5001", lines[0], StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private SqliteDatabase CreateDatabase(string fileName)
    {
        Directory.CreateDirectory(_root);
        var db = new SqliteDatabase(Path.Combine(_root, fileName));
        db.Initialize();
        return db;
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
        "cible@exemple.org",
        "CN=Cible,OU=Utilisateurs,DC=test",
        "absent",
        "membre",
        "Motif QA Itération 5.",
        result,
        "Détail QA.");

    private static SiemEvent CreateSiemEvent(string eventId, DateTimeOffset timestamp) => new(
        eventId,
        timestamp,
        "High",
        "PrivilegedAccess",
        "Activation PIM",
        "sophie.tremblay@exemple.org",
        "sophie.tremblay@exemple.org",
        "Application Administrator",
        "INC-2026-900",
        "Succeeded",
        "Activation temporaire 2h");

    private sealed class SteppingClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _current = start;

        public void Set(DateTimeOffset value) => _current = value;

        public override DateTimeOffset GetUtcNow()
        {
            var value = _current;
            _current = _current.AddSeconds(1);
            return value;
        }
    }

    private sealed class FaultingHttpMessageHandler(
        Func<CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => responder(cancellationToken);
    }

    private sealed class FixedUserAccessor(CurrentUserContext user) : ICurrentUserAccessor
    {
        public Task<CurrentUserContext?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<CurrentUserContext?>(user);
    }
}
