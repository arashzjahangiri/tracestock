using k8s;
using Npgsql;

namespace TraceStock.Ingestion.Api.Database;

internal static class DatabaseSetup
{
    public static IHostApplicationBuilder AddIngestDatabase(this IHostApplicationBuilder builder)
    {
        var section = builder.Configuration.GetSection(DatabaseOptions.SectionName);
        builder.Services.AddOptions<DatabaseOptions>().Bind(section)
            .Validate(o => o.ConnectionString.Length > 0, "Database:ConnectionString is not set (the Helm chart sets it).")
            .ValidateOnStart();
        var options = section.Get<DatabaseOptions>() ?? new DatabaseOptions();

        if (options.PasswordSecret is { Name.Length: > 0 })
        {
            // Tests replace this with a client of a fake API server.
            builder.Services.AddSingleton<IKubernetes>(_ => new Kubernetes(KubernetesClientConfiguration.InClusterConfig()));
        }

        builder.Services.AddNpgsqlDataSource(options.ConnectionString, (services, dataSource) =>
        {
            dataSource.Name = "ingest";
            if (options.PasswordSecret is { Name.Length: > 0 } secret)
            {
                // A new connection always uses the password read last. Connections already
                // open stay authenticated when it changes.
                var reader = new SecretPasswordReader(services.GetRequiredService<IKubernetes>(), secret);
                dataSource.UsePeriodicPasswordProvider(
                    (_, cancellationToken) => reader.ReadAsync(cancellationToken),
                    options.PasswordRefreshInterval,
                    TimeSpan.FromSeconds(5));
            }
            else if (options.Password is not null)
            {
                dataSource.ConnectionStringBuilder.Password = options.Password;
            }
        });

        builder.Services.AddSingleton<Migrator>();
        return builder;
    }

    // For up to one refresh interval after a rotation, the password read last is the old one.
    public static async Task<NpgsqlConnection> OpenWithRetryAsync(
        this NpgsqlDataSource dataSource, TimeSpan retryDelay, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await dataSource.OpenConnectionAsync(cancellationToken);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InvalidPassword && attempt < 3)
            {
                await Task.Delay(retryDelay, cancellationToken);
            }
        }
    }
}
