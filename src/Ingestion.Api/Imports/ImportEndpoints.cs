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
        app.MapGet("/imports/{id:guid}/report", GetReportAsync);
        app.MapGet("/imports/{id:guid}/issues", GetIssuesAsync);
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

    // The data-quality report (ADR 0016). Only a succeeded batch has one.
    private static async Task<IResult> GetReportAsync(Guid id, ImportQueue queue, ImportStore store, CancellationToken cancellationToken)
    {
        if (!queue.IsReady)
        {
            return Results.Problem("The import database is not ready yet.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (await store.GetAsync(id, cancellationToken) is not { } batch)
        {
            return Results.NotFound();
        }

        return batch.Status == "succeeded"
            ? Results.Ok(await store.GetReportAsync(batch, cancellationToken))
            : Results.Problem($"Import {id} is {batch.Status}; only a succeeded import has a report.", statusCode: StatusCodes.Status409Conflict);
    }

    // Every issue of a batch, a page at a time; pass the answer's next as after for the next page.
    private static async Task<IResult> GetIssuesAsync(
        Guid id, string? rule, string? severity, string? field, long? after, int? limit,
        ImportQueue queue, ImportStore store, CancellationToken cancellationToken)
    {
        if (!queue.IsReady)
        {
            return Results.Problem("The import database is not ready yet.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (limit is < 1 or > 1000)
        {
            return Results.Problem("limit must be 1 to 1000.", statusCode: StatusCodes.Status400BadRequest);
        }

        if (await store.GetAsync(id, cancellationToken) is null)
        {
            return Results.NotFound();
        }

        return Results.Ok(await store.GetIssuesAsync(id, rule, severity, field, after ?? 0, limit ?? 100, cancellationToken));
    }
}
