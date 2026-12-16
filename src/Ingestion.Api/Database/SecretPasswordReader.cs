using System.Text;
using k8s;

namespace TraceStock.Ingestion.Api.Database;

// Reads the role's password from the basic-auth Secret that CloudNativePG writes. The pod's
// ServiceAccount may `get` this one Secret only (deploy/gitops/platform/data/ingestion.yaml).
internal sealed class SecretPasswordReader(IKubernetes kubernetes, SecretReference secret)
{
    public async ValueTask<string> ReadAsync(CancellationToken cancellationToken)
    {
        var found = await kubernetes.CoreV1.ReadNamespacedSecretAsync(
            secret.Name, secret.Namespace, cancellationToken: cancellationToken);

        if (found.Data is null || !found.Data.TryGetValue("password", out var password) || password.Length == 0)
        {
            throw new InvalidOperationException($"Secret {secret.Namespace}/{secret.Name} has no password.");
        }

        return Encoding.UTF8.GetString(password);
    }
}
