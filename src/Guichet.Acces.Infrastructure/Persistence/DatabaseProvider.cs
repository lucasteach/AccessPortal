namespace Guichet.Acces.Infrastructure.Persistence;

public enum DatabaseProvider
{
    Sqlite,
    SqlServer,
    PostgreSql
}

public static class DatabaseProviderResolver
{
    public static DatabaseProvider Resolve(string? configuredProvider, string? connectionString)
    {
        var hasConnection = !string.IsNullOrWhiteSpace(connectionString);

        if (!string.IsNullOrWhiteSpace(configuredProvider))
        {
            var normalized = configuredProvider.Trim().ToLowerInvariant();
            var provider = normalized switch
            {
                "sqlite" => DatabaseProvider.Sqlite,
                "sqlserver" or "mssql" => DatabaseProvider.SqlServer,
                "postgresql" or "postgres" or "pgsql" or "npgsql" => DatabaseProvider.PostgreSql,
                _ => throw new InvalidOperationException(
                    $"Fournisseur de base de données non pris en charge : « {configuredProvider} ». "
                    + "Valeurs acceptées : Sqlite, SqlServer, PostgreSql.")
            };

            if (provider != DatabaseProvider.Sqlite && !hasConnection)
            {
                throw new InvalidOperationException(
                    $"Le fournisseur « {provider} » exige une chaîne de connexion « ConnectionStrings:Guichet » non vide.");
            }

            return provider;
        }

        if (!hasConnection)
        {
            return DatabaseProvider.Sqlite;
        }

        var trimmed = connectionString!.Trim();
        if (trimmed.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("Host=", StringComparison.OrdinalIgnoreCase))
        {
            return DatabaseProvider.PostgreSql;
        }

        return DatabaseProvider.SqlServer;
    }
}
