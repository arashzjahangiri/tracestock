namespace TraceStock.Ingestion.Api.Database;

// Where the staging database is, and how its password is found (ADR 0014, decision 6).
// In the cluster the Helm chart sets Database__PasswordSecret__*: the password is read from
// that Secret through the Kubernetes API and read again every minute, because CloudNativePG
// replaces it every 30 days. Tests and local runs give Password instead.
internal sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    // Host, port and database; no password here.
    public string ConnectionString { get; set; } = "";

    public string? Password { get; set; }

    public SecretReference? PasswordSecret { get; set; }

    public TimeSpan PasswordRefreshInterval { get; set; } = TimeSpan.FromMinutes(1);
}

internal sealed class SecretReference
{
    public string Namespace { get; set; } = "";

    public string Name { get; set; } = "";
}
