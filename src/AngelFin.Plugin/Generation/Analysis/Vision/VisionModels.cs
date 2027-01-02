using AngelFin.Plugin.Filters;

namespace AngelFin.Plugin.Generation.Analysis.Vision;

/// <summary>
/// Outcome of the stage-2 vision confirmation pass (PLG-100a, port of the
/// legacy TS <c>visionConfirmEntries</c> return shape): the surviving entries
/// (dropped false alarms removed, confirmed entries rewritten in place) plus
/// the three counters.
///
/// <see cref="ConfirmedEntries"/> lists the entries this pass CONFIRMED with
/// the vision model (entry start timestamp + category + verdict confidence) —
/// the review queue shows the trickplay frame at each timestamp as evidence.
/// Optional so artifacts persisted before it existed still deserialize.
/// <see cref="WindowsAnalyzed"/> counts windows where the vision model
/// returned a recognizable content verdict (regardless of outcome), so callers
/// can tell whether visual analysis actually happened rather than merely being
/// configured or attempted. It is null only on legacy artifacts written before
/// the counter existed; modern results always persist an explicit count
/// (including 0) so an explicit zero cannot be mistaken for a legacy
/// checkpoint.
/// </summary>
public sealed record VisionConfirmResult(
    IReadOnlyList<FilterEntry> Entries,
    int Confirmed,
    int Dropped,
    int Unverified,
    IReadOnlyList<VisionConfirmedEntry>? ConfirmedEntries = null,
    int? WindowsAnalyzed = null,
    int SheetsScanned = 0);

/// <summary>One entry confirmed by the vision model: where the evidence frame sits and why.</summary>
public sealed record VisionConfirmedEntry(long HitStartMs, string Type, double Confidence);

/// <summary>
/// One whole-movie sweep hit with ABSOLUTE timestamps. Timestamps are
/// computed from the sheet set's ACTUAL geometry — never from Jellyfin
/// defaults: <c>tileIndex = sheetIndex * tilesPerSheet + (row - 1) * cols +
/// (col - 1)</c>, <c>StartMs = tileIndex * IntervalMs</c>,
/// <c>EndMs = StartMs + IntervalMs</c>, where <c>tilesPerSheet</c> is
/// <c>TileWidth * TileHeight</c> of the <c>TrickplaySheetSet</c> (grid
/// columns x grid rows, not pixel sizes).
/// </summary>
public sealed record VisionSweepHit(
    long StartMs,
    long EndMs,
    string Type,
    double Confidence,
    string Description);

/// <summary>
/// Outcome of a whole-movie sweep: the hits plus honest sheet accounting.
/// A sheet counts as ANALYZED only when the model replied with a parseable
/// answer (a genuine empty <c>{"hits": []}</c> counts; an empty or garbled
/// reply counts as FAILED — a reasoning model that spends its whole token
/// budget on hidden thinking returns empty content and every sheet lands
/// here). Callers surface <c>SheetsFailed</c> so a sweep that never really
/// looked at anything cannot read as "0 hits = clean movie".
/// <see cref="SummaryEvidenceSheets"/> is a separate observer count for
/// summary disclosure: it only increases for replies that carry genuine sweep
/// evidence under a stricter rule, independent of candidate selection and the
/// legacy <c>SheetsAnalyzed</c>/<c>SheetsFailed</c> accounting.
/// </summary>
public sealed record VisionSweepResult(
    IReadOnlyList<VisionSweepHit> Hits,
    int SheetsTotal,
    int SheetsAnalyzed,
    int SheetsFailed,
    int SummaryEvidenceSheets = 0);

/// <summary>Live per-sheet / per-subgrid progress report from the vision sweep.</summary>
public sealed record VisionSweepProgress(
    int SheetIndex,
    int TotalSheets,
    int SubgridIndex,
    int SubgridCount,
    long WindowStartMs,
    long WindowEndMs,
    int HitsSoFar,
    string Detail);

/// <summary>
/// Options controlling the upgraded Trickplay vision sweep pipeline.
/// </summary>
public sealed record VisionSweepOptions(
    int SubgridSize = 5,
    bool EnhanceTiles = true,
    bool ConfirmTiles = true,
    bool AutoSkipConfirmed = false,
    IReadOnlyList<string>? ImdbSexNudityBullets = null,
    Action<VisionSweepProgress>? OnProgress = null,
    bool IncludeSexNudity = true,
    bool IncludeViolence = true);

/// <summary>
/// Persisted sheet-level accounting for the sweep stage (written beside
/// <c>vision-sweep.json</c>): lets draft assembly know whether any sheet was
/// actually analyzed, even when the sweep produced zero hits.
/// <see cref="SummaryEvidenceSheets"/> is the summary-disclosure evidence
/// count; it is separate from the legacy status fields and defaults to zero
/// when absent from older artifacts.
/// </summary>
public sealed record VisionSweepStats(
    int SheetsTotal,
    int SheetsAnalyzed,
    int SheetsFailed,
    int SummaryEvidenceSheets = 0);
