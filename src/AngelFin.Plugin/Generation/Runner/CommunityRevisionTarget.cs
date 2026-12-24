using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AngelFin.Plugin.Generation.Runner;

/// <summary>
/// Item 9: a regenerated movie must publish as a REVISION of the movie's
/// existing Community chain (same item AND same work), not create a duplicate
/// chain. Series achieves this via prior batches; this helper gives movies the
/// same rule. If the target chain is missing or belongs to another account the
/// registry rejects the revision and callers fail with a clear message — never
/// falling back to a silent new-chain publish.
/// </summary>
public static class CommunityRevisionTarget
{
    /// <summary>
    /// Most recent earlier job for the same item and work with a non-blank
    /// <see cref="GenerationJob.CommunityFilterId"/>, or null for a first-time
    /// movie (or a prior chain whose draft proves a different work title/year).
    /// </summary>
    public static string? FindPriorMovieChainId(
        System.Collections.Generic.IEnumerable<GenerationJob> jobs, GenerationJob currentJob, string currentDraftJson)
    {
        if (jobs is null || currentJob is null)
        {
            return null;
        }

        var (currentTitle, currentYear) = ReadWork(currentDraftJson);
        var candidates = jobs
            .Where(j => j is not null &&
                        !string.Equals(j.JobId, currentJob.JobId, StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(j.CommunityFilterId) &&
                        SameItem(j.ItemId, currentJob.ItemId))
            .OrderByDescending(j => j.UpdatedUtc ?? j.CreatedUtc)
            .ThenByDescending(j => j.JobId, StringComparer.Ordinal);

        foreach (var prior in candidates)
        {
            if (!string.IsNullOrWhiteSpace(prior.DraftPath) && File.Exists(prior.DraftPath))
            {
                string priorJson;
                try
                {
                    priorJson = File.ReadAllText(prior.DraftPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    // Review 3 item 6: an unreadable draft is treated like a
                    // missing draft file — same item, so target that chain
                    // instead of falling through to a duplicate new chain.
                    return prior.CommunityFilterId;
                }

                var (priorTitle, priorYear) = ReadWork(priorJson);
                if (!SameWork(currentTitle, currentYear, priorTitle, priorYear))
                {
                    continue;
                }
            }

            return prior.CommunityFilterId;
        }

        return null;
    }

    internal static bool SameItem(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        var left = a.Trim();
        var right = b.Trim();
        if (Guid.TryParse(left, out var leftGuid) && Guid.TryParse(right, out var rightGuid))
        {
            return leftGuid == rightGuid;
        }

        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool SameWork(string? titleA, int? yearA, string? titleB, int? yearB)
    {
        // Without a title on either side the item identity is all we can compare.
        if (string.IsNullOrWhiteSpace(titleA) || string.IsNullOrWhiteSpace(titleB))
        {
            return true;
        }

        if (!string.Equals(titleA.Trim(), titleB.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return yearA is null || yearB is null || yearA == yearB;
    }

    private static (string? Title, int? Year) ReadWork(string? draftJson)
    {
        if (string.IsNullOrWhiteSpace(draftJson))
        {
            return (null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(draftJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("work", out var work) ||
                work.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            var title = work.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString()
                : null;
            int? year = work.TryGetProperty("year", out var y) && y.ValueKind == JsonValueKind.Number &&
                        y.TryGetInt32(out var parsedYear)
                ? parsedYear
                : null;
            return (title, year);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// Clear, actionable message for a failed revision to the prior movie chain.
    /// The 404/403 decision uses the ACTUAL HTTP status code — never substring
    /// matching on the message or chain id (ids can contain "404"/"403").
    /// </summary>
    public static string DescribeRevisionFailure(
        string chainId, int? statusCode, string registryMessage, string? errorCode = null)
    {
        if (statusCode == 400 &&
            (string.Equals(errorCode, "edition-identity-violation", StringComparison.OrdinalIgnoreCase) ||
             registryMessage.Contains("edition-identity-violation", StringComparison.OrdinalIgnoreCase) ||
             registryMessage.Contains("edition identity", StringComparison.OrdinalIgnoreCase)))
        {
            return $"edition identity violation for Community chain {chainId} (registry 400): the re-scan's edition name or runtimeMs " +
                   "differs from the existing chain, so the revision was rejected; no new chain was created (nothing duplicated). " +
                   "Re-scan with the original media edition, or publish deliberately as a new chain from the manual publish path. " +
                   $"Registry detail: {registryMessage}";
        }

        if (statusCode == 404)
        {
            return $"prior Community chain {chainId} is missing (registry 404) — revision publish failed; " +
                   "refusing to create a new chain instead of a duplicate. Check that the chain still exists or re-publish deliberately.";
        }

        if (statusCode == 403)
        {
            return $"prior Community chain {chainId} belongs to another account or is not writable by this token (registry 403) — " +
                   "revision publish failed; refusing to create a new chain. Sign in with the chain owner's account or use a publish-scoped token for it.";
        }

        return $"revision publish to prior Community chain {chainId} failed ({registryMessage}); " +
               "refusing to create a new chain.";
    }
}
