using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Filters;

namespace AngelFin.Plugin.Generation.Analysis.Vision;

public interface IImdbParentsGuideService
{
    Task<IReadOnlyList<string>> GetSexNudityBulletsAsync(string? imdbId, CancellationToken ct);
}

/// <summary>
/// Fetches and caches IMDb Parents Guide "Sex &amp; Nudity" scene bullets for a
/// given <c>work.imdbId</c> so the Trickplay vision sweep can watch carefully
/// for known dark/brief scenes and warn when any described scene has zero hits.
/// Fail-open: any network, parse, or disk error logs and returns empty.
/// </summary>
public sealed class ImdbParentsGuideService : IImdbParentsGuideService, IDisposable
{
    private const int MaxBullets = 10;
    private const int MaxBulletChars = 200;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(30);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private static readonly Regex ImdbIdPattern = new(
        @"^tt\d{5,}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NextDataPattern = new(
        @"<script\s+id=""__NEXT_DATA__""[^>]*>([\s\S]*?)</script>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NuditySectionPattern = new(
        @"(?:id=""advisory-nudity""|Sex\s*(?:&amp;|&)\s*Nudity)([\s\S]{0,12000})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ListItemPattern = new(
        @"<li[^>]*>([\s\S]*?)</li>|<div[^>]*class=""[^""]*ipc-html-content-inner-div[^""]*""[^>]*>([\s\S]*?)</div>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HtmlTagPattern = new(
        @"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex WhitespacePattern = new(
        @"\s+", RegexOptions.Compiled);

    private readonly string _cacheDirectory;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Action<string>? _log;
    private readonly Func<DateTimeOffset> _utcNow;

