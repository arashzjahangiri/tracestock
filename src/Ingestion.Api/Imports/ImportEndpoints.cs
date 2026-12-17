using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace TraceStock.Ingestion.Api.Imports;

// POST /imports takes a file and a profile name, answers 202 at once, and the worker stages
// it; GET /imports/{id} shows how far it got (ADR 0014, decision 3).
internal static class ImportEndpoints
{
    public static IEndpointRouteBuilder MapImports(this IEndpointRouteBuilder app, long maxUploadBytes)
    {
        // Called by programs, not by a browser form, so there is no antiforgery token.
        app.MapPost("/imports", CreateAsync)
            .DisableAntiforgery()
            .WithMetadata(
                new RequestSizeLimitAttribute(maxUploadBytes),
                new RequestFormLimitsAttribute { MultipartBodyLengthLimit = maxUploadBytes });
        app.MapGet("/imports/{id:guid}", GetAsync);
        app.MapPost("/imports/sources/{name}", PullAsync);
        return app;
    }

    private static async Task<IResult> CreateAsync(
        IFormFile? file,
        [FromForm] string? profile,
        IOptions<ImportOptions> options,
        ImportQueue queue,
        ImportStore store,
        CancellationToken cancellationToken)
    {
        if (!queue.IsReady)
        {
            return Results.Problem("The import database is not ready yet.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (profile is null || !options.Value.Profiles.TryGetValue(profile, out var settings))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["profile"] = [$"Name one of: {string.Join(", ", options.Value.Profiles.Keys.Order(StringComparer.Ordinal))}."],
            });
        }

        if (file is null || file.Length == 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = ["Upload a non-empty file."] });
        }

        var kind = ImportKind.Find(settings.Kind)!;
        var id = Guid.CreateVersion7();
        Directory.CreateDirectory(options.Value.Directory);
        var path = Path.Combine(options.Value.Directory, id.ToString("N"));

        string sha256;
        await using (var target = File.Create(path))
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            await using var source = file.OpenReadStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        var fileName = Path.GetFileName(file.FileName);
        try
        {
            await store.CreateAsync(id, profile, kind.Name, fileName, sha256, file.Length, cancellationToken);
        }
        catch
        {
            File.Delete(path);
            throw;
        }

        queue.Enqueue(new QueuedImport(id, kind, Activity.Current?.Context ?? default) { Path = path, Profile = settings });
        var batch = await store.GetAsync(id, cancellationToken);
        return Results.Accepted($"/imports/{id}", batch);
    }

    // Starts a pull from a configured ERP (ADR 0015); answers like an upload.
    private static async Task<IResult> PullAsync(
        string name, IOptions<ImportOptions> options, ImportQueue queue, ImportStore store, CancellationToken cancellationToken)
    {
        if (!queue.IsReady)
        {
            return Results.Problem("The import database is not ready yet.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (!options.Value.Sources.ContainsKey(name))
        {
            return Results.Problem(
                $"No source '{name}'. Configured: {string.Join(", ", options.Value.Sources.Keys.Order(StringComparer.Ordinal))}.",
                statusCode: StatusCodes.Status404NotFound);
        }

        var id = Guid.CreateVersion7();
        await store.CreateAsync(id, name, ImportKind.Sales.Name, $"source {name}", sha256: null, bytes: null, cancellationToken);
        queue.Enqueue(new QueuedImport(id, ImportKind.Sales, Activity.Current?.Context ?? default) { Source = name });
        return Results.Accepted($"/imports/{id}", await store.GetAsync(id, cancellationToken));
    }

    private static async Task<IResult> GetAsync(Guid id, ImportQueue queue, ImportStore store, CancellationToken cancellationToken)
    {
        if (!queue.IsReady)
        {
            return Results.Problem("The import database is not ready yet.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return await store.GetAsync(id, cancellationToken) is { } batch ? Results.Ok(batch) : Results.NotFound();
    }
}
