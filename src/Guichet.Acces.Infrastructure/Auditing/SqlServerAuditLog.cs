using System.Globalization;
using System.Text;
using Guichet.Acces.Application.Auditing;
using Guichet.Acces.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;

namespace Guichet.Acces.Infrastructure.Auditing;

public sealed class SqlServerAuditLog(SqlServerDatabase database, TimeProvider clock) : IAuditLog
{
    private const string Genesis = "GENESE";

    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<AuditEntry> AppendAsync(
        AuditDraft draft,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var connection = database.Open();
            using var transaction = connection.BeginTransaction();

            AcquireAuditChainLock(connection, transaction);

            var id = Guid.NewGuid().ToString("N");
            var timestamp = clock.GetUtcNow();
            var previousHash = ReadPreviousHash(connection, transaction);
            var hash = AuditHash.Compute(
                id,
                timestamp,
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
                previousHash);

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO audit_entries
                    (id, timestamp, actor, action, group_name, group_dn, target, target_dn,
                     before_state, after_state, reason, result, detail, previous_hash, hash)
                VALUES
                    (@id, @timestamp, @actor, @action, @group, @groupDn, @target, @targetDn,
                     @before, @after, @reason, @result, @detail, @previousHash, @hash)
                """;
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@timestamp", timestamp.ToString("O"));
            command.Parameters.AddWithValue("@actor", draft.Actor);
            command.Parameters.AddWithValue("@action", draft.Action);
            command.Parameters.AddWithValue("@group", draft.GroupName);
            command.Parameters.AddWithValue("@groupDn", (object?)draft.GroupDistinguishedName ?? DBNull.Value);
            command.Parameters.AddWithValue("@target", draft.Target);
            command.Parameters.AddWithValue("@targetDn", (object?)draft.TargetDistinguishedName ?? DBNull.Value);
            command.Parameters.AddWithValue("@before", draft.Before);
            command.Parameters.AddWithValue("@after", draft.After);
            command.Parameters.AddWithValue("@reason", draft.Reason);
            command.Parameters.AddWithValue("@result", draft.Result);
            command.Parameters.AddWithValue("@detail", (object?)draft.Detail ?? DBNull.Value);
            command.Parameters.AddWithValue("@previousHash", previousHash);
            command.Parameters.AddWithValue("@hash", hash);
            command.ExecuteNonQuery();
            transaction.Commit();

            return new AuditEntry(
                id,
                timestamp,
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
                previousHash,
                hash);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AuditEntry>> SnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var connection = database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"{SelectColumns} ORDER BY seq ASC";
            return ReadAll(command);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AuditEntry>> QueryAsync(
        AuditFilter filter,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var connection = database.Open();
            using var command = connection.CreateCommand();
            var sql = new StringBuilder();
            sql.Append("SELECT TOP (@limit) ");
            AppendSelectColumns(sql);
            sql.Append(" FROM audit_entries");
            ApplyFilter(command, sql, filter);
            sql.Append(" ORDER BY timestamp DESC, seq DESC");

            command.Parameters.AddWithValue("@limit", limit);
            command.CommandText = sql.ToString();
            return ReadAll(command);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AuditPage> QueryPageAsync(
        AuditFilter filter,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var normalizedPage = Math.Max(1, page);
        var normalizedSize = Math.Clamp(pageSize, 1, 500);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var connection = database.Open();

            using var countCommand = connection.CreateCommand();
            var countSql = new StringBuilder(
                """
                SELECT COUNT(*),
                       COALESCE(SUM(CASE WHEN
                            result LIKE '%échec%' OR result LIKE '%Échec%'
                            OR result LIKE '%refus%' OR result LIKE '%Refus%'
                            OR result LIKE '%erreur%' OR result LIKE '%Erreur%'
                            OR result LIKE '%rejet%' OR result LIKE '%Rejet%'
                        THEN 1 ELSE 0 END), 0)
                FROM audit_entries
                """);
            ApplyFilter(countCommand, countSql, filter);
            countCommand.CommandText = countSql.ToString();

            var total = 0;
            var failures = 0;
            using (var reader = countCommand.ExecuteReader())
            {
                if (reader.Read())
                {
                    total = reader.GetInt32(0);
                    failures = reader.GetInt32(1);
                }
            }

            var pageCount = total == 0 ? 1 : (total + normalizedSize - 1) / normalizedSize;
            var currentPage = Math.Min(normalizedPage, pageCount);
            var offset = (currentPage - 1) * normalizedSize;

            using var pageCommand = connection.CreateCommand();
            var pageSql = new StringBuilder();
            pageSql.Append("SELECT ");
            AppendSelectColumns(pageSql);
            pageSql.Append(" FROM audit_entries");
            ApplyFilter(pageCommand, pageSql, filter);
            pageSql.Append(" ORDER BY timestamp DESC, seq DESC OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY");
            pageCommand.Parameters.AddWithValue("@offset", offset);
            pageCommand.Parameters.AddWithValue("@limit", normalizedSize);
            pageCommand.CommandText = pageSql.ToString();

            return new AuditPage(
                ReadAll(pageCommand),
                total,
                total - failures,
                failures,
                currentPage,
                normalizedSize);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void ApplyFilter(
        SqlCommand command,
        StringBuilder sql,
        AuditFilter filter)
    {
        sql.Append(" WHERE 1 = 1");

        AddContainsFilter(command, sql, "actor", "@actor", filter.Actor);
        AddContainsFilter(command, sql, "group_name", "@group", filter.GroupName);
        AddContainsFilter(command, sql, "action", "@action", filter.Action);

        if (!string.IsNullOrWhiteSpace(filter.Result))
        {
            sql.Append(" AND result LIKE @result");
            command.Parameters.AddWithValue("@result", $"%{filter.Result.Trim()}%");
        }

        if (filter.From is { } from)
        {
            sql.Append(" AND timestamp >= @from");
            command.Parameters.AddWithValue("@from", from.ToUniversalTime().ToString("O"));
        }

        if (filter.ToExclusive is { } to)
        {
            sql.Append(" AND timestamp < @to");
            command.Parameters.AddWithValue("@to", to.ToUniversalTime().ToString("O"));
        }
    }

    public bool VerifyChain()
    {
        _gate.Wait();
        try
        {
            using var connection = database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"{SelectColumns} ORDER BY seq ASC";

            var previousHash = Genesis;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var entry = Read(reader);
                var expected = AuditHash.Compute(entry, previousHash);
                if (!entry.PreviousHash.Equals(previousHash, StringComparison.Ordinal)
                    || !entry.Hash.Equals(expected, StringComparison.Ordinal))
                {
                    return false;
                }

                previousHash = entry.Hash;
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private const string SelectColumns =
        """
        SELECT id, timestamp, actor, action, group_name, group_dn, target, target_dn,
               before_state, after_state, reason, result, detail, previous_hash, hash
        FROM audit_entries
        """;

    private static void AppendSelectColumns(StringBuilder sql)
    {
        sql.Append("id, timestamp, actor, action, group_name, group_dn, target, target_dn,");
        sql.Append(" before_state, after_state, reason, result, detail, previous_hash, hash");
    }

    private static void AddContainsFilter(
        SqlCommand command,
        StringBuilder sql,
        string column,
        string parameter,
        string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        sql.Append($" AND {column} LIKE {parameter} ESCAPE '\\'");
        command.Parameters.AddWithValue(parameter, $"%{EscapeLike(value.Trim())}%");
    }

    private static string EscapeLike(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    private static void AcquireAuditChainLock(SqlConnection connection, SqlTransaction transaction)
    {
        using var lockCommand = connection.CreateCommand();
        lockCommand.Transaction = transaction;
        lockCommand.CommandText =
            """
            DECLARE @lockResult INT;
            EXEC @lockResult = sp_getapplock
                @Resource = 'guichet_audit_chain',
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = 10000;
            SELECT @lockResult;
            """;
        var result = Convert.ToInt32(lockCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (result < 0)
        {
            throw new InvalidOperationException(
                $"Impossible d'acquérir le verrou de chaîne d'audit SQL Server (code {result}).");
        }
    }

    private static string ReadPreviousHash(SqlConnection connection, SqlTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT TOP 1 hash FROM audit_entries ORDER BY seq DESC";
        return command.ExecuteScalar() as string ?? Genesis;
    }

    private static IReadOnlyList<AuditEntry> ReadAll(SqlCommand command)
    {
        var entries = new List<AuditEntry>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            entries.Add(Read(reader));
        }

        return entries;
    }

    private static AuditEntry Read(SqlDataReader reader) => new(
        reader.GetString(0),
        ReadDateTimeOffset(reader, 1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.GetString(8),
        reader.GetString(9),
        reader.GetString(10),
        reader.GetString(11),
        reader.IsDBNull(12) ? null : reader.GetString(12),
        reader.GetString(13),
        reader.GetString(14));

    private static DateTimeOffset ReadDateTimeOffset(SqlDataReader reader, int ordinal)
    {
        var value = reader.GetValue(ordinal);
        return value switch
        {
            DateTimeOffset dto => dto,
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            string s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            _ => DateTimeOffset.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
        };
    }
}