    public ImdbParentsGuideService(
        string jellyfinDataPath,
        HttpClient? httpClient = null,
        Action<string>? log = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jellyfinDataPath);
        _cacheDirectory = Path.Combine(jellyfinDataPath, "angelfin", "cache", "imdb-parents-guide");
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = RequestTimeout };
        _log = log;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<IReadOnlyList<string>> GetSexNudityBulletsAsync(string? imdbId, CancellationToken ct)
    {
        var normalizedId = NormalizeImdbId(imdbId);
        if (normalizedId is null)
        {
            return Array.Empty<string>();
        }

        var cachePath = Path.Combine(_cacheDirectory, normalizedId + ".json");
        var cached = TryReadCache(cachePath);
        if (cached is not null)
        {
            return cached;
        }

        var url = $"https://www.imdb.com/title/{normalizedId}/parentalguide/";
        string html;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(RequestTimeout);
            using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _log?.Invoke($"[imdb] Parents Guide HTTP {(int)resp.StatusCode} for {normalizedId}");
                return Array.Empty<string>();
            }

            html = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[imdb] Parents Guide fetch failed for {normalizedId}: {ex.Message}");
            return Array.Empty<string>();
        }

        var bullets = ParseSexNudityBullets(html);
        TryWriteCache(cachePath, normalizedId, bullets);
        return bullets;
    }

    /// <summary>
    /// Extracts concise Sex &amp; Nudity bullet descriptions from an IMDb
    /// Parents Guide HTML document, preferring embedded <c>__NEXT_DATA__</c>
    /// JSON with an HTML section fallback.
    /// </summary>
    public static IReadOnlyList<string> ParseSexNudityBullets(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return Array.Empty<string>();
        }

        var bullets = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var nextMatch = NextDataPattern.Match(html);
        if (nextMatch.Success)
        {
            try
            {
                using var doc = JsonDocument.Parse(nextMatch.Groups[1].Value);
                CollectNudityItemsFromJson(doc.RootElement, inNudityContext: false, bullets, seen);
            }
            catch (JsonException)
            {
                // Fall back to HTML section parsing below.
            }
        }

        if (bullets.Count == 0)
        {
            var sectionMatch = NuditySectionPattern.Match(html);
            if (sectionMatch.Success)
            {
                var slice = sectionMatch.Groups[1].Value;
                // Stop before the next major advisory category when present.
                var nextSectionIdx = FindNextCategoryBoundary(slice);
                if (nextSectionIdx > 0)
                {
                    slice = slice[..nextSectionIdx];
                }

                foreach (Match item in ListItemPattern.Matches(slice))
                {
                    var raw = item.Groups[1].Success ? item.Groups[1].Value : item.Groups[2].Value;
                    AddNormalizedBullet(raw, bullets, seen);
                    if (bullets.Count >= MaxBullets)
                    {
                        break;
                    }
                }
            }
        }

        return bullets;
    }

    /// <summary>Formats Parents Guide bullets for injection into the vision prompt.</summary>
    public static string FormatPromptHints(IReadOnlyList<string>? bullets)
    {
        if (bullets is null || bullets.Count == 0)
        {
            return string.Empty;
        }

        var lines = bullets
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Take(MaxBullets)
            .Select(b => "- " + b.Trim());
        var joined = string.Join("\n", lines);
        if (string.IsNullOrEmpty(joined))
        {
            return string.Empty;
        }

        return "\nKnown scenes to watch carefully for (from IMDb Parents Guide):\n" + joined + "\n";
    }

    private static string? NormalizeImdbId(string? imdbId)
    {
        if (string.IsNullOrWhiteSpace(imdbId))
        {
            return null;
        }

        var trimmed = imdbId.Trim().ToLowerInvariant();
        return ImdbIdPattern.IsMatch(trimmed) ? trimmed : null;
    }

    private static int FindNextCategoryBoundary(string slice)
    {
        string[] markers =
        [
            "id=\"advisory-violence\"",
            "id=\"advisory-profanity\"",
            "id=\"advisory-alcohol\"",
            "id=\"advisory-frightening\"",
            "Violence &amp; Gore",
            "Violence & Gore"
        ];

        var best = -1;
        foreach (var marker in markers)
        {
            var idx = slice.IndexOf(marker, 20, StringComparison.OrdinalIgnoreCase);
            if (idx > 0 && (best < 0 || idx < best))
            {
                best = idx;
            }
        }

        return best;
    }

    private static void CollectNudityItemsFromJson(
        JsonElement element,
        bool inNudityContext,
        List<string> bullets,
        HashSet<string> seen)
    {
        if (bullets.Count >= MaxBullets)
        {
            return;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            var localContext = inNudityContext;
            if (element.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
            {
                var idVal = idProp.GetString() ?? string.Empty;
                if (idVal.Equals("nudity", StringComparison.OrdinalIgnoreCase) ||
                    idVal.Equals("advisory-nudity", StringComparison.OrdinalIgnoreCase))
                {
                    localContext = true;
                }
                else if (localContext && idVal is "violence" or "profanity" or "alcohol" or "frightening")
                {
                    return;
                }
            }

            if (element.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String)
            {
                var typeVal = typeProp.GetString() ?? string.Empty;
                if (typeVal.Equals("NUDITY", StringComparison.OrdinalIgnoreCase))
                {
                    localContext = true;
                }
                else if (typeVal is "VIOLENCE" or "PROFANITY" or "ALCOHOL" or "FRIGHTENING")
                {
                    return;
                }
            }

            if (localContext)
            {
                foreach (var key in new[] { "plainText", "text", "plaidHtml" })
                {
                    if (element.TryGetProperty(key, out var textProp) && textProp.ValueKind == JsonValueKind.String)
                    {
                        AddNormalizedBullet(textProp.GetString(), bullets, seen);
                    }
                }
            }

            foreach (var prop in element.EnumerateObject())
            {
                if (bullets.Count >= MaxBullets)
                {
                    break;
                }

                var childContext = localContext ||
                    prop.Name.Equals("nudity", StringComparison.OrdinalIgnoreCase);
                CollectNudityItemsFromJson(prop.Value, childContext, bullets, seen);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (bullets.Count >= MaxBullets)
                {
                    break;
                }

                CollectNudityItemsFromJson(item, inNudityContext, bullets, seen);
            }
        }
    }

    private static void AddNormalizedBullet(string? raw, List<string> bullets, HashSet<string> seen)
    {
        if (string.IsNullOrWhiteSpace(raw) || bullets.Count >= MaxBullets)
        {
            return;
        }

        var decoded = WebUtility.HtmlDecode(HtmlTagPattern.Replace(raw, " "));
        var clean = WhitespacePattern.Replace(decoded, " ").Trim();
        // Skip tiny UI labels or severity headers.
        if (clean.Length < 12 ||
            clean.Equals("None", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("Mild", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("Moderate", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("Severe", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith("Edit", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith("Add content", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("found this", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (clean.Length > MaxBulletChars)
        {
            clean = clean[..(MaxBulletChars - 1)].TrimEnd() + "…";
        }

        if (seen.Add(clean))
        {
            bullets.Add(clean);
        }
    }

    private IReadOnlyList<string>? TryReadCache(string cachePath)
    {
        try
        {
            if (!File.Exists(cachePath))
            {
                return null;
            }

            var json = File.ReadAllText(cachePath);
            var entry = JsonSerializer.Deserialize<ParentsGuideCacheEntry>(json);
            if (entry is null || _utcNow() - entry.FetchedAtUtc > CacheTtl)
            {
                return null;
            }

            return entry.Bullets is not null
                ? entry.Bullets
                : Array.Empty<string>();
        }
        catch
        {
            return null;
        }
    }

    private void TryWriteCache(string cachePath, string imdbId, IReadOnlyList<string> bullets)
    {
        try
        {
            var entry = new ParentsGuideCacheEntry
            {
                ImdbId = imdbId,
                FetchedAtUtc = _utcNow(),
                Bullets = bullets.ToList()
            };
            var json = JsonSerializer.Serialize(entry, new JsonSerializerOptions { WriteIndented = true });
            AtomicFileWriter.WriteTextAtomic(cachePath, json, createBackup: false);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[imdb] Failed to write cache for {imdbId}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    private sealed class ParentsGuideCacheEntry
    {
        public string ImdbId { get; set; } = string.Empty;
        public DateTimeOffset FetchedAtUtc { get; set; }
        public List<string>? Bullets { get; set; }
    }
}
