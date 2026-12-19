using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using AngelFin.Plugin.Filters;
using AngelFin.Plugin.Generation.Pipeline;
using Microsoft.Extensions.Logging;

namespace AngelFin.Plugin.Generation.Runner;

/// <summary>Result of one local draft deployment attempt (never throws).</summary>
/// <param name="Ok">True when the draft was written (or was already identical) in the filter directory.</param>
/// <param name="FilterId">The filter id recorded on the deployed document (null on failure).</param>
/// <param name="FileName">The file name written into the filter directory (null on failure).</param>
/// <param name="Error">Human-readable failure detail (null on success).</param>
public sealed record GenerationDraftDeployOutcome(
    bool Ok,
    string? FilterId = null,
    string? FileName = null,
    string? Error = null);

/// <summary>
/// Publishes a completed generation draft as a LOCAL filter document: the
/// draft JSON is validated through the same schema-v1 parser the Community
/// fetch uses (<see cref="FilterLoader.TryParseJson"/>), stamped with a
/// derived <c>flt_{slug}_{year}</c> filter id and written into the plugin's
/// filter data directory — where the regular <see cref="FilterLoader"/>
/// directory scan picks it up within seconds, so the filter appears in the
/// Filters list immediately after a job completes.
///
/// Deliberately dependency-free: no HttpContext, no Jellyfin services —
/// a draft path, a target directory and a logger. Any failure (unreadable
/// draft, invalid JSON, unwritable directory) is returned as an outcome
/// detail, never thrown: a deploy failure must never fail a completed job.
/// </summary>
public sealed class GenerationDraftDeployer
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ILogger _logger;

    public GenerationDraftDeployer(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Deploys <paramref name="draftPath"/> into <paramref name="targetDirectory"/>
    /// as <c>{title-slug}.json</c> (e.g. <c>fight-club.json</c>), with the
    /// document's <c>filterId</c> set to <c>flt_{slug}_{year}</c> (reusing the
    /// draft's own filterId when it already carries one). Provider ids are
    /// stamped from <paramref name="item"/> facts when the draft lacks them:
    /// edition matching requires <c>work.tmdbId</c> on BOTH sides, so a
    /// document without one can never match (found live 2026-12-14: a draft
    /// deployed without ids silently never enforced) — deployment therefore
    /// FAILS CLOSED when no TMDB id is available. An existing target file is
    /// overwritten — with its <c>revision</c> bumped — only when the content
    /// differs; identical content is left untouched.
    /// </summary>
    public GenerationDraftDeployOutcome Deploy(string draftPath, string? targetDirectory, GenerationItemInfo? item = null)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            return new GenerationDraftDeployOutcome(false, Error: "filter data directory is not configured");
        }

        try
        {
            string json;
            try
            {
                json = File.ReadAllText(draftPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return new GenerationDraftDeployOutcome(false, Error: $"draft file unreadable: {ex.Message}");
            }

            // Same validation path as the Community fetch: quarantined
            // documents are never deployed.
            var doc = new FilterLoader(_logger, new FilterLoadOptions())
                .TryParseJson(json, $"generation-draft:{draftPath}");
            if (doc is null)
            {
                return new GenerationDraftDeployOutcome(false, Error: "draft failed schema-v1 parsing — not deployed");
            }

            var filterId = ResolveFilterId(doc);
            if (filterId is null)
            {
                return new GenerationDraftDeployOutcome(false,
                    Error: "draft has neither a filterId nor a work.title to derive one from — not deployed");
            }

            // Edition matching requires work.tmdbId on BOTH sides (PLG-021
            // predicate): stamp provider ids from the resolved item when the
            // draft lacks them, and fail closed when none is available — a
            // deployed filter without a TMDB id would silently never match.
            var stamped = StampProviderIds(doc, item);
            if (!stamped)
            {
                return new GenerationDraftDeployOutcome(false,
                    Error: "local deploy requires the item's TMDB provider id (edition matching cannot match a filter without work.tmdbId); item has none — not deployed");
            }

            doc.FilterId = filterId;
            var fileName = TitleSlug(doc.Work.Title) + ".json";
            if (string.IsNullOrWhiteSpace(fileName[..^5]))
            {
                return new GenerationDraftDeployOutcome(false, Error: "draft work.title produced an empty file name — not deployed");
            }

            Directory.CreateDirectory(targetDirectory);
            var targetPath = Path.Combine(targetDirectory, fileName);

            // Compare against the existing document ignoring its revision
            // number: identical content is never rewritten, different content
            // bumps the existing revision by one.
            FilterDocument? existing = null;
            if (File.Exists(targetPath))
            {
                try
                {
                    existing = new FilterLoader(_logger, new FilterLoadOptions())
                        .TryParseJson(File.ReadAllText(targetPath), targetPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    existing = null;
                }
            }

            if (existing is not null && SameDocument(doc, existing))
            {
                _logger.LogDebug(
                    "AngelFin local filter deploy: {File} already matches the draft — leaving revision {Revision} untouched.",
                    targetPath,
                    existing.Revision);
                return new GenerationDraftDeployOutcome(true, filterId, fileName);
            }

            doc.Revision = (existing?.Revision ?? 0) + 1;
            File.WriteAllText(targetPath, JsonSerializer.Serialize(doc, WriteOptions));
            _logger.LogInformation(
                "AngelFin local filter deploy: wrote {File} (filterId={FilterId}, revision={Revision}, {Entries} entries).",
                targetPath,
                filterId,
                doc.Revision,
                doc.Entries.Count);
            return new GenerationDraftDeployOutcome(true, filterId, fileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new GenerationDraftDeployOutcome(false, Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Deploys an assembled schema-v3 series draft (JSON string) into
    /// <paramref name="targetDirectory"/> as <c>{title-slug}.json</c>.
    /// Parsing and validation fail closed (the series contract requires
    /// schemaVersion 3 series documents with per-episode editions/entries);
    /// provider ids are stamped from the SERIES item facts; identical existing
    /// content is left untouched and differing content bumps the revision and
    /// writes clean v3 JSON (never top-level edition/entries/coverage). Never
    /// throws.
    /// </summary>
    public GenerationDraftDeployOutcome DeploySeries(
        string draftJson, string? targetDirectory, GenerationItemInfo? seriesItem = null)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            return new GenerationDraftDeployOutcome(false, Error: "filter data directory is not configured");
        }

        try
        {
            var doc = new FilterLoader(_logger, new FilterLoadOptions())
                .TryParseJson(draftJson ?? string.Empty, "series-draft");
            if (doc is null)
            {
                return new GenerationDraftDeployOutcome(false, Error: "series draft failed schema-v3 parsing — not deployed");
            }

            var filterId = ResolveFilterId(doc);
            if (filterId is null)
            {
                return new GenerationDraftDeployOutcome(false,
                    Error: "draft has neither a filterId nor a work.title to derive one from — not deployed");
            }

            // Stamp provider ids from the series item facts when the draft
            // lacks them; fail closed when still missing (edition matching
            // requires work.tmdbId on both sides).
            if (!StampProviderIds(doc, seriesItem))
            {
                return new GenerationDraftDeployOutcome(false,
                    Error: "local deploy requires the item's TMDB provider id (edition matching cannot match a filter without work.tmdbId); item has none — not deployed");
            }

            var errors = new FilterLoader(_logger, new FilterLoadOptions()).Validate(doc);
            if (errors.Count > 0)
            {
                return new GenerationDraftDeployOutcome(false,
                    Error: "series draft failed validation: " + string.Join("; ", errors));
            }

            doc.FilterId = filterId;
            var fileName = TitleSlug(doc.Work.Title) + ".json";
            if (string.IsNullOrWhiteSpace(fileName[..^5]))
            {
                return new GenerationDraftDeployOutcome(false, Error: "draft work.title produced an empty file name — not deployed");
            }

            Directory.CreateDirectory(targetDirectory);
            var targetPath = Path.Combine(targetDirectory, fileName);

            FilterDocument? existing = null;
            if (File.Exists(targetPath))
            {
                try
                {
                    existing = new FilterLoader(_logger, new FilterLoadOptions())
                        .TryParseJson(File.ReadAllText(targetPath), targetPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    existing = null;
                }
            }

            if (existing is not null && SameDocument(doc, existing))
            {
                _logger.LogDebug(
                    "AngelFin local series filter deploy: {File} already matches the draft — leaving revision {Revision} untouched.",
                    targetPath,
                    existing.Revision);
                return new GenerationDraftDeployOutcome(true, filterId, fileName);
            }

            doc.Revision = (existing?.Revision ?? 0) + 1;
            var generatedBy = SeriesDraftAssembler.ExtractGeneratedBy(draftJson ?? string.Empty);
            File.WriteAllText(targetPath, SeriesDraftAssembler.Serialize(doc, generatedBy));
            _logger.LogInformation(
                "AngelFin local series filter deploy: wrote {File} (filterId={FilterId}, revision={Revision}, {Episodes} episodes).",
                targetPath,
                filterId,
                doc.Revision,
                doc.Episodes?.Count ?? 0);
            return new GenerationDraftDeployOutcome(true, filterId, fileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new GenerationDraftDeployOutcome(false, Error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Reuses the draft's own filterId when it carries one; otherwise derives
    /// <c>flt_{slug}_{year}</c> from work.title/work.year (lowercase,
    /// non-alphanumerics collapsed to single underscores and trimmed).
    /// "Fight Club" / 1999 → <c>flt_fight_club_1999</c>.
    /// </summary>
    internal static string? ResolveFilterId(FilterDocument doc)
    {
        if (!string.IsNullOrWhiteSpace(doc.FilterId))
        {
            return doc.FilterId;
        }

        var slug = UnderscoreSlug(doc.Work?.Title);
        return string.IsNullOrEmpty(slug)
            ? null
            : doc.Work?.Year is int year
                ? $"flt_{slug}_{year}"
                : $"flt_{slug}";
    }

    /// <summary>
    /// Stamps <c>work.tmdbId</c>/<c>work.imdbId</c> from the resolved item's
    /// provider ids when the document lacks them (drafts speak Jellyfin shapes
    /// — no tmdb — while edition matching requires them). Returns false when
    /// the document still has no TMDB id afterwards. Ids already present on
    /// the draft are never overwritten.
    /// </summary>
    private bool StampProviderIds(FilterDocument doc, GenerationItemInfo? item)
    {
        if (doc.Work.TmdbId is null)
        {
            var tmdb = LookupProviderValue(item, "tmdb");
            if (tmdb is not null &&
                long.TryParse(tmdb, System.Globalization.CultureInfo.InvariantCulture, out var tmdbId))
            {
                doc.Work.TmdbId = tmdbId;
            }
        }

        doc.Work.ImdbId ??= LookupProviderValue(item, "imdb");

        if (doc.Work.TmdbId is null)
        {
            return false;
        }

        if (item is not null)
        {
            _logger.LogDebug(
                "AngelFin local filter deploy: provider ids for {FilterId} (tmdbId={TmdbId}, imdbId={ImdbId}) resolved from item {ItemId}.",
                doc.FilterId, doc.Work.TmdbId, doc.Work.ImdbId ?? "(none)", item.ItemId);
        }

        return true;
    }

    private static string? LookupProviderValue(GenerationItemInfo? item, string key)
    {
        if (item?.ProviderIds is null)
        {
            return null;
        }

        foreach (var kvp in item.ProviderIds)
        {
            var isMatch = string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(kvp.Key, key + "Id", StringComparison.OrdinalIgnoreCase);
            if (isMatch && !string.IsNullOrWhiteSpace(kvp.Value))
            {
                return kvp.Value.Trim();
            }
        }

        return null;
    }

    /// <summary>File-name slug: lowercase, non-alphanumerics collapsed to single hyphens, trimmed.</summary>
    internal static string TitleSlug(string? title) => Slug(title, '-');

    /// <summary>Filter-id slug: lowercase, non-alphanumerics collapsed to single underscores, trimmed.</summary>
    internal static string UnderscoreSlug(string? title) => Slug(title, '_');

    private static string Slug(string? title, char separator)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var chars = title
            .Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : separator)
            .ToArray();

        return new string(chars)
            .Trim(separator)
            .Aggregate(
                string.Empty,
                (acc, c) => acc.Length > 0 && acc[^1] == separator && c == separator ? acc : acc + c);
    }

    /// <summary>Equality of two documents ignoring their revision numbers.</summary>
    private static bool SameDocument(FilterDocument a, FilterDocument b)
    {
        var (aRev, bRev) = (a.Revision, b.Revision);
        try
        {
            a.Revision = 0;
            b.Revision = 0;
            return CanonicalJson(a) == CanonicalJson(b);
        }
        finally
        {
            a.Revision = aRev;
            b.Revision = bRev;
        }
    }

    private static string CanonicalJson(FilterDocument doc) =>
        JsonSerializer.Serialize(doc, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
}
