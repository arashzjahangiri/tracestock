using System.Text;
using Microsoft.Extensions.Options;
using TraceStock.Ingestion.Api.Sources;

namespace TraceStock.Ingestion.Api.Imports;

// A wrong profile stops the service at start, not the first upload that uses it.
internal sealed class ImportOptionsValidator : IValidateOptions<ImportOptions>
{
    public ValidateOptionsResult Validate(string? name, ImportOptions options)
    {
        List<string> errors = [];
        foreach (var (profileName, profile) in options.Profiles)
        {
            var kind = ImportKind.Find(profile.Kind);
            if (kind is null)
            {
                errors.Add($"Profile {profileName}: unknown kind '{profile.Kind}'.");
                continue;
            }

            if (profile.Columns.Count == 0)
            {
                errors.Add($"Profile {profileName}: maps no columns.");
            }

            errors.AddRange(profile.Columns.Keys.Where(f => !kind.Fields.Contains(f))
                .Select(f => $"Profile {profileName}: '{f}' is not a field of {kind.Name} ({string.Join(", ", kind.Fields)})."));

            if (!IsStore(profile.Store))
            {
                errors.Add($"Profile {profileName}: Store must be letters, digits, '.', '_' or '-' ('{profile.Store}').");
            }

            if (!TimeZoneInfo.TryFindSystemTimeZoneById(profile.TimeZone, out _))
            {
                errors.Add($"Profile {profileName}: unknown time zone '{profile.TimeZone}'.");
            }

            if (profile.HeaderRow < 1)
            {
                errors.Add($"Profile {profileName}: HeaderRow counts from 1.");
            }

            if (profile.Format == FileFormat.Csv)
            {
                try
                {
                    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                    Encoding.GetEncoding(profile.Encoding);
                }
                catch (ArgumentException)
                {
                    errors.Add($"Profile {profileName}: unknown encoding '{profile.Encoding}'.");
                }
            }
        }

        foreach (var (sourceName, source) in options.Sources)
        {
            if (!IsStore(source.Store))
            {
                errors.Add($"Source {sourceName}: Store must be letters, digits, '.', '_' or '-' ('{source.Store}').");
            }

            var missing = new List<string>();
            if (source.BaseUrl is null)
            {
                missing.Add("BaseUrl");
            }

            if (source.Type == SourceType.BusinessCentral)
            {
                if (source.TokenUrl is null) { missing.Add("TokenUrl"); }
                if (source.Tenant.Length == 0) { missing.Add("Tenant"); }
                if (source.CompanyId == Guid.Empty) { missing.Add("CompanyId"); }
                if (source.ClientId.Length == 0) { missing.Add("ClientId"); }
                if (source.ClientSecret.Length == 0) { missing.Add("ClientSecret"); }
            }
            else
            {
                if (source.User.Length == 0) { missing.Add("User"); }
                if (source.Password.Length == 0) { missing.Add("Password"); }
            }

            if (missing.Count > 0)
            {
                errors.Add($"Source {sourceName}: {string.Join(", ", missing)} not set.");
            }

            if (source.PageSize is < 1 or > 20_000)
            {
                errors.Add($"Source {sourceName}: PageSize must be 1 to 20000 (Business Central's limit).");
            }
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    // A store is part of every event key, <store>/<sku>, so it may not contain '/'.
    private static bool IsStore(string store) =>
        store.Length is > 0 and <= 64 && store.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}
