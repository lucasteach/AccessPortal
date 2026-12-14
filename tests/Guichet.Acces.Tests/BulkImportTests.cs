using System.Text;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Application.Directory;
using Guichet.Acces.Application.Imports;
using Guichet.Acces.Application.Security;
using Guichet.Acces.Infrastructure.Auditing;
using Guichet.Acces.Infrastructure.Persistence;
using Microsoft.Extensions.Options;

namespace Guichet.Acces.Tests;

public sealed class BulkImportTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 21, 14, 0, 0, TimeSpan.Zero);
    private static readonly CurrentUserContext Owner = new(
        "sophie.gagnon@exemple.org",
        "Sophie Gagnon",
        "SG",
        new HashSet<string> { AppRoles.Owner },
        new HashSet<string> { "APP-Test" });

    [Fact]
    public void CsvParser_AcceptsSemicolonBomAndQuotedComma()
    {
        var content = "\uFEFFaction;groupe;membre;motif\r\n"
                      + "ajouter;APP-Test;pascale.leclerc;\"Besoin, urgent\"\r\n"
                      + "retirer;APP-Test;amina.benali;Fin de mission\r\n";

        var parsed = BulkImportCsv.Parse(content);

        Assert.NotNull(parsed.Document);
        Assert.Equal(';', parsed.Document.Delimiter);
        Assert.Equal(2, parsed.Document.Records.Count);
        Assert.Equal("Besoin, urgent", parsed.Document.Records[0].Fields[3]);
    }

    [Fact]
    public void CsvParser_RejectsMissingHeader()
    {
        var parsed = BulkImportCsv.Parse("pascale.leclerc,APP-Test");

        Assert.Null(parsed.Document);
        Assert.Contains("En-tête invalide", parsed.Error);
    }

    [Fact]
    public void CsvParser_RejectsUnclosedQuote()
    {
        var parsed = BulkImportCsv.Parse("action,groupe,membre,motif\najouter,APP-Test,pascale.leclerc,\"Motif");

        Assert.Null(parsed.Document);
        Assert.Contains("guillemet", parsed.Error);
    }

    [Fact]
    public async Task Simulate_ValidRows_DoesNotWriteOrAudit()
    {
        var writer = new FakeWriter();
        var audit = new FakeAuditLog();
        var service = CreateService(writer: writer, audit: audit);

        var plan = await service.SimulateAsync("lot.csv", Csv(
            "ajouter,APP-Test,pascale.leclerc,Ajout temporaire",
            "retirer,APP-Test,amina.benali,Fin de mission"));

        Assert.True(plan.CanExecute);
        Assert.Equal(2, plan.ValidCount);
        Assert.Equal(0, plan.InvalidCount);
        Assert.Equal(BulkImportAction.Add, plan.Rows[0].Action);
        Assert.Equal("Pascale Leclerc", plan.Rows[0].MemberDisplayName);
        Assert.Empty(writer.Calls);
        Assert.Empty(audit.Drafts);
    }

    [Fact]
    public async Task Simulate_FlagsUnknownMemberAlreadyMemberAndSelfAdd()
    {
        var service = CreateService();

        var plan = await service.SimulateAsync("lot.csv", Csv(
            "ajouter,APP-Test,inconnu,Compte inconnu",
            "ajouter,APP-Test,amina.benali,Déjà membre",
            "ajouter,APP-Test,sophie.gagnon,Auto-ajout"));

        Assert.False(plan.CanExecute);
        Assert.Equal(3, plan.InvalidCount);
        Assert.Contains("Aucun compte", plan.Rows[0].Message);
        Assert.Contains("déjà membre", plan.Rows[1].Message);
        Assert.Contains("s'ajouter", plan.Rows[2].Message);
    }

    [Fact]
    public async Task Simulate_FlagsRemoveWhenMemberAbsent()
    {
        var service = CreateService();

        var plan = await service.SimulateAsync("lot.csv", Csv(
            "retirer,APP-Test,pascale.leclerc,Pas membre"));

        Assert.False(plan.CanExecute);
        Assert.Contains("n'est pas membre", plan.Rows[0].Message);
    }

    [Fact]
    public async Task Simulate_MarksBothDuplicateRowsInvalid()
    {
        var service = CreateService();

        var plan = await service.SimulateAsync("lot.csv", Csv(
            "ajouter,APP-Test,pascale.leclerc,Ajout",
            "retirer,APP-Test,pascale.leclerc,Conflit"));

        Assert.False(plan.CanExecute);
        Assert.Equal(2, plan.InvalidCount);
        Assert.Contains("Doublon", plan.Rows[0].Message);
        Assert.Contains("Doublon", plan.Rows[1].Message);
    }

    [Fact]
    public async Task Simulate_RejectsNonOwnerAndDisabledWrites()
    {
        var approver = Owner with
        {
            Email = "approver@example.org",
            DisplayName = "Approbateur",
            Roles = new HashSet<string> { AppRoles.Approver },
            ManagedGroups = new HashSet<string> { "APP-Test" }
        };

        var approverPlan = await CreateService(user: approver)
            .SimulateAsync("lot.csv", Csv("ajouter,APP-Test,pascale.leclerc,Ajout"));

        var disabledPlan = await CreateService(writesEnabled: false)
            .SimulateAsync("lot.csv", Csv("ajouter,APP-Test,pascale.leclerc,Ajout"));

        Assert.Contains("propriétaire", approverPlan.Error);
        Assert.Contains("désactivées", disabledPlan.Error);
    }

    [Fact]
    public async Task Simulate_EnforcesRowLimit()
    {
        var service = CreateService(importOptions: new ImportOptions { MaxRows = 1 });

        var plan = await service.SimulateAsync("lot.csv", Csv(
            "ajouter,APP-Test,pascale.leclerc,Ajout",
            "ajouter,APP-Test,nadia.cisse,Ajout"));

        Assert.Contains("plus de 1 lignes", plan.Error);
    }

    [Fact]
    public async Task Execute_AppliesAllRowsAndAuditsEachOperation()
    {
        var writer = new FakeWriter();
        var audit = new FakeAuditLog();
        var cache = new FakeCacheInvalidator();
        var service = CreateService(writer: writer, audit: audit, cache: cache);

        var execution = await service.ExecuteAsync("lot.csv", Csv(
            "ajouter,APP-Test,pascale.leclerc,Ajout temporaire",
            "retirer,APP-Test,amina.benali,Fin de mission"));

        Assert.True(execution.Succeeded);
        Assert.Equal(2, execution.AppliedCount);
        Assert.Equal(0, execution.RolledBackCount);
        Assert.Contains(writer.Members("APP-Test"), member => member == "pascale.leclerc");
        Assert.DoesNotContain(writer.Members("APP-Test"), member => member == "amina.benali");
        Assert.Equal(3, audit.Drafts.Count);
        Assert.Equal(1, cache.Invalidations);
        Assert.Contains(audit.Drafts, draft => draft.Action == "Import CSV" && draft.Result == "succès");
    }

    [Fact]
    public async Task Execute_RollsBackAppliedRowsWhenLaterWriteFails()
    {
        var writer = new FakeWriter { FailOnMember = "nadia.cisse" };
        var audit = new FakeAuditLog();
        var cache = new FakeCacheInvalidator();
        var service = CreateService(writer: writer, audit: audit, cache: cache);

        var execution = await service.ExecuteAsync("lot.csv", Csv(
            "ajouter,APP-Test,pascale.leclerc,Premier ajout",
            "ajouter,APP-Test,nadia.cisse,Second ajout"));

        Assert.False(execution.Succeeded);
        Assert.Equal(1, execution.AppliedCount);
        Assert.Equal(1, execution.RolledBackCount);
        Assert.DoesNotContain(writer.Members("APP-Test"), member => member == "pascale.leclerc");
        Assert.Contains(audit.Drafts, draft => draft.Action.Contains("compensation"));
        Assert.Equal(1, cache.Invalidations);
    }

    [Fact]
    public async Task Execute_RejectsInvalidPlanWithoutWriting()
    {
        var writer = new FakeWriter();
        var service = CreateService(writer: writer);

        var execution = await service.ExecuteAsync("lot.csv", Csv(
            "ajouter,APP-Test,inconnu,Compte inconnu"));

        Assert.False(execution.Succeeded);
        Assert.Equal(0, execution.AppliedCount);
        Assert.Empty(writer.Calls);
    }

    [Fact]
    public async Task Simulate_SemicolonFormat_ValidatesAllRowsWithoutWriting()
    {
        var writer = new FakeWriter();
        var audit = new FakeAuditLog();
        var service = CreateService(writer: writer, audit: audit);

        var csv = "action;groupe;membre;motif\n"
                  + "ajouter;APP-Test;pascale.leclerc;Ajout initial\n"
                  + "retirer;APP-Test;amina.benali;Fin de mandat\n"
                  + "ajouter;APP-Test;inconnu;Compte absent\n";

        var plan = await service.SimulateAsync("lot-semicolon.csv", csv);

        Assert.Null(plan.Error);
        Assert.False(plan.CanExecute);
        Assert.Equal(3, plan.Rows.Count);
        Assert.Equal(2, plan.ValidCount);
        Assert.Equal(1, plan.InvalidCount);
        Assert.Empty(writer.Calls);
        Assert.Empty(audit.Drafts);
    }

    [Fact]
    public async Task Simulate_EnforcesDefault500RowLimit()
    {
        var service = CreateService();

        var exact500 = new StringBuilder("action;groupe;membre;motif\n");
        for (var i = 1; i <= 500; i++)
        {
            exact500.Append($"ajouter;APP-Test;membre{i};Motif {i}\n");
        }

        var plan500 = await service.SimulateAsync("500-lignes.csv", exact500.ToString());
        Assert.Null(plan500.Error);
        Assert.Equal(500, plan500.Rows.Count);

        exact500.Append("ajouter;APP-Test;membre501;Motif 501\n");
        var plan501 = await service.SimulateAsync("501-lignes.csv", exact500.ToString());
        Assert.False(plan501.CanExecute);
        Assert.NotNull(plan501.Error);
        Assert.Contains("plus de 500 lignes", plan501.Error);
        Assert.Empty(plan501.Rows);
    }

    [Fact]
    public async Task Simulate_EnforcesDefault1MbFileSizeLimit()
    {
        var service = CreateService();
        var header = "action;groupe;membre;motif\n";
        var oversizedReason = new string('a', 1_048_576);
        var oversizedCsv = $"{header}ajouter;APP-Test;pascale.leclerc;{oversizedReason}\n";

        Assert.True(Encoding.UTF8.GetByteCount(oversizedCsv) > 1_048_576);

        var oversizedPlan = await service.SimulateAsync("trop-gros.csv", oversizedCsv);

        Assert.False(oversizedPlan.CanExecute);
        Assert.NotNull(oversizedPlan.Error);
        Assert.Contains("taille maximale", oversizedPlan.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("1024 Ko", oversizedPlan.Error);
        Assert.Empty(oversizedPlan.Rows);

        var maxReasonLength = 1_048_576 - Encoding.UTF8.GetByteCount($"{header}ajouter;APP-Test;pascale.leclerc;\n");
        var exact1MbCsv = $"{header}ajouter;APP-Test;pascale.leclerc;{new string('a', maxReasonLength)}\n";
        Assert.Equal(1_048_576, Encoding.UTF8.GetByteCount(exact1MbCsv));

        var exactPlan = await service.SimulateAsync("exact-1mo.csv", exact1MbCsv);
        Assert.Null(exactPlan.Error);
        Assert.True(exactPlan.CanExecute);
        Assert.Equal(1, exactPlan.ValidCount);
    }

    [Fact]
    public async Task Simulate_FlagsInvalidActionMissingFieldsAndOutOfScopeGroup()
    {
        var otherOwner = new CurrentUserContext(
            "autre.proprietaire@exemple.org",
            "Autre Propriétaire",
            "AP",
            new HashSet<string> { AppRoles.Owner },
            new HashSet<string> { "APP-Test" });
        var writer = new FakeWriter();

        var plan = await CreateService(writer: writer, user: otherOwner).SimulateAsync(
            "erreurs.csv",
            "action;groupe;membre;motif\n"
            + "modifier;APP-Test;pascale.leclerc;Action inconnue\n"
            + "ajouter;APP-Test;pascale.leclerc;\n"
            + "ajouter;APP-HorsPerimetre;pascale.leclerc;Groupe inconnu\n"
            + "ajouter;APP-Test;pascale.leclerc;Mauvais managedBy\n");

        Assert.False(plan.CanExecute);
        Assert.Equal(4, plan.InvalidCount);
        Assert.Contains("Action invalide", plan.Rows[0].Message);
        Assert.Contains("motif sont requis", plan.Rows[1].Message);
        Assert.Contains("périmètre", plan.Rows[2].Message);
        Assert.Contains("propriétaire", plan.Rows[3].Message);
        Assert.Empty(writer.Calls);
    }

    [Theory]
    [InlineData(AppRoles.Requester)]
    [InlineData(AppRoles.Approver)]
    [InlineData(AppRoles.Auditor)]
    public async Task SimulateAndExecute_StrictlyRejectNonOwnerRoles(string role)
    {
        var user = new CurrentUserContext(
            $"{role.ToLowerInvariant()}@exemple.org",
            $"Utilisateur {role}",
            "UR",
            new HashSet<string> { role },
            new HashSet<string> { "APP-Test" });
        var writer = new FakeWriter();
        var audit = new FakeAuditLog();
        var service = CreateService(writer: writer, audit: audit, user: user);
        var csv = "action;groupe;membre;motif\najouter;APP-Test;pascale.leclerc;Tentative\n";

        var plan = await service.SimulateAsync("lot.csv", csv);
        Assert.Empty(audit.Drafts);

        var execution = await service.ExecuteAsync("lot.csv", csv);

        Assert.False(plan.CanExecute);
        Assert.Contains("propriétaire", plan.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(execution.Succeeded);
        Assert.Equal(0, execution.AppliedCount);
        Assert.Empty(writer.Calls);
        var refusal = Assert.Single(audit.Drafts);
        Assert.Equal("Import CSV", refusal.Action);
        Assert.Equal("refus", refusal.Result);
        Assert.Equal(user.Email, refusal.Actor);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    [InlineData("action;groupe;membre;motif\n")]
    public async Task Simulate_HeaderOnlyOrEmptyCsv_CannotExecute(string content)
    {
        var writer = new FakeWriter();
        var service = CreateService(writer: writer);

        var plan = await service.SimulateAsync("vide.csv", content);
        var execution = await service.ExecuteAsync("vide.csv", content);

        Assert.False(plan.CanExecute);
        Assert.False(execution.Succeeded);
        Assert.Equal(0, execution.AppliedCount);
        Assert.Empty(writer.Calls);
    }

    [Fact]
    public async Task Execute_MixedBatchMidFailure_RollsBackInReverseOrderAndAuditsEveryStep()
    {
        var writer = new FakeWriter { FailOnMember = "nadia.cisse" };
        var audit = new FakeAuditLog();
        var cache = new FakeCacheInvalidator();
        var service = CreateService(writer: writer, audit: audit, cache: cache);

        var csv = "action;groupe;membre;motif\n"
                  + "ajouter;APP-Test;pascale.leclerc;Ajout 1\n"
                  + "retirer;APP-Test;amina.benali;Retrait 2\n"
                  + "ajouter;APP-Test;nadia.cisse;Ajout 3 qui échoue\n";

        var execution = await service.ExecuteAsync("mixte.csv", csv);

        Assert.False(execution.Succeeded);
        Assert.Equal(2, execution.AppliedCount);
        Assert.Equal(2, execution.RolledBackCount);
        Assert.Empty(execution.Notes);

        // État final AD identique à l'état initial
        Assert.DoesNotContain("pascale.leclerc", writer.Members("APP-Test"));
        Assert.Contains("amina.benali", writer.Members("APP-Test"));

        // Ordre exact des appels : add pascale, remove amina, add nadia (échec), compensation add amina, compensation remove pascale
        Assert.Equal(
            [
                "add:APP-Test:pascale.leclerc",
                "remove:APP-Test:amina.benali",
                "add:APP-Test:nadia.cisse",
                "add:APP-Test:amina.benali",
                "remove:APP-Test:pascale.leclerc"
            ],
            writer.Calls);

        // Audit complet de chaque étape : 2 succès + 1 refus + 2 compensations + 1 résumé lot refusé = 6 entrées
        Assert.Equal(6, audit.Drafts.Count);
        Assert.Equal("Import CSV — ajout", audit.Drafts[0].Action);
        Assert.Equal("succès", audit.Drafts[0].Result);
        Assert.Equal("Import CSV — retrait", audit.Drafts[1].Action);
        Assert.Equal("succès", audit.Drafts[1].Result);
        Assert.Equal("Import CSV — ajout", audit.Drafts[2].Action);
        Assert.Equal("refus", audit.Drafts[2].Result);
        Assert.Equal("Import CSV — compensation d'ajout", audit.Drafts[3].Action);
        Assert.Equal("succès", audit.Drafts[3].Result);
        Assert.Equal("amina.benali", audit.Drafts[3].Target);
        Assert.Equal("Import CSV — compensation de retrait", audit.Drafts[4].Action);
        Assert.Equal("succès", audit.Drafts[4].Result);
        Assert.Equal("pascale.leclerc", audit.Drafts[4].Target);
        Assert.Equal("Import CSV", audit.Drafts[5].Action);
        Assert.Equal("refus", audit.Drafts[5].Result);
        Assert.Equal(1, cache.Invalidations);
    }

    [Fact]
    public async Task Execute_DirectoryUnavailableMidBatch_TriggersCompensatingRollback()
    {
        var writer = new FakeWriter { ThrowUnavailableOnMember = "nadia.cisse" };
        var audit = new FakeAuditLog();
        var service = CreateService(writer: writer, audit: audit);

        var execution = await service.ExecuteAsync(
            "ldaps-down.csv",
            "action;groupe;membre;motif\n"
            + "ajouter;APP-Test;pascale.leclerc;Ajout 1\n"
            + "ajouter;APP-Test;nadia.cisse;Ajout 2\n");

        Assert.False(execution.Succeeded);
        Assert.Equal(1, execution.AppliedCount);
        Assert.Equal(1, execution.RolledBackCount);
        Assert.DoesNotContain("pascale.leclerc", writer.Members("APP-Test"));
        Assert.Contains(audit.Drafts, d => d.Action == "Import CSV — compensation de retrait" && d.Result == "succès");
    }

    [Fact]
    public async Task Execute_WhenCompensationFails_RecordsNoteAndAuditsFailedCompensation()
    {
        var writer = new FakeWriter
        {
            FailOnMember = "nadia.cisse",
            FailRemoveOnMember = "pascale.leclerc"
        };
        var audit = new FakeAuditLog();
        var service = CreateService(writer: writer, audit: audit);

        var execution = await service.ExecuteAsync(
            "rollback-fail.csv",
            "action;groupe;membre;motif\n"
            + "ajouter;APP-Test;pascale.leclerc;Ajout 1\n"
            + "ajouter;APP-Test;nadia.cisse;Ajout 2\n");

        Assert.False(execution.Succeeded);
        Assert.Equal(1, execution.AppliedCount);
        Assert.Equal(0, execution.RolledBackCount);
        Assert.Single(execution.Notes);
        Assert.Contains("compensation impossible", execution.Notes[0]);

        // La tentative de compensation échouée doit aussi figurer dans le journal d'audit
        Assert.Contains(audit.Drafts, draft =>
            draft.Action == "Import CSV — compensation de retrait"
            && draft.Target == "pascale.leclerc"
            && draft.Result == "refus");
    }

    [Fact]
    public async Task Execute_RollbackPersistsCompleteAuditChainToSqlite()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"guichet-bulk-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var dbPath = Path.Combine(tempDir, "guichet.db");
            var database = new SqliteDatabase(dbPath);
            database.Initialize();
            var clock = new FixedTimeProvider();
            var sqliteAudit = new SqliteAuditLog(database, clock);
            var writer = new FakeWriter { FailOnMember = "nadia.cisse" };
            var accessor = new FakeCurrentUserAccessor(Owner);
            var groups = new DirectoryGroupService(new FakeGroupReader(), accessor, clock);

            var service = new BulkImportService(
                groups,
                new FakeResolver(),
                writer,
                sqliteAudit,
                accessor,
                new FakeCacheInvalidator(),
                Options.Create(new DirectoryOptions { WritesEnabled = true }),
                Options.Create(new ImportOptions()),
                clock);

            var execution = await service.ExecuteAsync(
                "sqlite-rollback.csv",
                "action;groupe;membre;motif\n"
                + "ajouter;APP-Test;pascale.leclerc;Ajout 1\n"
                + "ajouter;APP-Test;nadia.cisse;Ajout 2\n");

            Assert.False(execution.Succeeded);
            Assert.Equal(1, execution.RolledBackCount);

            var reopenedAudit = new SqliteAuditLog(new SqliteDatabase(dbPath), clock);
            var entries = await reopenedAudit.SnapshotAsync();
            Assert.Equal(4, entries.Count);
            Assert.Contains(entries, entry => entry.Action == "Import CSV — compensation de retrait");
            Assert.Contains(entries, entry => entry.Action == "Import CSV" && entry.Result == "refus");
            Assert.True(reopenedAudit.VerifyChain());

            // Un ExecuteAsync refusé avant écriture (ligne invalide) est aussi audité en refus avec chaîne valide
            var invalidExec = await service.ExecuteAsync(
                "invalide.csv",
                "action;groupe;membre;motif\najouter;APP-Test;inconnu;Compte absent\n");
            Assert.False(invalidExec.Succeeded);
            var afterInvalid = await reopenedAudit.SnapshotAsync();
            Assert.Equal(5, afterInvalid.Count);
            Assert.Equal("Import CSV", afterInvalid[4].Action);
            Assert.Equal("refus", afterInvalid[4].Result);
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

    private static BulkImportService CreateService(
        FakeWriter? writer = null,
        FakeAuditLog? audit = null,
        FakeCacheInvalidator? cache = null,
        CurrentUserContext? user = null,
        bool writesEnabled = true,
        ImportOptions? importOptions = null)
    {
        var accessor = new FakeCurrentUserAccessor(user ?? Owner);
        var clock = new FixedTimeProvider();
        var reader = new FakeGroupReader();
        var groups = new DirectoryGroupService(reader, accessor, clock);

        return new BulkImportService(
            groups,
            new FakeResolver(),
            writer ?? new FakeWriter(),
            audit ?? new FakeAuditLog(),
            accessor,
            cache ?? new FakeCacheInvalidator(),
            Options.Create(new DirectoryOptions { WritesEnabled = writesEnabled }),
            Options.Create(importOptions ?? new ImportOptions()),
            clock);
    }

    private static string Csv(params string[] rows) =>
        "action,groupe,membre,motif\n" + string.Join('\n', rows) + "\n";

    private sealed class FakeGroupReader : IDirectoryGroupReader
    {
        private static readonly DirectoryMember[] Members =
        [
            new("Amina Benali", "amina.benali", "amina.benali@exemple.org", "CN=Amina Benali,OU=Users,DC=test", true),
            new("Sophie Gagnon", "sophie.gagnon", "sophie.gagnon@exemple.org", "CN=Sophie Gagnon,OU=Users,DC=test", true)
        ];

        private static readonly DirectoryGroupSummary Summary = new(
            "APP-Test",
            "CN=APP-Test,OU=Groupes,DC=test",
            "Groupe de test",
            "OU=Groupes,DC=test",
            "Sophie Gagnon",
            "sophie.gagnon",
            Members.Length,
            Now);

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

    private sealed class FakeResolver : IDirectoryMemberResolver
    {
        private static readonly Dictionary<string, DirectoryMember> Users =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["pascale.leclerc"] = new(
                    "Pascale Leclerc", "pascale.leclerc", "pascale.leclerc@exemple.org",
                    "CN=Pascale Leclerc,OU=Users,DC=test", true),
                ["nadia.cisse"] = new(
                    "Nadia Cissé", "nadia.cisse", "nadia.cisse@exemple.org",
                    "CN=Nadia Cissé,OU=Users,DC=test", true),
                ["amina.benali"] = new(
                    "Amina Benali", "amina.benali", "amina.benali@exemple.org",
                    "CN=Amina Benali,OU=Users,DC=test", true),
                ["sophie.gagnon"] = new(
                    "Sophie Gagnon", "sophie.gagnon", "sophie.gagnon@exemple.org",
                    "CN=Sophie Gagnon,OU=Users,DC=test", true)
            };

        public Task<DirectoryMember?> ResolveMemberAsync(
            string identity,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Users.GetValueOrDefault(identity));
    }

    private sealed class FakeWriter : IDirectoryMembershipWriter
    {
        private readonly Dictionary<string, List<string>> _members =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["APP-Test"] = ["amina.benali", "sophie.gagnon"]
            };

        public string? FailOnMember { get; init; }

        public string? ThrowUnavailableOnMember { get; init; }

        public string? FailRemoveOnMember { get; init; }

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

            if (memberIdentity.Equals(ThrowUnavailableOnMember, StringComparison.OrdinalIgnoreCase))
            {
                throw new DirectoryUnavailableException("Annuaire LDAPS temporairement indisponible.");
            }

            if (memberIdentity.Equals(FailOnMember, StringComparison.OrdinalIgnoreCase))
            {
                return MembershipWriteResult.Failure("Échec simulé de l'annuaire.");
            }

            if (!add && memberIdentity.Equals(FailRemoveOnMember, StringComparison.OrdinalIgnoreCase))
            {
                return MembershipWriteResult.Failure("Échec simulé lors de la compensation.");
            }

            var members = _members[groupName];

            if (add)
            {
                if (members.Contains(memberIdentity, StringComparer.OrdinalIgnoreCase))
                {
                    return MembershipWriteResult.Failure("Ce compte est déjà membre du groupe.");
                }

                members.Add(memberIdentity);
                return new MembershipWriteResult(
                    true,
                    "Ajout simulé.",
                    "CN=APP-Test,OU=Groupes,DC=test",
                    $"CN={memberIdentity},OU=Users,DC=test",
                    memberIdentity);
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

    private sealed class FakeAuditLog : IAuditLog
    {
        public List<AuditDraft> Drafts { get; } = [];

        public Task<AuditEntry> AppendAsync(
            AuditDraft draft,
            CancellationToken cancellationToken = default)
        {
            Drafts.Add(draft);
            var entry = new AuditEntry(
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
                "hash");

            return Task.FromResult(entry);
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

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
