using System.Text;
using Microsoft.Extensions.Options;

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

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
