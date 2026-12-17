using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace TraceStock.Ingestion.Api.Tests;

// PostgreSQL 18 in Docker, prepared as CloudNativePG prepares the cluster's database: a login
// role ingestion that may connect and owns the schema ingest, and nothing else (deploy/gitops/platform/data).
// Staging needs no TimescaleDB, so the official image is enough (ADR 0014, decision 7).
public sealed class IngestDatabase : IAsyncLifetime
{
    public const string Collection = "ingest database";

    public const string Image = "postgres:18@sha256:768da55bc59463b98ff61568830df30af8bd092a37cd58b96de65ce3ceb8b2a1";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(Image).Build();

    // The superuser, for setting up and for checking what the service wrote.
    public NpgsqlDataSource Admin { get; private set; } = null!;

    // What the fake Kubernetes Secret holds, and the role's password in PostgreSQL.
    public string IngestionPassword { get; private set; } = NewPassword();

    public string IngestionConnectionString => new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
    {
        Username = "ingestion",
        Password = null,
    }.ConnectionString;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        Admin = NpgsqlDataSource.Create(_container.GetConnectionString());
        await ExecuteAsync($"CREATE ROLE ingestion LOGIN PASSWORD '{IngestionPassword}'");
        await ExecuteAsync("CREATE SCHEMA ingest AUTHORIZATION ingestion");
        // As CloudNativePG's initdb leaves the database app: only roles granted CONNECT may connect.
        await ExecuteAsync("REVOKE CONNECT ON DATABASE postgres FROM PUBLIC");
        await ExecuteAsync("GRANT CONNECT ON DATABASE postgres TO ingestion");
        // The generated stock, as the datasets Job creates it and grants it (ADR 0013, ADR 0017).
        await ExecuteAsync("""
            CREATE SCHEMA gen;
            CREATE TABLE gen.opening_stock (stock_code text PRIMARY KEY, as_of date NOT NULL, quantity bigint NOT NULL);
            CREATE TABLE gen.receipt (stock_code text NOT NULL, ordered_on date NOT NULL, received_on date NOT NULL,
                                      quantity bigint NOT NULL, expedited boolean NOT NULL);
            CREATE TABLE gen.run (id bigserial PRIMARY KEY, source_sha256 text NOT NULL, settings jsonb NOT NULL,
                                  tables_sha256 text NOT NULL, generated_at timestamptz NOT NULL DEFAULT now());
            GRANT USAGE ON SCHEMA gen TO ingestion;
            GRANT SELECT ON ALL TABLES IN SCHEMA gen TO ingestion;
            """);
    }

    public async ValueTask DisposeAsync()
    {
        if (Admin is not null)
        {
            await Admin.DisposeAsync();
        }

        await _container.DisposeAsync();
    }

    // As CloudNativePG does at a rotation: PostgreSQL accepts only the new password from now on.
    public async Task RotatePasswordAsync()
    {
        IngestionPassword = NewPassword();
        await ExecuteAsync($"ALTER ROLE ingestion PASSWORD '{IngestionPassword}'");
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var command = Admin.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<T?> ScalarAsync<T>(string sql, params object[] parameters)
    {
        await using var command = Admin.CreateCommand(sql);
        foreach (var value in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return (T?)await command.ExecuteScalarAsync();
    }

    private static string NewPassword() => "test-" + Guid.NewGuid().ToString("N");
}

// One PostgreSQL and one Kafka for every integration test class; the classes then run one after
// the other.
[CollectionDefinition(IngestDatabase.Collection)]
public sealed class SharedIngestDatabase : ICollectionFixture<IngestDatabase>, ICollectionFixture<IngestKafka>;

