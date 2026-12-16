using System.Net;
using System.Text;
using System.Text.Json;
using k8s;

namespace TraceStock.Ingestion.Api.Tests;

// A Kubernetes API server that knows one basic-auth Secret, whose password a test can change
// as CloudNativePG does when it rotates it.
internal sealed class FakeKubernetes : DelegatingHandler
{
    public const string Namespace = "tracestock-data";
    public const string SecretName = "pg-ingestion-password";

    public string? Password { get; set; }

    public List<string> Requests { get; } = [];

    public IKubernetes CreateClient() =>
        new Kubernetes(new KubernetesClientConfiguration { Host = "http://kubernetes.test" }, this);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        lock (Requests)
        {
            Requests.Add(path);
        }

        if (path != $"/api/v1/namespaces/{Namespace}/secrets/{SecretName}")
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { RequestMessage = request });
        }

        var data = Password is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>
            {
                ["username"] = Convert.ToBase64String("ingestion"u8.ToArray()),
                ["password"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(Password)),
            };
        var secret = JsonSerializer.Serialize(new
        {
            apiVersion = "v1",
            kind = "Secret",
            type = "kubernetes.io/basic-auth",
            metadata = new { name = SecretName, @namespace = Namespace },
            data,
        });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StringContent(secret, Encoding.UTF8, "application/json"),
        });
    }
}
