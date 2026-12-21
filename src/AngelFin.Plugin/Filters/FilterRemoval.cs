using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AngelFin.Plugin.Filters;

/// <summary>Outcome of deleting local filter document files by filterId.</summary>
public sealed record FilterDeleteResult(
    bool Ok,
    string? FilterId,
    int FilesDeleted,
    string? FileName,
    string? Error);

/// <summary>
/// Deletes local filter document files (top-level *.json) in the filter data
/// directory whose document.filterId equals filterId (Ordinal). Never touches
/// anything outside that directory.
/// </summary>
public static class FilterRemoval
{
    public static FilterDeleteResult DeleteFilterFiles(string? filterDirectory, string? filterId)
    {
        if (string.IsNullOrWhiteSpace(filterId))
        {
            return new FilterDeleteResult(false, null, 0, null, "filterId is required");
        }

        if (string.IsNullOrWhiteSpace(filterDirectory) || !Directory.Exists(filterDirectory))
        {
            return new FilterDeleteResult(false, filterId, 0, null, "filter data directory unavailable");
        }

        var matched = new List<string>();
        foreach (var file in Directory.EnumerateFiles(filterDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            if (DocumentMatchesFilterId(file, filterId))
            {
                matched.Add(file);
            }
        }

        if (matched.Count == 0)
        {
            return new FilterDeleteResult(false, filterId, 0, null, $"no filter file found for filterId {filterId}");
        }

        var deleted = 0;
        string? firstName = null;
        foreach (var file in matched)
        {
            var name = Path.GetFileName(file);
            try
            {
                File.Delete(file);
                deleted++;
                firstName ??= name;
            }
            catch (Exception ex)
            {
                return new FilterDeleteResult(
                    false,
                    filterId,
                    deleted,
                    firstName ?? name,
                    $"failed to delete {name}: {ex.Message}");
            }
        }

        return new FilterDeleteResult(true, filterId, deleted, firstName, null);
    }

    /// <summary>
    /// Reads the top-level JSON object's filterId property
    /// (case-insensitive property name, Ordinal value match). Unparseable or
    /// non-matching files are skipped silently — never throws.
    /// </summary>
    private static bool DocumentMatchesFilterId(string file, string filterId)
    {
        try
        {
            using var stream = File.OpenRead(file);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!prop.Name.Equals("filterId", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return prop.Value.ValueKind == JsonValueKind.String
                    && string.Equals(prop.Value.GetString(), filterId, StringComparison.Ordinal);
            }
        }
        catch
        {
            // Unreadable or malformed JSON: skipped silently.
        }

        return false;
    }
}
