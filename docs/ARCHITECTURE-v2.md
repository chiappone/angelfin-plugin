# AngelFin Platform Architecture & Specification

> **Status:** DRAFT — for review  
> **Version:** 0.3.8 (2026-12-31)  
> **Supersedes:** v0.3.7 (2026-12-30)  
> **Architecture decision:** two deployable products — Plugin (execution + generation) and Community (distribution + the single UI).  
> **Review checklist:** §12

---

## 1. Vision & Product Thesis

AngelFin is an open, community-powered content-filtering platform for personal media servers. Users watch media they already have through Jellyfin, with machine- or community-authored filters that mute profanity and sexual dialogue or skip unwanted visual content.

Filtering has three separable jobs:

1. **Execution & generation — AngelFin Plugin:** the primary product, installed in Jellyfin. Owns library discovery, filter matching, local caching, preferences, playback orchestration **and filter generation** (subtitle/wordlist/LLM/vision pipeline as scheduled tasks, §6).
2. **Distribution & interface — AngelFin Community:** a hosted Next.js application and PostgreSQL registry for searching, retrieving, saving, publishing, reviewing, forking and versioning filter metadata — and the platform's **single user-facing interface** (timeline editor, review queue, account drafts). No access to users' Jellyfin servers is required; no media hosting.

**AngelFin Studio is retired as a product** (v0.2.4). Generation moved in-plugin; the editor UI lives in Community. The legacy AngelFinApp Next.js codebase survives only as: (a) the TypeScript pipeline reference for the C# port, (b) the timeline component donated to Community, and (c) the migration/export source for existing filters.

The portable AngelFin Filter document (§3) connects both products. Most users need only the plugin; contributors additionally use the Community web app. The hosted community does not perform inference or playback enforcement in v1.

### Non-goals (v1)

- Modifying or re-encoding media files; playback actions are mute and seek.
- Hosting movies, subtitles, audio or Trickplay images in Community.
- Mandatory GPUs, AI subscriptions, accounts for public reads, or extra self-hosted services for consumers.
- Maintaining a Moonfin fork or promising support for every Jellyfin client.
- Plex/Emby, hosted inference, payments and registry federation. Preserve extensibility without building these now.

### Success metrics (proposed)

- Usable, edition-compatible filter coverage for the top 1,000 popular movies, by content category.
- Plugin installs and weekly active filtering sessions (only with opt-in telemetry).
- Community reuse rate, author-to-consumer ratio and percentage of downloads of verified revisions.
- Missed content, false skips/mutes, timing error and unsupported-client rates; measure locally and through voluntary reports.

---

## 2. Roles & Users

| Role | What they do | Requirements |
|---|---|---|
| Consumer | Discover, download and execute community filters | Jellyfin + Plugin; no AI endpoint or Community write token required |
| Reviewer | Review pending revisions in the Community timeline editor; approve, correct or reject before publication | Community web UI; no local media required |
| Fork editor | Copy a published filter and modify timestamps privately, or publish the result as a derived revision | Community web UI; no local media required |
| Automated author | Generate filters from local subtitles and Trickplay | Plugin scheduled task + configured LLM endpoint |
| Subtitle-only author | Generate language/dialogue filters from a local SRT | Plugin generation (subtitle-only path); no vision stages |
| Manual author | Create or correct timestamps in a timeline editor | Community web UI (private draft or fork) |
| Contributor | Generate filter metadata (auto-published for review) and re-publish corrected revisions | Plugin + Community device token (publish scope) |
| Curator/moderator | Review revisions, resolve reports, verify or revoke filters | Community moderation UI |

Browsing and playback should be free and near-zero-config. Private (locally-created) filters remain local only until generation publishes them for review (§6.1); manual/forked web-app drafts can remain private indefinitely. Community accounts may save favorites and pin revisions without exposing a user's entire media library. Community-side review and fork editing (§8.1) make the web UI the platform's only editing/review surface.

---

## 3. AngelFin Filter Document (schema v1/v2 timelines + schema v3 series filters)

One portable JSON contract. Schema v1/v2 describe a single media timeline (movie or one episode timeline); schemaVersion 3 (v0.3.0, §3.6) describes a series filter document carrying one timeline per episode. A logical filter has a stable identity; each published revision is immutable. Local drafts can be edited and exported without a Community account. Example values are illustrative, not verified movie data.

```jsonc
{
  "schemaVersion": 1,
  "filterId": "flt_01HQ...",
  "revisionId": "rev_01HR...",       // assigned on publication
  "revision": 1,
  "supersedes": null,
  "work": {
    "tmdbId": 1316092,
    "imdbId": "tt32897959",
    "title": "Wuthering Heights",
    "year": 2026,
    "mediaType": "movie"
  },
  "edition": {
    "name": "theatrical",
    "runtimeMs": 7200000,
    "frameRate": 23.976,
    "audioLanguage": "en",
    "subtitleFingerprint": null,
    "timelineFingerprint": null
  },
  "coverage": {
    "language": "notAnalyzed",
    "sexNudity": "partial",
    "violence": "notAnalyzed",
    "substances": "notAnalyzed",
    "misc": "notAnalyzed"
  },
  "entries": [
    {
      "startMs": 5273000,
      "endMs": 5310000,
      "recommendedAction": "skip",
      "category": "sexNudity",
      "subcategory": "nudity-brief",
      "severity": 3,
      "label": "Brief nudity",
      "provenance": {
        "source": "vision-sweep",
        "confidence": 0.80,
        "reviewed": false
      }
    }
  ],
  "meta": {
    "label": "Family-friendly (strict)",
    "description": "Illustrative partial visual scan",
    "language": "en",
    "author": { "userId": "usr_...", "displayName": "chris" },
    "license": "CC-BY-4.0",
    "generatedBy": {
      "pipeline": "angelfin-llm-vision",
      "model": "configured-model",
      "generatedAt": "2026-11-27T12:00:00Z"
    },
    "counts": { "mute": 0, "skip": 1 },
    "filteredContentSummary": "The filter recommends skipping 1 segment involving nudity. The highest recorded severity is 3/5."
  }
}
```

### 3.1 Action semantics

- `mute`: video continues; audio is inaudible from `startMs − lead` to `endMs + tail` on a compatible client.
- `skip`: seek forward just before `startMs` to `endMs + landing`.
- `recommendedAction` describes the suggested treatment, not a mandatory user policy. Default: profanity and sexual dialogue mute; sexual activity, nudity and graphic violence skip. Users can override by category/subcategory or disable categories.
- Lead/tail, fade, landing, clustering, review mode and severity thresholds are local preferences, not published timing data. Fades are optional and require client capability; not a v1 contract requirement.
- Store atomic content annotations, including overlapping categories. Compile a normalized playback plan after applying preferences; skip takes precedence over mute during the skipped interval.

### 3.2 Validation rules

Community and the plugin validate against a shared JSON Schema with cross-language test fixtures (TypeScript/Zod from the legacy app and C#). Reject unsupported schema versions (supported: 1, 2, 3), unknown required action/category values and invalid timestamps. Ignore unknown optional fields. For schemaVersion 3 series documents the entry rules below apply per episode against that episode's `edition.runtimeMs` (§3.6).

- Integer millisecond offsets on the media playback timeline; start inclusive, end exclusive.
- `0 <= startMs < endMs <= edition.runtimeMs`; maximum single interval 600,000 ms by default (§7).
- Sort entries by start time; allow overlapping raw annotations, normalize execution intervals.
- Severity is 1–5; machine confidence, when present, is 0–1 and is not a calibrated probability unless validated.
- Counts recomputed on publication. Registry derives author identity, revision metadata and verification status rather than trusting uploaded claims.
- Published revision content is immutable; a digest of canonical JSON can support integrity checks (canonicalization must be specified before implementation).

### 3.3 Media identity and edition matching

A TMDB/IMDb ID identifies a work, not a particular timeline. Theatrical, extended, international and differently paced releases may have incompatible timestamps. Multiple encodes can share an edition if their timelines match.

- Require runtime for publication and matching; preserve optional edition labels, frame rate, audio language and versioned fingerprints.
- Resolve work via Jellyfin ProviderIds; title/year is a discovery fallback only (never used for series documents, see below).
- Compare local runtime, edition hints and available fingerprints before applying filters. Runtime alone is insufficient to prove an exact match.
- **v1 matching predicate (ship with schema validation):** a match is *confirmed* when the TMDB id matches AND local runtime is within ±60s of the edition's declared `runtimeMs` (and edition label matches, if both declare one). Any other case is *unconfirmed* → enforce only after the user explicitly accepts the binding; otherwise report-only. Fingerprint matching extends but never replaces this predicate.
- **Series identity predicate (schemaVersion 3, v0.3.0):** a series filter's identity is the SERIES TMDB id (`work.tmdbId`) + `(seasonNumber, episodeNumber)` + that episode block's `edition.runtimeMs` (±60s predicate, plus edition-label rule when both declare one). A missing series TMDB id on the item, missing episode coordinates, an episode block absent from `episodes[]`, or a runtime mismatch is incompatible/unconfirmed. The title+year fallback is never used for series documents. When the predicate is unconfirmed, the accepted-binding revalidation runs per episode item id and validates against the episode block's runtime (and edition label), not any top-level edition; the persisted binding records the episode block's runtime/label.
- Distinguish confirmed compatible, probable/unconfirmed and incompatible matches. Require local confirmation or stronger evidence before enforcing an unconfirmed match; otherwise offer report-only mode or local generation.
- Bind dialogue filters to the relevant audio language/track; subtitle language alone does not establish spoken-language compatibility. At playback, revalidate the binding when the audio track changes (or the session's track is discovered): if the active track's language is unknown or differs from the filter's `audioLanguage`, degrade `language`-category mutes for that session to report-only rather than muting wrong-track dialogue. Language comparison normalizes across ISO 639-1 and ISO 639-2 B/T forms (including bibliographic codes such as `ger`/`fre`/`cze`/`chi`/`dut`/`rum`/`gre`/`slo`/`per`/`alb`/`arm`/`baq`/`bur`/`geo`/`ice`/`mac`/`mao`/`may`/`tib`/`wel`/`scc`) to a canonical code, trimming and ignoring case; null, blank, `und` and `unknown` stay unknown and take the degrade path. Skips for visual categories are unaffected (they are track-independent for a given edition).
- Cache the selected revision and local media-source binding. Revalidate when a file/edition or audio track changes.
- Defer automatic offset correction, subtitle alignment and perceptual fingerprint matching until after the initial proof of concept. Fingerprint formats and tolerances remain open design decisions.

### 3.4 Coverage and provenance

Coverage per category: `notAnalyzed`, `partial`, or `complete` (the declared analysis scope, not a guarantee of detection). Record method, sampling interval and analysis limitations in provenance as available. A 10-second visual sweep can miss short scenes; zero detections do not establish that a movie is safe.

**Truthful scan evidence (v0.3.3).** Coverage and `meta.method` describe what actually ran, never configuration readiness. Movie/v1 documents may carry an optional `meta.analysis` object and each schema-v3 episode block the same optional `analysis` object (`episodes[i].analysis`); the field names are a cross-repo contract with the Community registry and must not be renamed:

```jsonc
"analysis": {
  "subtitles": {
    "source": "embedded" | "subtitlecat",
    "language": "string or null",
    "cueCount": 0,
    "dialogueWordCount": 0,
    "firstCueMs": 0,
    "lastCueMs": 0,
    "runtimeRatio": 0.0,          // lastCueMs / runtimeMs, or null when runtime unknown
    "checksPassed": false
  },
  "vision": {
    "confirmRan": false,
    "sweepRan": false,
    "sheetsAvailable": false,
    "framesScanned": null         // trickplay thumbnail frames sent to the model; null when no vision stage ran
  }
}
```

- `meta.method` flags reflect actual stage execution: `subtitles` only when cues were acquired; `llm` only when the LLM stage recorded successful parseable chunks under the current LLM configuration fingerprint (`llm-stage.json`: `ran`, `totalChunks`, `succeededChunks`, `failedChunks`, `unparseableChunks`, `totalAttempts`, `model`/`provider`/`endpointUrl`/`configFingerprint`) — a missing legacy evidence file, all-failed/all-unparseable chunks or a resumed job whose configuration changed does NOT claim LLM. Each failed or unparseable chunk is retried a bounded 3 attempts with a short cancellable delay; if any chunk still has not succeeded the llm-classify stage FAILS with the chunk counts (nothing assembled/published, stale `llm.json` removed, resume re-runs the stage); caller cancellation propagates immediately; the deliberate no-LLM path still skips cleanly; `visionConfirm`/`visionSweep` only when the stage was enabled, an LLM endpoint was available, trickplay sheets existed AND it actually scanned something (confirm: analyzed windows > 0 — legacy checkpoints count only persisted confirm/drop decisions; sweep: `vision-sweep-stats.json` `sheetsAnalyzed > 0`, legacy checkpoints only persisted vision output). A skipped stage, missing sheets, zero windows/sheets analyzed or a fully failed scan did NOT run. `vision` is true only when confirm or sweep actually ran.
- Coverage is derived from the same evidence: `language` is `complete` only when the shared subtitle quality gate passed AND, whenever the LLM stage is required (configured AND non-language categories requested), `llm-stage.json` proves every chunk succeeded under the current configuration; if the LLM stage was configured/required but did not fully succeed, or its evidence is missing/partial/from another configuration, language is `partial`. The deliberate word-list-only path (no LLM configured, or no LLM categories requested — language was `complete` before this work) stays `complete` when the subtitle gate passed. Otherwise language is `partial` when requested (or `notAnalyzed` when it was not). A visual category is `partial` only when a subtitle LLM pass or a vision stage that covers it really ran, otherwise `notAnalyzed`; vision confirm/sweep cover `sexNudity` and `violence` (their prompts classify sexual/nudity/violence), while `substances` and `misc` are covered by the subtitle LLM pass only.
- Absent `analysis` means a legacy document: it loads, validates and enforces exactly as before. The Community registry currently strips unknown fields, so publishing documents carrying `analysis` to the current site still succeeds.
- Subtitle evidence scoring (v0.3.3, data-replayed over 328 audited transcripts): the English-likelihood gate first cleans HTML/ASS formatting, bracketed/parenthesized sound descriptions, music-note lines, speaker labels and leading dialogue dashes, normalizes entities/punctuation, and treats 1–2-word short cues as language-ambiguous (excluded from the line ratio when longer dialogue exists). `analysis.subtitles.checksPassed` requires English line ratio ≥ 0.80 AND a non-English stopword ratio ≤ 0.25 (Spanish/French/German/Dutch/Italian/Portuguese stopwords), runtime ratio within 0.85–1.15× with > 0 parsed cues, and at least 15 dialogue words per minute of runtime (minimum 10 words). Below the dialogue floor a track stays USABLE but `checksPassed=false` (language coverage `partial`): the earlier 1 wpm floor was rejected by audit data (bad tracks ~1–2 wpm; genuine low-dialogue films ~6 wpm — Rosario, Night Silence; real near-silent films ~24 wpm — The Substance, Predator: Badlands pass at 15 wpm). Unknown runtime is usable but unverified (`checksPassed=false`).
- Resumed jobs whose old artifacts lack the evidence block reconstruct it from `cues.json` with `checksPassed=false` and language coverage `partial` only when the old acquire-stage detail proves the source; when the source is UNKNOWN the `analysis.subtitles` block is OMITTED entirely instead of guessing, vision evidence still stands and language coverage stays `partial`. They never claim checks passed, and the assemble-draft stage says checks were not verified for the legacy acquisition artifact.

Sources: `wordlist`, `llm`, `vision-confirm`, `vision-sweep`, `manual`, `imported`. Keep generation method, entry review, full-timeline review, edition match and moderator verification separate. Verification is revision-specific. Human review can outperform automated generation; do not rank filters solely by pipeline type.

Optional `meta.filteredContentSummary` is a plain nonblank string of at most 600 characters generated deterministically offline once from the final normalized draft entries. It summarizes categories/actions with a closed safe taxonomy (an allowlist of unambiguous subtype terms/synonyms; every other subtype falls back to the neutral broad-category wording), aggregates repeated displayed phrases, never quotes labels, words, paths or evidence, omits unknown severity, is absent on legacy documents, and when no verified visual analysis actually succeeded (not merely when vision is configured) appends one explicit three-state limitation computed from recorded stage outcomes, not inferred from final-entry provenance alone: a trusted visual analysis omits any limitation; otherwise if any vision stage changed the recommendations (confirm confirmed or dropped an entry — promotion keeps `llm` provenance and a drop removes the entry — sweep added entries, or vision provenance) the summary carries the neutral limitation `Visual analysis could not be verified.`; only when no vision decision affected the result does it use the subtitle-only disclosure. Normal, broad and compact prose use the same state, never claiming verified vision or calling the summary subtitle-only when vision influenced it. Visual-analysis evidence is tracked separately from candidate decisions and legacy sweep status accounting (the summary is an observer only and never gates, drops or rewrites sweep candidates or legacy `sheetsAnalyzed`/`sheetsFailed` counts): a confirm reply counts only when the verdict object carries a top-level content verdict field and no meaningful top-level `error`/`errors` payload (explicit negatives count; empty objects, error payloads, suffixed property names, quoted diagnostics, confidence-only or arbitrary braced text does not; error/errors is accepted in both property orders and shared with sweep), and a sweep counts only when `vision-sweep-stats.json` reports `summaryEvidenceSheets` from a reply without a meaningful top-level `error`/`errors` payload that carries a genuine top-level empty `hits` array or recognizable hit objects as direct elements of that array (unrelated arrays, error replies with placeholder arrays in either property order, sibling example objects, quoted diagnostics or hits nested inside an error payload do not count). Malformed wrappers with bare property names are credited only when the isolated `hits` value parses as a structured JSON array passing the same direct-element checks; nested arrays or unverifiable fallback values are conservatively not credited. Malformed-wrapper JSON-quoted property names are decoded before semantic checks (for example `"\u0065rror"` is treated as `error`, so a meaningful escaped `error`/`errors` payload is not credited), while Malformed-Unicode decoding failures in JSON names or string values (for example a lone escaped surrogate) yield no trusted evidence for that reply only: the observer forces decoding of names/values (including malformed-wrapper and isolated-array fallbacks) and fails closed locally without aborting generation, changing legacy candidates/status, or discarding evidence from other replies, while valid Unicode escapes still count. The gore subtype stays specific only for explicit `gore`/`gory`; `guts`, `dismemberment`, `mutilation` and similar terms fall back to broad violence wording, while `graphic violence` remains specific. Legacy checkpoints without the new counters are honored only through persisted positive evidence (confirm/drop decisions or persisted sweep hits) for verified analysis; an explicit modern zero is authoritative for verified analysis and never reclassified through legacy fallback, but persisted confirm/drop decisions still mark that the vision stage changed recommendations and therefore select the neutral limitation rather than subtitle-only wording. An empty filter reports that no mutes or skips are recommended — not that content is safe.

### 3.5 Revisions and composition

Stable `filterId`, immutable `revisionId`, monotonically increasing revision and optional `supersedes`. Support explicit revision pins, rollback, revocation and conditional fetch (ETag). Do not silently replace an active session's filter; apply approved updates at the next playback start. One selected filter per media source in v1; allow future composition without losing provenance.

**One chain per series (v0.3.0).** A series filter is deployed locally as one file per series (`<title-slug>.json`, hyphenated title slug) with `filterId` `flt_<series-slug>_<year>` (underscore slug of the series title; the registry assigns the canonical chain id on first publish). Later series generation batches publish a NEW REVISION of the same chain; every series revision is a whole-series revision assembled from the latest completed draft per episode across all batches of the series.

### 3.6 Series filter documents (schema v3, v0.3.0)

Normative contract for schemaVersion 3 series filter documents. The plugin (`Filters/FilterDocument.cs`, `Filters/FilterEpisode.cs`, `Filters/FilterLoader.cs`) and Community (`src/lib/schema-v1.ts`) enforce the same rules; v1/v2 documents are unchanged.

```jsonc
{
  "schemaVersion": 3,
  "filterId": "flt_breaking_bad_2008",
  "revision": 1,                       // omitted when unset; assigned on publication
  "work": {
    "tmdbId": 1396,                    // SERIES TMDB id (required, positive int)
    "imdbId": "tt0903747",             // optional
    "title": "Breaking Bad",           // series title (required)
    "year": 2008,                      // series year (optional)
    "mediaType": "series"              // required (case-insensitive compare)
  },
  "episodes": [
    {
      "seasonNumber": 1,               // required int >= 0
      "episodeNumber": 1,              // required int >= 0
      "episodeTitle": "Pilot",         // optional
      "episodeTmdbId": 62085,          // optional positive int
      "edition": { "name": "theatrical", "runtimeMs": 3480000, "frameRate": null, "audioLanguage": null },
      "coverage": { "language": "complete", "sexNudity": "notAnalyzed", "violence": "notAnalyzed", "substances": "notAnalyzed", "misc": "notAnalyzed" },
      "entries": [ /* standard v1 entry objects */ ]
    }
  ],
  "meta": { /* same FilterMeta as v1/v2, incl. generatedBy/counts; filteredContentSummary optional */ }
}
```

- **One document per series:** `work.tmdbId` is the SERIES TMDB id (required, > 0), `work.mediaType` is `"series"` (required, case-insensitive), `work.title` is required; `work.year` and `work.imdbId` are optional. Document-level keys are limited to `schemaVersion`, `filterId`, optional `revisionId`/`revision`/`supersedes`, `work`, `episodes` and `meta` (the plugin's assembled drafts serialize `schemaVersion`, `filterId`, `revision` when > 0, `work`, `episodes`, `meta`).
- **`episodes[]`:** required and non-empty; sorted ascending by `(seasonNumber, episodeNumber)`; coordinates unique (duplicate or unsorted blocks are rejected). Each block carries `seasonNumber` and `episodeNumber` (>= 0), optional `episodeTitle`/`episodeTmdbId`, an `edition` object (`name`, `runtimeMs > 0`, optional `frameRate`, `audioLanguage`), optional `coverage`, optional `analysis` (same truthful-evidence shape as movie `meta.analysis`, v0.3.3), and `entries[]` using the exact v1 entry shape (no invented fields).
- **Entry rules identical to v1, applied per episode against that episode's `edition.runtimeMs`** (§3.2): `0 <= startMs < endMs <= edition.runtimeMs` (runtime clamp option as in v1), maximum single interval 600,000 ms, entries sorted by `startMs`, known `recommendedAction` and category, severity 1–5, confidence 0–1, plus per-episode cumulative skip (15% warning / 50% hard default) and mute (30% default, configurable) caps. v1/v2 entry validation stays byte-identical.
- **No top-level timeline fields:** v3 documents never carry top-level `edition`, `entries` or `coverage`. Top-level `entries` must be empty and serializers omit all three keys entirely; an emitted empty top-level `edition` would fail validation (`runtimeMs > 0`), so v3 writers emit only the keys listed above.
- **Loader / schema version:** the plugin loader and Community schema accept schemaVersion 1, 2 or 3; any other version is rejected. `episodes[]` is rejected on schemaVersion 1/v2 documents.
- **Absent episode block = not covered:** an episode missing from `episodes[]` is not covered by the filter — never silently treated as clean or filtered at playback. Partial generation is allowed: episodes whose generation produced no usable draft are simply absent from `episodes[]`, and the document still validates and enforces for the covered episodes.

### 3.7 JCF sidecar import

The plugin can import Jellyfin Content Filter / MovieContentFilter WebVTT sidecar files (`.jcf`) next to a media file and translate them into an in-memory AngelFin filter document during playback matching. This is a **local import only**: fetching filters or cues from VidAngel (or any other external service) is out of scope — no API client, credentials or network calls are added.

- **Format and rejection:** the first non-blank line must be `WEBVTT JCF` or legacy `WEBVTT MovieContentFilter` (UTF-8; BOM, CRLF and leading blank lines tolerated). Any other input is rejected with `FormatException`. The `NOTE` block supplies optional `TITLE`/`YEAR`/`IMDB`/`SOURCE`. Modern cue blocks carry `category`/`channel`/`action`/`description` lines; legacy MCF cue lines are `category=intensity=channel`. Malformed cue blocks and unknown lines are skipped and counted, never fatal.
- **Sidecar naming:** for media file `<dir>/<stem>.<ext>`, look for `<dir>/<stem>.jcf` first, then `<dir>/<stem>.JCF`. Parsed/converted results are cached per sidecar path + `LastWriteTimeUtc` + length. IO/parse/validation errors log one warning per file fingerprint and are treated as no sidecar; playback never fails.
- **Precedence:** JSON filter documents loaded by `FilterLoader` keep precedence. The sidecar for `snapshot.ItemId` is evaluated only when no JSON document produces a `Confirmed` match. A matched sidecar logs an info line with filter id, entry count and path. If the snapshot lacks the required TMDB id (movie `TmdbId`, episode `SeriesTmdbId`), or runtime, the sidecar cannot confirm and is ignored, preserving existing report-only/no-enforcement behavior.
- **Document shape:** the imported document is built from the playing snapshot. A movie item yields schemaVersion 1 (`work.mediaType: "movie"`, `work.tmdbId` = snapshot TMDB id, `edition.runtimeMs` = snapshot runtime). An episode item yields schemaVersion 3 with one episode block (`work.mediaType: "series"`, `work.tmdbId` = series TMDB id, `episodes[0]` with `seasonNumber`/`episodeNumber`, `edition{name:"jcf", runtimeMs}`) so `EditionMatchService.DecideSeries` confirms it. `filterId` is deterministic `jcf_<itemId N format>`, `revision` 1, `revisionId` null. Every entry uses `provenance{source:"imported", reviewed:false}` with `confidence` null; all five coverage categories are `partial`; `meta.label` is `"JCF import"`, `meta.description` mentions the JCF `SOURCE` line (or the sidecar file name when absent), and `meta.counts` recomputes mute/skip.

**Category / action / severity mapping (normative):**

| JCF category prefix | AngelFin category | Subcategory | Notes |
|---|---|---|---|
| `Structural.*` | — (dropped) | — | Credits/IntroRecap/Timestamps never emitted; counted as dropped |
| `Language.*` | `language` | kebab-case suffix | e.g. `GeneralProfanity` → `general-profanity` |
| `SexAndNudity.*` | `sexNudity` | kebab-case suffix | e.g. `PartialNudity` → `partial-nudity` |
| `SexualReferences.*` | `sexNudity` | kebab-case suffix | e.g. `ExplicitWords` → `explicit-words` |
| `Violence.*` | `violence` | kebab-case suffix | e.g. `Gore` → `gore` |
| `Substances.*` | `substances` | kebab-case suffix | e.g. `IllegalDrugs` → `illegal-drugs` |
| `Medical.*` | `misc` | kebab-case suffix | e.g. `Events` → `events` |
| legacy bare `VIOLENCE` / `SEX` / `LANGUAGE` / `DRUGS` / `SUBSTANCES` / `FEAR`, unknown | `violence` / `sexNudity` / `language` / `substances` / `misc` | `null` | unknown or anything else → `misc` |

- **Action:** `channel: audio` → `mute`; `channel: video` or `both` → `skip`; missing channel falls back to the JCF `action` (`mute` → `mute`, otherwise `skip`). Legacy MCF cues default `action: skip`.
- **Severity (by taxonomy prefix + kebab subcategory; default 3):**
  - 5: `violence.gore`, `violence.disturbing`, `sexNudity.graphic`, `sexNudity.sexual-assault`
  - 4: `violence.graphic`, `sexNudity.full-nudity`, `sexualReferences.explicit-words`, `language.racial-and-bigoted-slurs`
  - 3: `violence.moderate`, `sexNudity.implied-sex`, `sexNudity.physical-intimacy`, `sexNudity.partial-nudity`, `substances.illegal-drugs`, `language.blasphemy`
  - 2: `violence.mild`, `violence.jump-scares`, `substances.tobacco`, `substances.alcohol`, `language.general-profanity`, `medical.events`, `sexualReferences.contextual-dialogue`, `sexualReferences.visuals`
  - 1: `sexNudity.mild`, `medical.bodily-functions`
- **Label:** JCF `description` whitespace-collapsed/trimmed and capped at 240 characters; when absent, a humanized taxonomy label (e.g. `Gore`, `General profanity`).
- **Normalization before validation:** `endMs <= startMs` becomes `startMs + 1000`; entries with `startMs >= runtimeMs` are dropped; `endMs` is clamped to `runtimeMs`; intervals longer than 600,000 ms are split into sub-intervals of at most 600,000 ms; entries are stable-sorted by `startMs`; then cumulative per-action caps (plain `endMs - startMs` sums) are trimmed from the end (chronological prefix rule) until skip is ≤ 50% and mute is ≤ 30% of runtime, and the dropped count is reported. The produced document always passes `FilterLoader.Validate`.

---

## 4. Filter Preferences Document (Plugin-side)

Per Jellyfin user, with server defaults. Proposed starting values, subject to Moonfin timing tests:

```jsonc
{
  "muteLeadMs": 1500,
  "muteTailMs": 200,
  "skipLeadMs": 800,
  "skipLandingMs": 500,
  "clusterSkipGapMs": 60000,
  "categories": {
    "language": true, "sexNudity": true, "violence": true,
    "substances": false, "misc": true
  },
  "actionOverrides": {},
  "minSeverity": 1,
  "onlyReviewed": false,
  "mode": "enforce"
}
```

Modes: `enforce`, `notify` (if supported), `report-only`. The §7 skip hard cap is measured on the union of the unclustered flagged skip cues — never on cluster-expanded spans or padding — before any clustering; same-category skip clustering then runs with the default 60s gap (the value validated live on Wuthering Heights across 15s/30s/60s experiments; a user preference adjustable per-user in the plugin), language/mute entries never merge, and no cluster block may span more than 120,000 ms (a cue that would extend a block past the span starts a new non-overlapping block at that cue). Split mutes around skip spans (skip precedence), apply the 30% mute cap, and clamp padding to runtime. Never unmute a user who was already muted where state is observable. Provide a clear local status when a category lacks coverage or a client cannot enforce an action. Do not silently claim filtering succeeded.

---

## 5. System Architecture

```mermaid
flowchart TD
    C[AngelFin Community - hosted Next.js + PostgreSQL - single UI]
    subgraph Local[User-controlled environment]
      P[AngelFin Plugin - C# inside Jellyfin - execution + generation]
      M[Local media / subtitles / Trickplay]
      A[Configured LLM endpoint - local GPU or external provider]
      J[Jellyfin playback client - Moonfin first]
      P -->|Jellyfin APIs| M
      P <-->|Inference: LLM + vision| A
      P -->|Session commands / segments| J
      P -->|HTTPS: filter metadata only| C
    end
```

### 5.1 Deployable products

| Product | Technology / location | Responsibilities |
|---|---|---|
| AngelFin Plugin | C#/.NET, inside Jellyfin | Library events, edition matching, Community client, local cache, user preferences, playback enforcement — plus **filter generation** (§6): subtitle acquisition, wordlist + LLM classification, vision confirmation/sweep, draft assembly, submission to Community |
| AngelFin Community | Hosted Next.js + PostgreSQL | Public catalog, search/download, account favorites, immutable revisions, publication, moderation and reports. Hosts the platform's **single timeline editor** for all human work: reviewing pending revisions, editing private drafts, and fork editing of published filters (§8.1) — metadata/timestamp editing only; no generation, media or inference hosting |

Suggested logical code boundaries: `angelfin-plugin`, `angelfin-community` and a shared schema directory/package. A monorepo or separate repositories are both acceptable; avoid premature code duplication. There is **no Studio service** (retired v0.2.4): generation runs in the plugin as scheduled tasks; the plugin's dashboard surfaces generation progress/status; all human review and editing happens in Community.

### 5.2 Plugin as control plane

- Discover newly added/updated items and scan selected libraries via Jellyfin scheduled tasks.
- Search Community in bounded batches before generating anything; disclose that queries reveal requested work identifiers to the registry. Provide opt-out of the search phase (generation still requires Community connectivity for the mandatory auto-publish, §6.1).
- Match a compatible revision, fetch/cache locally and bind it to the media source.
- If no acceptable filter exists and generation is enabled, the plugin queues a local generation job (§6). Otherwise mark the item as uncovered; playback must not be described as filtered.
- Store private filters and local preferences; expose generation/review links and the manual Publish retry/revision action.
- Serve as the playback coordinator. Playback enforcement must never block on generation work: generation runs in scheduled tasks at idle priority, one item at a time, and is cancellable.
- Consumers require no AI endpoint or Community write token. A registry outage does not prevent use of valid cached filters; report stale status.
- Pre-flight library compatibility: the Filters dashboard tab's Compatibility column shows, per loaded filter, whether a local library file can satisfy the edition-match gate (movie: TMDB id + runtime within ±60 s; series: series TMDB id + episode coordinates + per-episode runtime), with a compact compatible / incompatible / no library file summary over the search-filtered filters. A Deploy-from-Community result carries the same note. Evaluation uses the local inventory snapshot only (never uploaded) and is advisory — playback still runs the authoritative match gate.
- Filter-ready tagline indicator (plugin v0.5.4.0): for every Jellyfin item the playback edition-match gate would enforce (`MatchOutcome.Confirmed` via the existing `EditionMatchService.Decide` decision — movie: loaded v1/v2 document TMDB id + runtime ±60 s; episode: loaded v3 series episode block runtime match; series item: at least one episode ready), the plugin replaces the item's Tagline with the exact single-line text `AngelFin filter ready` so every client's detail page shows it (Moonfin renders `DetailSection.tagline` in all detail styles; Jellyfin Web renders `Taglines[0]`). The original tagline (may be null/empty) is recorded in `DataPath/angelfin/tagline-indicator.json` (atomic write) before the first write and restored when the item stops being ready; a user-edited tagline is never clobbered on restore. Kept consistent across metadata refreshes by an `ICustomMetadataProvider<Movie|Series|Episode>` (runs after remote providers merge, before save; trivial constructor, idempotent, error-swallowing) plus a startup + 5-minute interval reconcile scheduled task (also triggered best-effort after local filter deploy/delete). No config toggle, UI or route; non-ready items are never written; JCF sidecars are not evaluated for the indicator.

### 5.3 Plugin playback model (v1)

Moonfin is the first validation target, using an unmodified client. Other clients are supported only after capability testing. The current Node watcher is a migration fallback, not a second simultaneous executor.

- Subscribe to Jellyfin playback start/progress/stop events and available pause/seek state. Resolve the selected media source, filter revision and user preferences before enforcement.
- Playback reports may be infrequent. Maintain a monotonic estimated playback clock anchored to the latest client position, schedule commands between reports, and reconcile on fresh events. Stop extrapolation on pause, known buffering, stale or unreliable state; invalidate timers on seeks, session changes and disconnects. A reported-position deviation beyond the seek tolerance is classified as a seek even after a paused or stale (> StalenessThreshold, default 5 s) report gap: paused reports compare against the held anchor position with no extrapolation, stale gaps clamp the expected advance to StalenessThreshold (while continuous playback that advanced in step with wall time is not flagged), so a same-position resume after an idle gap is not a seek while a large jump is.
- Mute via supported session Mute/Unmute commands, preserving user mute state when observable. Port the existing watcher's `mutedByUs` / `userWasMuted` behavior and handle manual volume changes, passthrough and unsupported controls. Do not assume command acceptance proves audible muting.
- Skip via supported SeekTo commands or native Media Segments where appropriate. Track pending seeks and acknowledgments; avoid repeated seek loops, and rearm appropriately if a user deliberately seeks backward. A user seek starts a grace window and suppresses only the block(s) containing the landing point until the playhead leaves that block's window on either side (before start − lead or at/after end + landing); seeking back before the block lets it fire normally again. Do not execute native skip and remote skip for the same interval.
- Compile normalized intervals with skip precedence, handle overlapping mutes, and cancel pending actions at session end. Reconcile plugin-owned mute on stop/disable where possible.
- Validate actual audio/video behavior, not only API success, against pause, seek, resume, buffering, disconnect, concurrent users and audio passthrough scenarios.
- If reliable remote muting cannot be achieved, expose the limitation and pursue a generic upstream auto-mute segment capability in Jellyfin/Moonfin. Do not require a fork or automatically substitute skip for mute without user consent.

### 5.4 Deployment and connectivity

The plugin runs wherever Jellyfin runs; generation uses Jellyfin's own file access (subtitles, Trickplay sheets are local) and an explicitly configured LLM endpoint. The LLM endpoint can be local (Ollama/vLLM, e.g. a GPU box on the LAN) or an explicitly configured external model API. External inference may transmit subtitles/images to that provider; require separate consent and disclose the provider/data flow in plugin configuration. No such inputs are sent to Community. Secrets stay local, never in filters or job logs.

### 5.5 `/AngelFin/*` API authorization (security hardening)

- **Default deny, administrator only.** Every `/AngelFin/*` MVC action requires Jellyfin's `RequiresElevation` policy (`MediaBrowser.Common.Api.Policies.RequiresElevation`, confirmed in Jellyfin 12.4 packages/source: the policy requires `ClaimTypes.Role = UserRoles.Administrator`). All plugin controllers carry explicit `[Authorize(Policy = Policies.RequiresElevation)]`; `AngelFinAuthorizeConvention` adds the same policy to every controller in `AngelFin.Plugin.Api`, so a new controller/action is protected by default. A reflection test fails if any HTTP action is neither protected nor on the short explicit allow list.
- **Allow list for anonymous requests** (in `AngelFinRouteAllowList`): **EMPTY**. Every `/AngelFin/*` route requires the administrator policy, including `GET /AngelFin`, `/AngelFin/dashboard`, `/AngelFin/generate` and `/AngelFin/styles.css` (the Jellyfin settings page embeds its own CSS and never loads `styles.css`; there is no standalone page outside Jellyfin). Anonymous requests get 401, normal users 403, administrators the HTML/cards that the settings page loads via scripted requests. Removed standalone-only inline scripts and stylesheet links from the server-rendered card pages; the settings JS owns all behavior and forms.
- **Browser requests.** The settings/config page JS (`AngelFinSettingsPage.js`) obtains the Jellyfin Authorization header at request time from the web client's own `window.ApiClient` (`getAuthorizationHeader()` with an `accessToken()` fallback) and uses scripted `fetch` for every `/AngelFin/*` request. All server HTML is markup-only (no standalone inline scripts or stylesheet links); the settings JS owns all card behavior and converts native form posts to scripted requests, including filter delete, prefs save, community fetch, publish confirmation and publish-as-new; the settings shell's flow helper imports any server-rendered result/confirmation card so those forms work in-shell. Tokens are never put in a URL, page markup, log, or plugin-owned storage.
- **Watcher claims.** `GET /AngelFin/claims` is administrator-protected and keeps its wire shape (`plugin`, `claimSessions`, `sessions[].sessionId/claimedAtUtc`). The AngelFinApp mute-watcher already sends `Authorization: MediaBrowser Token="<Jellyfin API key>"`; Jellyfin API keys are treated as API-key authentication (`IsApiKey`) and Jellyfin 12.4 `CustomAuthenticationHandler` maps that to `UserRoles.Administrator`, so no app change is needed as long as the watcher's configured Jellyfin API key is a valid API key (or admin session token) — never a normal user token. Watcher runs over Tailscale direct to Jellyfin; it is currently disabled. Probe failure remains fail-open (non-200 -> no claims known), so a missing/invalid key would make the watcher double-enforce while the plugin claims; verify claims with the API key before enabling it.
- **Endpoint probes.** `POST /AngelFin/generation-config/models` accepts only absolute http(s) base URLs; a saved LLM API key fallback is sent only when the requested baseUrl has the same origin (scheme+host+port) as the saved endpoint. `POST /AngelFin/test-connection` also restricts base URLs to absolute http/https before probing.
- **Callers/transition (safe order).** Operator/nightly scripts that POST/GET `/AngelFin/*` must send the Authorization header **before** the plugin is deployed (the current plugin ignores it, so this is backward-compatible): update the scripts to read a Jellyfin API key from an environment variable (e.g. `ANGELFIN_JELLYFIN_API_KEY`) exported from an owner-only 0600 file (`~/.config/angelfin/jellyfin-api-key`) by their launch wrappers, and add `Authorization: MediaBrowser Token="<key>"` to every `/AngelFin/*` request (never in the command line, logs, stdout, or a URL). Known callers: `~/.hermes/scripts/angelfin_nightly.py` (`http_json`: GET `/AngelFin/generation-config`, POST `/AngelFin/generation-jobs`), `angelfin_vidangel_nightly.py` (`install_filter`: POST `/AngelFin/community/fetch`), `angelfin_vidangel_tv_sweep.py` (POST `/AngelFin/community/fetch`), plus the launch wrappers (`angelfin-nightly-launch.sh`, `angelfin-vidangel-launch.sh`) that must export the env var. The repo's own scripts/docs curl examples are updated to carry the header. Distinct Jellyfin API key should be created for AngelFin automation and revoked on rollback/rotation.
- **Post-deploy verification and rollback trigger.** Run `scripts/post_deploy_auth_check.py` immediately after deploy with a Jellyfin API key and a guide already installed at its current approved revision (`ANGELFIN_IMPORT_CHECK_FILTER_ID`, optional revision assertion): all anonymous GETs (including `/AngelFin`, `/dashboard`, `/generate`, `/styles.css` and `/Users` control) must return 401 first, then only the proven-harmless anonymous POST probes, then admin API-key access for settings/dashboard/generate/styles/claims, then one Community import call that writes nothing new (same already-installed revision). No anonymous POST to `generation-config` is ever sent live; all POST routes are covered in the disposable rehearsal. Any failure prints `ROLLBACK TRIGGER` — roll back the plugin binary immediately (scripts that send the header keep working against the old plugin, which ignores it). The mute watcher must stay off until the claims check passes.

### 5.6 Filter synchronization (plugin)

Wave 1 (spec Priority 1) adds local, deterministic filter-timeline synchronization so a community filter authored against one release can be aligned to a different local release of the same movie or TV episode. **Playback transform before plan compile:** `PlaybackEnforcementCoordinator.EnsureState` resolves the effective correction once per session via `IFilterSynchronizationService.ApplyForPlayback` and compiles the plan from the transformed COPY of the timeline; the pre-sync timeline keeps serving bindings, titles, audio binding and pending candidates, and progress events never re-apply the correction. Pure engines live in `Synchronization/` (no `MediaBrowser.*` references) and include the data model (`SynchronizationState`/`SynchronizationMethod` exact §11 names, `SynchronizationKey` with sanitized+hashed storage keys, `SynchronizationResult`/`ManualTimingAdjustment` with exact camelCase JSON fields), tolerant atomic JSON stores (`DataPath/angelfin/synchronization/{settings.json,results/,manual/}`), the immutable `TimelineTransformer` (`localMs = round(referenceMs * scale + offset)` once, AwayFromZero, clamp/drop rules, `AnyChange == false` returns the same instance, never mutates the input document), and `FilterSynchronizationService`. **Manual first:** per-record manual overrides (>1500 ms runtime change ⇒ requires re-confirmation; per-record disable flag) take precedence over cached automatic results. **Automatic report-only default:** automatic results apply only when `reportOnly == false && autoApplyHighConfidence == true`, gated by status/confidence/offset/scale/drift/version/freshness; stale `algorithmVersion`/`settingsVersion` cache entries are never applied. Dashboard Filters rows gain a `Timing` action opening an in-card `#afSyncPanel` fragment (`GET /AngelFin/synchronization`) with status summary, ±100 ms / ±500 ms / ±1 s deltas, numeric entry, preview (original vs adjusted timestamps, ≤12 samples), reset, disable toggle, and diagnostics; all endpoints are administrator-only, form/JSON-capable, and never throw into playback or request handling. `docs/SYNCHRONIZATION.md` carries the full contract; W3–W5 add drift, edition detection, scheduling, fingerprints and audio on these interfaces.

Wave 2 (spec Priority 2) adds the offline subtitle-anchor synchronization analyzer on the same interfaces and stays pure/deterministic (no LLM, no GPU, no external service, no media modification, no upload; no `MediaBrowser.*` in the analyzer). `TextNormalizer` canonicalizes filter labels and local cue text (lowercase, HTML/SDH/music cleanup, ASCII punctuation) and matches exact, masked wildcards (`* # @ $ %` → 0..3 alphanumerics), elongation and ellipsis truncation with a ≥ 2-token rule. `AnchorExtractor` turns distinctive dialogue entries into anchors (wordlist entries recover the cue start as `StartMs + CuePadMs`, weight scaled by tokens + uniqueness; other provenance is flagged lower-confidence; generic labels are never anchors). `SubtitleAnchorMatcher` matches anchors to cues, disambiguates ambiguous anchors against a preliminary weighted-median offset (`min(toleranceMs, max(150 ms, 2×MAD))`, weight × 0.6), enforces one cue per anchor and strictly increasing local times. `OffsetEstimator` fits a constant offset with weighted median + MAD + iterative inlier consensus (tolerance clamped 150–400 ms) and validates every-5th held-out anchors. `ConfidenceModel` combines seven deterministic components (anchor/inlier/coverage/residual/p95/uniqueness/holdout) with hard gates (`minMatchedAnchors` 10, `minTemporalCoverage` 0.60, `minInlierRatio` 0.80, `maxMedianResidualMs` 200, `maxP95ResidualMs` 500, `minHoldoutCoverage` 0.60 when ≥ 3 holdout anchors), halves and clamps confidence on failure, maps `AlreadyAligned`/`ConstantOffset`/`LowConfidence`/`InsufficientEvidence`, caps at 0.75 when runtime is unknown, multiplies 0.85 for lower-confidence-only anchors, and emits a ≤ 4 KB camelCase diagnostics JSON with numeric components + gate names (no cue text, no paths). `TimingOnlyMatcher` covers wordlist-only generic timelines (histogram over ±600 s/100 ms bins; ≥ 10 aligned events, ≥ 3 per third; confidence ≤ 0.6, `SubtitleTimingOnly` appended to the method enum, report-only until approved and enabled). `ILocalSubtitleSource` + `JellyfinLocalSubtitleSource` acquire local subtitles (embedded text tracks via the existing multi-track provider, sidecars beside the media file, optional subtitlecat fallback gated by `enableSubtitlecatFallbackForSync`; shared quality gate; hashed `SubtitleKey`; never logs text). `FilterSynchronizationService.AnalyzeAsync` invalidates the cached result, resolves the local subtitle set and the filter/episode timeline (`AngelFinRuntime.Filters` + `EffectiveTimeline.ForEpisode`), runs the analyzer under a `backgroundAnalysisConcurrency` semaphore and persists the result; `ApproveAsync` sets `approvedForEnforcement`; `Invalidate` deletes only the cached result. `ApplyForPlayback` applies approved automatic results bypassing report-only (still gated by status/confidence/offset/scale/drift/freshness); `SubtitleTimingOnly` requires `enableTimingOnlyMatching` AND approval. New administrator-only endpoints `POST /AngelFin/synchronization/analyze`, `/reanalyze` (invalidate + analyze) and `/approve`; dashboard `Analyze timing` / `Reanalyze` buttons are wired and `Apply correction` approves an automatic result; summary shows temporal coverage, review reason and approval state. Linear drift and edition-change detection remain W3; deterministic synthetic fixtures (including adversarial shuffled-label, duplicate-dialogue, decoy-outlier and generic-label cases) live under `tests/AngelFin.Plugin.Tests/Synchronization/` + `Fixtures/Sync/`.

Wave 3 (spec Priority 3) adds linear drift estimation and model selection (`DriftEstimator`: constant weighted-median vs robust weighted least-squares linear fit on matched anchors, deterministic every-5th holdout split, linear accepted only when holdout median residual ≤ 0.7× constant and ≥ 40 ms smaller, training inlier ratio ≥ `minInlierRatio`, anchors cover all runtime thirds (`driftMinAnchorsPerThird`), and known frame-rate ratios (23.976 = 24000/1001, 29.97 = 30000/1001) snap only within `driftSnapTolerance` ±0.0008 with offset recomputed from the snapped scale as diagnostic hints), edition-change/discontinuity detection (`EditionChangeDetector`: greedy piecewise-constant median segmentation with 0.5×`editionChangeMinJumpMs` complexity penalty, ≥ `editionChangeMinAnchorsPerSegment` anchors per segment, jumps ≥ `editionChangeMinJumpMs`, bounded by `editionChangeMinSegments+4`, near-end segments after 88 % runtime noted; classified `PossibleDifferentEdition` + `RequiresReview` + never auto-applied only when piecewise materially beats both constant and linear on the shared holdout split and the global model leaves a segment above `maxMedianResidualMs`, storing additive `discontinuityReferenceMs/LocalMs/DeltaMs/SegmentCount` fields and numeric `editionChange` diagnostics with approximate location/delta; drift wins over piecewise for smooth changes), the persistent resumable cancellable analysis queue (`analysis-queue.json`: Queued/Running/Done/Failed/Canceled, dedupe by key, 3-attempt cap, explicit-reanalyze Done re-enqueue, cancel Queued only, crash resume without attempt increment, paused flag) + stats (`analysis-stats.json` cumulative + per-run counters incl. median/p95 residual and best-effort peak working set), the scheduled task `AngelFin — Analyze Filter Timing` (`angelfin-sync-analyze`, 30-minute interval, no startup enqueue, bounded `backgroundAnalysisConcurrency` drain, cancellation re-queue, progress forwarding via `ScheduledTaskAdapter`, concrete `SynchronizationAnalysisJellyfinTask` registered in `AngelFinServiceRegistrator`), opt-in `autoAnalyzeOnDownload` hook in `FetchCore` (bounded ≤ 50 candidates, best-effort, shared `SynchronizationMediaCandidates` resolver), administrator-only queue endpoints (`GET /AngelFin/synchronization/queue`, `POST queue/pause|resume|cancel|scan`; scan default 25/max 200 unprocessed candidates, kicks the task), Wave-3 settings (`driftMinAnchorsPerThird`, `editionChangeMinJumpMs`, `editionChangeMinAnchorsPerSegment`, `editionChangeMinSegments`, `driftSnapTolerance`, `timingOnlyMaxConfidence`, clamped + patch/form-capable) and the Timing-section admin `Filter synchronization` block with its own save button + dashboard PossibleDifferentEdition warning and queue controls. Piecewise enforcement remains a future data-model-only follow-up; audio and benchmark remain W5. §5.6 amended.

Wave 4 (spec Priority 4) adds versioned, text-free timing fingerprints: optional `meta.synchronization` on movie/v1-v2 documents and `episodes[i].synchronization` per schema-v3 episode block (fields exactly `version`, `method: "subtitle-timing"`, `sourceRuntimeMs`, optional `sourceFrameRate`, `windows[]` with `referenceTimeMs`, `cueDeltasMs[]`, `cueDurationsMs[]`; no raw text/paths/media ids/audio samples/frames or reversible media representation). `SynchronizationFingerprintValidator` strictly bounds version/method, 4–32 windows, 4–32 cues per window, strictly ascending deltas 0–120 s, durations 100–30 000 ms, `delta+duration ≤ 120 s`, sorted/distinct windows, `sourceRuntimeMs` within ±1% of the edition runtime when known and a 16 KB serialized cap; unknown version/method is treated as absent. `TimingFingerprintGenerator` deterministically gates on runtime ratio 0.97–1.03, ≥ 200 cues and ≥ 8 cues/runtime minute, then selects non-overlapping diverse 90 s windows spread over [4%, 92%] avoiding silence, repetitive dialogue and the credit band (≥ 6 windows else null; output always validates and round-trips through `FilterDocument` with no loader changes). `FingerprintMatcher` aligns window cue-delta patterns text-free (100 ms histogram peak within ±`min(maxAutomaticOffsetMs, 120 s)`, ≥ 50% cue support within ±150 ms, median refinement) and feeds weighted per-window anchors (weight = aligned cue count) into the SAME `OffsetEstimator`/`DriftEstimator`/`EditionChangeDetector` path; the analyzer tries a valid fingerprint FIRST (`Method = SubtitleTimingFingerprint`, `"source":"fingerprint"` diagnostics, `fingerprintMinMatchedAnchors` gate default 6 clamp 1..32, confidence anchor score normalized against that gate) and falls back to label anchors unchanged when fingerprint gates fail; playback gating stays report-only by default. Correction to Wave 3: `maxAutomaticScaleDelta` is an automatic-application limit only (default 0.06, clamp 0..0.5) and no longer gates `DriftEstimator` linear validity, so PAL 25/23.976 and 25↔24 are valid `LinearDrift` models with known-ratio snapping. Assemble-draft attaches the fingerprint only when `meta.analysis.subtitles.checksPassed` is true AND the 0.97–1.03 ratio passes (`SeriesDraftAssembler` copies it per episode; `CommunityIngestMapper` passes it through; local deploy carries it). Community `src/lib/schema-v1.ts` adds optional `synchronization` to `metaSchema` and `episodeSchema` with matching strict bounds + runtime cross-check (±1% of movie `edition.runtimeMs` / matched episode runtime, skipped when unknown) and 16 KB raw block cap; revision documents are JSONB so no migration/workflow change, and list/search/homepage surfaces select `WorkSummary`/metadata — never `Revision.document` — so fingerprint data stays out of list payloads. §3.4, §5.6 and §8.2 amended.

---

## 6. Authoring & Generation (in-plugin)

Generation is a **plugin capability** (v0.2.4): the C# plugin runs the pipeline as Jellyfin scheduled tasks using Jellyfin's own file access. The TypeScript implementation in the legacy AngelFinApp repo is the reference for the port — its parsing quirks are documented and must be carried over exactly.

| Path | Inputs | Analysis | Output |
|---|---|---|---|
| A. Full pipeline | Jellyfin item, subtitles, Trickplay sheets (local files) | Wordlist, optional LLM, vision confirmation and sweep | Local draft with declared coverage |
| B. Subtitle-only | Local SRT/SDH | Wordlist and optional contextual LLM | Language/dialogue draft; visual coverage not established |
| C. Manual | Human timestamps | Human review in Community editor | Private draft |
| D. Import | Existing JSON | Validation and edition checks | Local draft |

All review, correction and preview happens in the **Community web UI** (§8.1). Publication, however, is NOT a deliberate extra step: **every filter a user generates is published to Community automatically** when the job completes (v0.2.5) — machine-generated submissions land PENDING_REVIEW for community review, which is how the open-source community filter base grows. The draft is ALSO deployed locally on completion, so the generating user is enforced immediately without waiting for review. Because of the mandatory auto-publish, generation REQUIRES a configured Community registry URL and a publish-scoped device token — without them the plugin refuses to enqueue generation jobs (fail closed). Community verification remains distinct from reviewer approval.

### 6.1 Generation workflow

1. Plugin discovers an item and searches Community for compatible metadata.
2. If absent/insufficient and generation is enabled, the plugin queues a local generation job (scheduled task) with the item id, edition information and requested categories. Enqueue is gated on the Community registry URL + publish-scoped device token being configured (the auto-publish prerequisite) plus the generation/consent gates.
3. The plugin pipeline acquires local inputs (subtitle extraction with subtitlecat fallback, Trickplay sheets from disk), runs enabled analysis, and records stage progress — surfaced in the plugin dashboard (PLG-025 Activity/Filters sections).
4. The plugin assembles a schema-valid draft, deploys it into the local filter cache (bound to the edition, used for playback immediately), and publishes the document to Community as a NEW filter chain with the scoped device token (`via: "plugin"`); series batches publish a new chain on first publish and a NEW REVISION of the same chain afterwards (§6.5), and a REGENERATED movie whose earlier job for the same item AND work has a `CommunityFilterId` publishes a NEW REVISION of that chain instead of a duplicate (if the prior chain is missing/404 or belongs to another account/403, publishing fails with a clear message and never silently creates a new chain; an unreadable prior draft is treated like a missing draft file — same item, so that chain is still targeted; first-time movies still create a new chain). The manual publish path offers an explicit confirmed publish-as-new choice ONLY after the actual registry 404 for the prior chain (`mode='new-after-404'` or `confirmNewAfter404=true`); it is never automatic and never allowed for a 403, and 404/403 classification uses the real HTTP status code, not message/id digits. The server-rendered publish result page shows a clear "Publish as new chain" button/form with a `data-confirm` browser confirmation (encoded fields, same HTML escaping as the existing confirm page; every form post is a scripted request carrying the Jellyfin Authorization header, never a raw no-header native post) only for that 404 offer; it never appears for a 403 or any other failure. A revision rejected with registry 400 `edition-identity-violation` (edition name or runtimeMs differs from the existing chain) reports a specific edition-identity message on the job/manual outcome and creates no new chain or duplicate. The submission lands PENDING_REVIEW — invisible to search/downloads until a reviewer approves it (§8.1). Returned publication identity (filterId, revision, ETag, status) is stored locally and shown in the dashboard; a publish failure never fails the completed job (the manual Publish action can retry).
5. Reviewers approve/correct/reject the pending revision in the Community timeline editor; only approved revisions become visible and deployable to other users.

Basic profanity analysis must run on CPU without an LLM (wordlist path). Port the existing TypeScript generation logic to C# **preserving its parsing behaviors exactly** — see §6.4. Jobs run in scheduled tasks: resumable after restart, cancellable, idempotent per media source + requested categories + pipeline configuration, serialized (one generation at a time) at idle priority so playback is never degraded. A Jellyfin restart resumes an interrupted job from its persisted stage state.

### 6.2 Visual analysis and Trickplay

- Reuse Jellyfin-generated Trickplay sprite sheets when available — the plugin reads them directly from Jellyfin's data directory (no HTTP round-trip). Split according to actual tile dimensions, interval and thumbnail count; do not assume default settings.
- Default proposed visual scope: PG-13, R, NC-17 and unrated/unknown movies; optional PG scanning. Ratings are imperfect hints, not safety guarantees; allow overrides. Profanity scanning can run across all ratings.
- Existing 10-second thumbnails are useful for initial sweeps, but may miss brief content. Prefer configurable denser sampling for generation where justified; use local temporary frame extraction if supported and necessary, then delete temporary inputs. No need to regenerate an entire library solely for AngelFin.
- Combine subtitle context with lightweight visual classification and optional vision-model review. Refine candidate boundaries when denser inputs are available. Subtitle gaps are weak evidence, not proof of visual content.
- Keep Trickplay images local by default; no public frame repository or general frame contribution endpoints in v1. Ephemeral reviewer evidence is the exception (v0.2.6): for a PENDING_REVIEW revision the plugin may attach one cropped trickplay thumbnail per surviving vision hit, readable ONLY by reviewers/moderators and deleted the moment the revision is approved, corrected or rejected. Record sampling limitations rather than claiming complete detection.

### 6.3 Porting rules from the TypeScript pipeline (normative)

The legacy AngelFinApp pipeline encodes hard-won behaviors that the C# port must reproduce; each is covered by cross-language test fixtures against the shared schema (§3, §130):

- **Subtitle acquisition**: Jellyfin embedded-SRT extraction can hang on large files — apply a short timeout (15 s) and fall back to subtitlecat immediately. Track choice prefers full English SDH/CC then full English text; unknown/"und"/untagged tracks are tried LAST and accepted only on the text check; forced and signs-and-songs tracks are never preferred or accepted, and a known non-English track is never accepted when English is wanted; when a candidate fails, the next candidate is tried. ONE shared quality gate applies to embedded and downloaded subtitles: cleaned-English likelihood (line ratio ≥ 0.80 after stripping sound descriptions/music/speaker labels/formatting, with short cues neutralized, AND foreign-stopword ratio ≤ 0.25 to reject Latin-script languages such as Spanish/French/German/Dutch), runtime match (last cue within 0.85–1.15× runtime; zero parsed cues never matches) and a dialogue-sufficiency floor of 15 words per minute of runtime (minimum 10 words). Crossing below the dialogue floor does not discard a sparse-but-valid subtitle (some real films, e.g. Azrael, are nearly silent) — it only marks `checksPassed=false` and keeps language coverage `partial`. **A sparse candidate never stops the search**: return immediately ONLY when `checksPassed=true`; otherwise retain the best sparse candidate (most dialogue words, then runtime ratio closest to 1.0, then most cues), keep trying remaining embedded tracks and subtitlecat downloads, and return the retained sparse candidate only if nothing passes; an embedded timeout never loses a candidate already found. Unknown runtime is usable but unverified (`checksPassed=false`). If every embedded track fails, fall through to subtitlecat; if nothing usable is found keep the clear failure message `No subtitles available (embedded extraction and fallback both failed); cannot generate.` followed by the rejected-track reasons. subtitlecat still gates title/year/episode matches (strict token-sequence prefix title match; live finding "Ash" no longer matches "Avatar: Fire and Ash") and percent-encodes detail-page paths. The acquire-subtitles stage outcome message states the source, track, cue count, checks result and why each rejected track was rejected; resumed jobs with legacy artifacts lacking this evidence never claim checks passed (`checksPassed=false`, language coverage `partial`; unknown legacy source omits the subtitles block).
- **LLM response parsing**: model responses can carry `<think>` blocks and malformed JSON (unescaped quotes, trailing prose). Never parse the whole response as JSON — strip think blocks, then extract objects/arrays leniently (per-object regex), never `JSON.parse`/`JsonSerializer.Deserialize` on the raw reply. Each failed or unparseable chunk is retried a bounded 3 attempts with a short cancellable delay; if any chunk still has not succeeded the llm-classify stage fails with chunk counts and no `llm.json` (nothing assembled/published; resume re-runs the stage).
- **Classification contract**: spoken words → mute, visual events/whole scenes → skip; an explicit classifier `action` overrides the category default (§3.2 action model). The classifier prompt's category strings are the keys of the default-action map — keep both sides in sync.
- **Wordlist (CPU) forms and severity (v0.3.3)**: whole-word matching is extended with a REVIEWED list of inflected and compound forms at the same severity as their base word (`fucking`/`fucked`/`fuckers`/`motherfuckers` → 5; `shitty`/`shitting`/`shithole`/`dipshit`/`bullshitting`/`assholes`/`bitches`/`goddammit` → 4; `bastards`/`dickheads`/`pissed`/`pissing`/`douchebag` → 3; `dammit`/`crappy`/`jackass`/`dumbass` → 2) plus anchored unambiguous censored/elongated variants (`f*ck`, `f**king`, `sh*t`, `b*tch`, `a**hole`, `bullsh*t`, `fuuuck`, `shiiit`). Matching is whole-token with letter/digit lookarounds, never substring: `class`, `bass`, `assassin`, `hello`, `Scunthorpe`, `cockpit`, `Dickens` and names never match. Commonly non-profane additions were removed (`damning`, `damnable`, `damnedest`, `hellish`, `hellbent`, `hellhole(s)`, `hells`, `helluva`, `craps`, `crapola`, `pricked`, `pricking`, `bastardly`, `badass(es)`, `kickass`) and original base words are untouched. The HIGHEST matching severity in a cue wins (legacy TS lowest-severity quirk replaced; old-quirk test replaced and cross-language fixture marked xfail). When the word list and the LLM flag the same cue, draft assembly merges them into ONE language mute ONLY when the union of both spans is at most 1.5× the word-list cue span: the merged entry gets the higher severity and the union span, and the LLM entry is dropped only when the resulting merged entries fully cover its span. Otherwise BOTH entries are kept unchanged with their own timing and severity — overlapping mutes are harmless, and nothing either source muted is un-muted (every millisecond muted before dedupe stays muted after with at least the same maximum severity).
- **Scene merging**: same-category skip entries merge across gaps ≤ 60s (user preference lives in the plugin, not published data); language/mute entries never merge.
- **Validation gates**: skip coverage warning 15% / hard cap 50% of runtime (§7) applied at draft time.

### 6.4 Generation configuration

Plugin configuration gains: LLM endpoint URL + model selector (with auto-detect probe as in the legacy app), per-pipeline toggles (vision confirm/sweep on/off), category scope, subtitle fallback toggle, generation concurrency (fixed at 1 in v1) and consent disclosure for external inference. No tokens or endpoints are stored in filter documents.

### 6.5 Series generation (v0.3.0)

Series filters (schemaVersion 3, §3.6) are generated in-plugin by a **series generation batch**:

- **Picker and enqueue:** the dashboard/settings picker searches movies and series (`GET /AngelFin/generation-search` rows carry `kind: "movie"|"series"` and a `seriesBatch` summary for series). `GET /AngelFin/generation-episodes?seriesItemId=...` lists the series' library episodes through the series' descendant-episode query (`AncestorIds` + `IncludeItemTypes: Episode`, non-virtual, ordered by season/episode). `POST /AngelFin/generation-jobs` with `{ seriesItemId, seasons?: [int], regenerate?: bool }` creates a `SeriesGenerationBatch` (persisted in `<GenerationDirectory>/series-batches.json`) and fans out one standard per-episode pipeline job per in-scope episode. Enqueue is gated like the movie path (Community URL + publish-scoped device token, generation/consent gates); a duplicate request for the same effective episode set while an existing batch has a queued/running child returns `created: false` with that batch; `regenerate: true` enqueues fresh jobs. Season scope: default is every discovered season except Specials (season 0), excluded unless explicitly listed in `seasons`; at least one in-scope episode is required.
- **Per-episode pipeline jobs:** each child job is the normal single-item generation pipeline with episode facts attached: per-episode subtitle lookup by item id (`JellyfinEmbeddedSubtitleProvider` queries `/Items?Ids=`), an episode-aware subtitlecat title gate (accepting `S01E02`, `1x02` or "Season 1 Episode 2" for the same episode; rejecting other episodes and movie-named candidates), and per-episode Trickplay sheets. Child jobs do not deploy or publish on their own; the runner skips their per-job deploy/publish path and reconciles the batch instead.
- **Assembly:** when a batch reaches a terminal status, `SeriesDraftAssembler` assembles one schemaVersion 3 document from the **latest completed draft per episode across ALL batches of the same series** (so a season-scope regeneration preserves previously generated seasons). Failed, missing or corrupt episode drafts are skipped (partial generation allowed — absent episodes are not covered). Episodes are sorted ascending by `(seasonNumber, episodeNumber)` and deduped; series title/year/TMDB id come from the provisioned series item (falling back to the batch record) and the document is self-validated by `FilterLoader` before use; `meta.counts` sums episode entries, `meta.method` aggregates analyzed stages (only stages that actually ran), each episode block keeps its draft's truthful `coverage` and optional `analysis` evidence block (`episodes[i].analysis`, v0.3.3) and `meta.generatedBy` records pipeline/model/timestamp. The draft is written to `<GenerationDirectory>/series-drafts/<batchId>/series-draft.json`.
- **Local deploy:** one file per series in the filter data directory (`<title-slug>.json`, hyphenated title slug) with `filterId` `flt_<series-slug>_<year>` (underscore slug of the series title; year when present); clean v3 JSON is written (no top-level edition/entries/coverage); a content change bumps `revision`, identical content leaves the file untouched. Deploy failures are recorded on the batch (`LocalDeployError`) without failing other steps.
- **Community publish:** the mapped ingest document stamps `work.mediaType: "series"` and preserves `episodes[]`. The first batch of a series publishes a NEW chain (`POST /filters`, `via: "plugin"`, lands PENDING_REVIEW); later batches publish a NEW REVISION of the same chain (`POST /filters/{filterId}/revisions`, filterId overridden to the prior batch's Community filter id). Publication identity (filterId, revision, revisionId, ETag, status) is stored on the batch record and in the publication store; publish failures are recorded on the batch (`CommunityIngestError`) and never fail the completed batch. `AssemblyError` marks a failed assembly so later reconciliation passes do not retry.
- **Evidence frames:** for PENDING_REVIEW series revisions, reviewer evidence frames are uploaded per episode from each episode job's work-directory manifest, tagged with that episode's `(seasonNumber, episodeNumber)` coordinates (`CommunityEvidenceUploader.LoadItems(dir, seasonNumber, episodeNumber)`), so the Community review editor can filter frames by the active episode tab (§6.2, §8.2). Evidence failure is recorded (`CommunityEvidenceError`) without undoing the publication.
- **Statuses and dashboard:** batch status rolls up child jobs as Queued / Running / Completed / Partial / Failed; the dashboard Generation card lists series batches (episodes, status, local deploy, Community publish, updated time) and the Filters table shows v3 series rows with aggregated per-episode coverage.

---

## 7. Trust, Safety & Abuse Model

Filters are playback-control data; treat them as untrusted input.

- Enforce schema and sanity limits independently at Community and Plugin. Max single entry 10 minutes; proposed 15% cumulative skip warning and 50% hard default cap; enforce a configurable cumulative mute cap (initial proposal 30%). Measure the skip hard cap on the union of unclustered flagged skip cues (not cluster-expanded spans and not padding); cluster same-category skips afterwards (gap ≤ user preference; maximum block span 120,000 ms) and count union durations after padding/clustering without double-counting annotations.
- Clamp to local runtime; only forward automatic seeks. Invalid or incompatible filters are quarantined, not executed.
- Publish only after explicit consent. No automatic uploads of library inventories, media, raw subtitles, audio, frames, credentials or local paths. Labels should describe content, not reproduce dialogue.
- Moderators verify individual immutable revisions. Machine-generated submissions land in a review-pending queue reviewed in the Community web UI before publication (§8.1); forks never inherit verification status. Support reports for false positives, missed content, edition mismatch and timing errors; maintain revocation and rollback. Revoked revisions must not be selected when revocation is known; cached offline status may be stale and must be surfaced.
- Separate provenance, entry review, whole-timeline review, match confidence and coverage. Model confidence alone is not a trust guarantee.
- Use scoped revocable tokens, TLS for Community, payload limits, rate limits, audit logs and safe rendering of user-supplied metadata. No executable code or arbitrary URLs in filter documents.
- Provide local report-only mode and visible enforcement capability/coverage status. No guarantee of objectionable-content-free playback, particularly on unsupported clients or incompletely analyzed editions.
- Default to metadata-only Community storage. Contributor terms, licensing and privacy policy need review before public launch; owning a movie does not by itself authorize distribution of its frames. Ephemeral reviewer evidence (§6.2/§8.1: reviewer-only, deleted on decision) is the single bounded exception.

---

## 8. Community Registry API (v1)

Base `/api/registry/v1`. Hosted Community is the default registry; a compatible self-hosted registry is optional later. Public reads may be anonymous/rate-limited. Writes require authenticated accounts or scoped device tokens. Token scopes separate publish, report and account operations; tokens are revocable.

| Method | Path | Purpose |
|---|---|---|
| GET | `/filters?tmdbId=&imdbId=&q=&category=&verified=` | Search metadata and edition summaries |
| POST | `/matches` | Bounded batch lookup of work IDs and optional edition hints |
| GET | `/filters/{filterId}` | Logical filter metadata / current revision pointer |
| GET | `/filters/{filterId}/latest` | Latest non-revoked published revision pointer |
| GET | `/filters/{filterId}/revisions/{revisionId}` | Immutable filter document (ETag) |
| POST | `/filters` | Publish a reviewed initial revision |
| POST | `/filters/{filterId}/revisions` | Publish a new immutable revision (authorized author/editor) |
| POST | `/filters/{filterId}/fork` | Copy a published revision into the caller's private drafts for editing (§8.1) |
| POST | `/filters/{filterId}/report` | Report issue tied to a specific revision |
| GET | `/movies/{tmdbId}` | Work record and available filter/edition summaries |
| GET | `/me/saved-filters` | Account favorites / pinned revisions |
| PUT | `/me/saved-filters/{filterId}` | Save or pin a filter |
| DELETE | `/me/saved-filters/{filterId}` | Remove saved filter |

Moderator endpoints for verification/revocation are internal or privileged. No `/frames` or subtitle upload endpoints for public consumption — reviewer evidence is the bounded exception: `POST /filters/{filterId}/revisions/{revisionId}/evidence` (publish scope; revision author or reviewer; PENDING_REVIEW only; JPEG ≤60 KB, ≤64 items/request, idempotent per hit timestamp) stores cropped trickplay thumbnails, `GET /reviews/{revisionId}/evidence[/{evidenceId}]` serves metadata/bytes to reviewers/moderators only (`Cache-Control: private, no-store`), and the frames are deleted whenever the revision is approved, corrected or rejected. Registry never calls users' Jellyfin servers. Drafts are local by default; no hosted draft *generation* in v1 (Community-side timestamp editing and review of existing documents is defined in §8.1 and does not violate this — no subtitles or inference are hosted). Define pagination, request size limits, error format, idempotency, token lifecycle and revocation freshness before publishing the API contract.

### 8.1 Community review queue and fork/derive model (v0.2.2)

The Community web UI is the platform's only human-review surface. Machine-generated drafts arrive as **review-pending**; humans review, correct and fork in the browser. Generation lives in the plugin; Community hosts only document editing and review.

**Review-pending revisions.** Every machine-generated submission lands in a `pending_review` state, invisible to search/downloads until a reviewer approves it. Reviewers (experienced contributors; moderators for escalations) open the revision in the Community timeline editor and may:

- **Approve** — revision becomes publicly visible with the reviewer's approval recorded in metadata.
- **Correct** — edit timestamps, labels, categories or actions inline, then approve the corrected form; both original and correction are recorded.
- **Reject** — revision is rejected with a reason; the submitter is notified.

All review and editing happens in the Community web UI (§8.1) — there is no other editor. Drafts submitted by the plugin arrive as the author's private Community drafts. Fully manual, human-authored submissions (all entries `source: manual`) may skip the queue per moderator policy.

**Fork/derive.** Any authenticated user can fork a published revision via `POST /filters/{filterId}/fork`: the immutable document is copied into the user's private drafts, editable in the Community timeline editor. A fork can:

- Stay **private** to the account — served to the user's plugin like any pinned filter, never publicly visible.
- Be **published** as a new revision chain (`filterId` differs, `provenance.derivedFrom = {filterId, revisionId}` set; attribution to the source author is mandatory metadata and preserved automatically).

Fork rules: the fork editor must keep the document schema-valid and must not alter edition identity (`tmdbId`, `edition.runtimeMs`, edition label) — the editor warns or blocks edits that would break the §3.3 matching predicate. Forks never inherit verification status; each published revision is verified on its own merits (§3.4). Abuse controls (§7) apply: fork spam, mass-derivative flooding and attribution stripping are reportable/moderatable offenses.

**Scope guard.** §8.1 adds timestamp/metadata *editing and review* to Community. It does not add generation (no subtitle ingest, no trickplay generation, no inference, no media hosting); producing a filter from media inputs happens in the user's plugin. Reviewer evidence frames (cropped from the plugin's local trickplay sheets, uploaded with a pending revision, reviewer-only and deleted on any decision) are review metadata for that pass and are not media hosting.

### 8.2 Series filter documents in Community (v0.3.0)

- **Acceptance:** the shared schema (`src/lib/schema-v1.ts`) accepts schemaVersion 1|2|3; v3 series documents validate per §3.6 across publish, read/listing, drafts and download paths. `work.mediaType: "series"` and `work.tmdbId` (the SERIES TMDB id) are preserved unchanged through publication and storage. Wave 4 (v0.3.8) adds an optional `synchronization` timing-fingerprint block on `meta` (movie/v1-v2) and each `episodes[i]` block (v3), strictly validated (version 1, method `"subtitle-timing"`, bounded windows/cues/deltas/durations, 16 KB cap, `sourceRuntimeMs` within ±1% of the effective edition/episode runtime when known); absent blocks validate unchanged, the block rides only with the revision document (JSONB, no migration) and never appears in list/summary payloads (`WorkSummary`/metadata-only reads).
- **TV aggregation:** approved v3 series revisions synthesize episode-scoped timelines from each `episodes[]` block (no episode `Work` rows are created); the content loaders feed those blocks into the series, season and episode content surfaces (episode reports, series season summaries, discovery cards, sitemap/catalog stats). Raw v3 documents are skipped by the single-timeline edition-report path without crashing.
- **Episode-tabbed review editor:** schema v3 revisions and drafts render an episode tab strip (`S01E02 · Optional Title`); the active block's `edition`/`entries` drive the timeline/editor and edits mutate only that block in the working document. Approve and correct are enabled for v3 under a **series identity guard** (`seriesIdentityViolation`): the corrected document must remain schemaVersion 3 with `work.mediaType: "series"`, `work.tmdbId` unchanged, the same set of `(seasonNumber, episodeNumber)` coordinates (no episode added or removed), and per-episode `edition.runtimeMs` and `edition.name` unchanged; entries, labels, severities, episode titles and coverage may change. Violations return `400 series-identity-changed`. Private draft saving uses the same guard; reject stays unchanged.
- **Evidence coordinates:** evidence rows carry `seasonNumber` and `episodeNumber` (sentinel `-1` for movie/non-episode rows, exposed as `null`), unique per revision + coordinates + hit timestamp; the upload/serve APIs accept and return the coordinates (both must be provided together as non-negative integers). The review page filters evidence frames to the active episode tab of a v3 revision; movie evidence keeps matching by `hitStartMs`. The Prisma migration (`RevisionEvidence` episode columns + composite unique index) ships with the deploy; production migration is applied at deploy time.

---

## 9. Deployment, Storage & Product Model

| Concern | Plugin-only consumer | Plugin + Community contributor | Hosted Community |
|---|---|---|---|
| Install | Jellyfin plugin catalog/repository | Same plugin + Community account | Managed web service |
| Media access | Local Jellyfin | Local Jellyfin (same process) | None |
| Generation | Off/disabled | Plugin scheduled task + configured LLM endpoint | None in v1 |
| Storage | Cached filters, local bindings/preferences, job state | Same + Community account drafts | PostgreSQL metadata/revisions/accounts |
| Execution | Plugin + compatible client | Same | None |
| Auth | Jellyfin users; optional registry token | Jellyfin users + Community scoped token | Community accounts and scoped device tokens |
| Cost model | Free | User-provided LLM compute/API costs | Free search/download/contribution proposed |

At an illustrative 50 KB per published revision, 100,000 revisions consume ~5 GB raw JSON before database indexes/backups. Community can start with Next.js and PostgreSQL; no hosted GPUs or media object storage are required.

Migration: preserve existing app and watcher as a working release until the plugin can generate and Community can host drafts. Port the TypeScript generation logic to C# in the plugin (§6.3) using the legacy app as reference; donate the timeline component to Community; extract registry/catalog functionality into Community. Use feature flags or separate deployment entrypoints during transition. Disable the watcher once the plugin is enabled for a session. Existing filters require migration and edition revalidation; do not promise a non-breaking automatic conversion without testing. Retire the AngelFinApp service only after plugin generation + Community review/deploy paths are verified end-to-end.

Potential later features: hosted inference (separate service, privacy/legal review), optional self-hosted registry, paid generation credits, stronger timeline fingerprinting/composition and other media servers (TV series/episode support is implemented via series filters as of v0.3.0, pending live verification — §3.6, §6.5). No payment or federation infrastructure required now.

---

## 10. Roadmap (proposed)

**Phase 0 — Stabilize and benchmark existing app**
- [ ] Tag working release of app + watcher; document current data format and `resolveAction` behavior.
- [ ] Establish annotated test movies and multiple editions; capture missed content, false actions and actual timing.
- [ ] Benchmark existing mute lead/tail settings; retain 1500 ms lead as a starting point only.

**Phase 1 — Plugin proof of concept (highest technical risk)**

Known constraints carried over from the watcher validation (2026-11-25/27, Moonfin on macOS/Android TV — treat as test-plan inputs, not open questions):
- Remote Mute/Unmute: works, ~0.5s state change.
- Remote Seek: ONLY the query-param form (`POST /Sessions/{id}/Playing/Seek?seekPositionTicks=N`) executes; the JSON-body form returns 204 and is silently ignored.
- Dominant timing error is position-report lag (~1s on Moonfin); mute lead of 1500ms covers it.
- Moonfin's reported `IsMuted` state is not fully reliable — track plugin-issued mutes as ground truth (the watcher's `mutedByUs` pattern), never trust session state alone.

- [ ] C# plugin skeleton, manifest, configuration and local JSON import; minimal provisional filter contract.
- [ ] Validate Mute/Unmute and SeekTo with unmodified Moonfin; measure audible leakage, excess muting and seek accuracy.
- [ ] Implement clock reconciliation, per-session state, cancellation and user mute preservation.
- [ ] Test unsupported capability behavior, pause/seek/buffering/passthrough, concurrency and recovery.
- [ ] Gate: demonstrate acceptable playback behavior on the target client before committing to broad public distribution; agree measurable thresholds using test results. If unmet, investigate upstream support.

**Phase 2 — Portable schema and Plugin control plane**
- [ ] Shared JSON Schema + TS/C# fixtures, edition matching, coverage, revisions, validation.
- [ ] Export/import existing filters; confirm editions and preserve provenance.
- [ ] Library discovery, cache, local preferences, report-only mode and registry client abstraction.

**Phase 3 — In-plugin generation (replaces former Studio phase, v0.2.4)**
- [ ] Port the generation pipeline to C# in the plugin (wordlist → LLM classify → vision confirm/sweep → merge), preserving §6.3 porting rules; cross-language test fixtures against the legacy TS behavior.
- [ ] Generation as Jellyfin scheduled tasks: serialized, idle-priority, resumable across restarts, cancellable; stage progress surfaced in the plugin dashboard.
- [ ] Generation configuration: LLM endpoint + model selector/auto-detect, pipeline toggles, subtitle fallback, external-inference consent disclosure (§6.4).
- [ ] Subtitle acquisition: short-timeout embedded extraction with subtitlecat fallback and English-likelihood gate (§6.3).
- [ ] Verify consumer playback works during an active generation job and with no LLM endpoint configured.

**Phase 4 — AngelFin Community**
- [ ] Registry API, PostgreSQL persistence, search/catalog, revisions and compatibility summaries.
- [ ] Accounts, favorites/pins, scoped tokens, publish workflow, moderation, reports and revocation.
- [ ] Timeline editor: port the donated Next.js timeline component; wire to pending reviews, private drafts and forks with edition-identity guards (§8.1); episode-tabbed editing for schema v3 series documents under a series identity guard (§8.2).
- [ ] Review queue: pending_review state, reviewer approve/correct/reject transitions (§8.1).
- [ ] Fork/derive: fork endpoint, private fork drafts, derived-revision publication with `provenance.derivedFrom` attribution and edition-identity edit guards (§8.1).
- [ ] Plugin draft submission: plugin POSTs drafts to author's Community account; plugin deploy/publish re-targets Community drafts (§6.1).
- [ ] Test end-to-end contributor publication and separate consumer download without sharing media.
- [ ] Public plugin distribution via custom Jellyfin repository/GitHub releases initially; consider official catalog later.

**Phase 5 — Expansion (demand-driven)**
- [~] Additional clients and stronger timeline fingerprinting/filter composition; **episode support implemented 2026-12-19 via series filters (§3.6, §6.5), pending live verification** (plugin 0.5.0.0 host deploy, real series batch and playback enforcement).
- [ ] Evaluate hosted generation or alternative registries only after adoption and legal/privacy review.

---

## 11. Open Questions & Proposed Decisions

| Question | Proposed direction / remaining work |
|---|---|
| Dialogue policy | Mute profanity and sexual/crude dialogue by default; local overrides. |
| Engine placement | v0.2.4: generation runs **in the plugin** as scheduled tasks (was: separate Studio container). LLM endpoint is an external config value, local or hosted. |
| Media contributions | Publish metadata only; remove hosted Trickplay sharing. |
| Playback support | Moonfin first, validate before declaring other clients supported. |
| Edition matching | Mandatory runtime; define fingerprint algorithm, compatibility tolerances and confirmation UI. |
| Episodes | v0.3.0: series-level schemaVersion 3 documents with per-episode timelines (`episodes[]`); a series generation batch generates all episodes; implemented 2026-12-19 via series filters, pending live verification (§3.6, §6.5). |
| Composition | One active filter per source in v1; preserve overlapping annotations for future composition. |
| Federation | Defer. |
| Reporting | Authenticated account or scoped device token initially. |
| License | CC-BY-4.0 retained as draft default; consider CC0 for simpler metadata reuse and obtain legal review. |
| Distribution | Custom Jellyfin repository/GitHub first; official catalog later. |
| Timing and safety limits | Proposed defaults only; benchmark before finalizing. |
| Repository layout | Logical component separation agreed; monorepo versus separate repos not yet decided. |
| Community editing scope | v0.2.2/v0.2.4: Community hosts review + fork timestamp editing (§8.1); generation is in-plugin. Confirm moderation capacity before launch. |

---

## 12. Review Checklist

- [ ] Confirm Plugin is the primary product AND the generation engine (v0.2.4); Community metadata-only registry + single UI; no Studio service.
- [ ] Confirm no persisted hosted frame/subtitle storage and no hosted inference in v1 (ephemeral reviewer evidence frames: reviewer-only, deleted on decision — §6.2/§8.1).
- [ ] Validate unmodified Moonfin playback feasibility and decide acceptable timing/error thresholds.
- [ ] Approve schema: edition identity, coverage, recommended actions, overlap handling and immutable revisions.
- [ ] Finalize LLM endpoint configuration, external AI consent policy and in-plugin generation resource limits (§6.4).
- [ ] Approve preferences, cumulative limits, revocation and offline behavior.
- [ ] Confirm licensing, repository layout and contributor terms before public publication.
- [ ] Approve revised roadmap: playback proof of concept before registry investment.

### Revision history

- **v0.3.8 (2026-12-31):** **Filter synchronization — Wave 4 (timing fingerprints + Community contract) and Wave-3 scale-limit correction.** Optional `meta.synchronization` (movie/v1-v2) / `episodes[i].synchronization` (v3) carries a lightweight versioned `FilterSynchronizationFingerprint` (version 1, method `subtitle-timing`, `sourceRuntimeMs`, optional `sourceFrameRate`, 4–32 windows of `referenceTimeMs` + sorted relative `cueDeltasMs` + `cueDurationsMs`; no raw text, paths, media ids, audio samples, frames or reversible media representation). `SynchronizationFingerprintValidator` enforces structure/bounds, ±1% runtime cross-check, 16 KB cap, never throws, unknown version/method = absent; `FilterLoader` round-trips the block without quarantine/cache changes. `TimingFingerprintGenerator` gates on 0.97–1.03 runtime ratio, ≥ 200 cues and ≥ 8 cues/min, selects deterministic non-overlapping diverse 90 s windows over [4%, 92%] avoiding silence/repetitive dialogue/credit band (≥ 6 windows else null) and emits validated JSON round-trippable through `FilterDocument`. `FingerprintMatcher` performs text-free 100 ms histogram alignment (peak within ±`min(maxAutomaticOffsetMs, 120 s)`, ≥ 50% cue support within ±150 ms, median refinement) and feeds per-window weighted anchors into the shared `OffsetEstimator`/`DriftEstimator`/`EditionChangeDetector` path; analyzer evidence order is fingerprint → label anchors → timing-only, `Method = SubtitleTimingFingerprint`, `"source":"fingerprint"` diagnostics, `fingerprintMinMatchedAnchors` gate (default 6, clamp 1..32) and fingerprint-normalized anchor score; playback gating unchanged (report-only default). Assemble-draft attaches only when `meta.analysis.subtitles.checksPassed` AND 0.97–1.03 ratio pass; `SeriesDraftAssembler` carries per-episode blocks; `CommunityIngestMapper` and local deploy preserve the block. Community `schema-v1.ts` accepts optional `synchronization` on `metaSchema`/`episodeSchema` with strict zod bounds + runtime cross-check + 16 KB raw cap (no DB migration/workflow change; JSONB revision documents; list/search payloads unchanged). Wave-3 correction: `maxAutomaticScaleDelta` default 0.06 and removed from `DriftEstimator` validity (application-only gate), so PAL 25/23.976 and 25↔24 drift are `LinearDrift` with snapped ratio names. Deterministic generator/validator/matcher/analyzer/pipeline/series/mapper/loader tests added. §3.4, §5.6 and §8.2 amended.
- **v0.3.7 (2026-12-30):** **Filter synchronization — Wave 3 (plugin, drift/edition detection, scheduled task, automation settings).** `DriftEstimator` (constant vs weighted least-squares linear fit, residual-trimmed inliers, exact known-ratio snapping hints within `driftSnapTolerance` ±0.0008, deterministic every-5th holdout selection: ≤ 0.7× constant AND ≥ 40 ms better, training inlier ratio ≥ `minInlierRatio`, all runtime thirds ≥ `driftMinAnchorsPerThird`, `|scale−1| ≤ maxAutomaticScaleDelta`; yields `LinearDrift` with linear residuals/coverage feeding confidence). `EditionChangeDetector` (greedy piecewise-constant change points with 0.5×`editionChangeMinJumpMs` penalty, per-segment anchor minimum, 88 % near-end note, recurrence bounded by `editionChangeMinSegments+4`; `PossibleDifferentEdition` + RequiresReview only when piecewise materially beats both constant and linear on the shared holdout split and a global segment exceeds `maxMedianResidualMs`; approximate location/delta stored in additive discontinuity fields + numeric `editionChange` diagnostics; linear preferred for smooth drift; never auto-applied). Persistent analysis queue + stats under `DataPath/angelfin/synchronization/analysis-queue.json` / `analysis-stats.json`; scheduled task `AngelFin — Analyze Filter Timing` (30-min interval, bounded concurrency, cancellation re-queue, crash resume, progress, summary stats) with concrete `SynchronizationAnalysisJellyfinTask`; `autoAnalyzeOnDownload` best-effort bounded hook in `FetchCore`; admin queue endpoints (`GET queue`, `POST queue/pause|resume|cancel|scan`, scan default 25/max 200, task kick); `FilterSynchronizationService` runtime fallback from the library; Wave-3 settings clamped + patch/form-capable; Timing-section settings block for every sync setting with its own save button (no new nav section); dashboard `PossibleDifferentEdition` warning + queue controls/delegated JS; deterministic drift/edition/queue/task/service/settings/UI tests. §5.6 amended.
- **v0.3.6 (2026-12-30):** **Filter synchronization — Wave 2 (plugin, subtitle-anchor analyzer).** Offline, deterministic, local synchronization analysis on the W1 interfaces (no LLM/GPU/external service/media change/upload; analyzer pure, no `MediaBrowser.*`). `TextNormalizer` (canonical form + masked-wildcard/elongation/ellipsis-truncation matching, ≥ 2-token rule, generic-label rejection), `AnchorExtractor` (wordlist entries recover the reference cue start via public `WordlistClassifier.CuePadMs`; other provenance is lower-confidence; generic labels excluded), `SubtitleAnchorMatcher` (exact index + first-token prefix bucket; ambiguity disambiguated by preliminary weighted median with `min(tolerance, max(150 ms, 2×MAD))` and weight × 0.6; one cue per anchor; strictly increasing local times), `OffsetEstimator` (weighted median + MAD + ≤ 5-iteration inlier consensus with 150–400 ms tolerance clamp; nearest-rank median/p95 residuals; every-5th held-out anchor validation gated only with ≥ 3 holdout anchors), `ConfidenceModel` (7 components, 0.20/0.20/0.15/0.15/0.10/0.10/0.10 weights, hard gates minMatchedAnchors 10 / minTemporalCoverage 0.60 / minInlierRatio 0.80 / maxMedianResidualMs 200 / maxP95ResidualMs 500 / minHoldoutCoverage 0.60, failure halves and clamps < 0.5, runtime-unknown cap 0.75, lower-confidence × 0.85, ≤ 4 KB numeric camelCase diagnostics with failed gate names and no cue text), `TimingOnlyMatcher` (wordlist timing histogram ±600 s/100 ms bins, ≥ 10 aligned events, ≥ 3 per third, confidence ≤ 0.6, appended `SynchronizationMethod.SubtitleTimingOnly`, report-only until enabled+approved), `SynchronizationAnalyzer` (deterministic orchestrator with injected clock; never persists/mutates/throws except cancellation), `ILocalSubtitleSource` + `JellyfinLocalSubtitleSource` (embedded tracks → sidecars → optional subtitlecat fallback, shared quality gate, hashed keys, never logs text), settings additions (`minMatchedAnchors`/`minTemporalCoverage`/`minInlierRatio`/`minHoldoutCoverage`/`maxMedianResidualMs`/`maxP95ResidualMs`/`alreadyAlignedToleranceMs`/`minInlierToleranceMs`/`maxInlierToleranceMs`/`enableTimingOnlyMatching`/`enableSubtitlecatFallbackForSync`, clamped + patched through the settings API), store/result additions (`Invalidate`, `approvedForEnforcement`), `FilterSynchronizationService.AnalyzeAsync`/`ApproveAsync`/`Invalidate` (invalidate-first, `backgroundAnalysisConcurrency` semaphore, OCE not stored) with playback gating applying approved automatic results (report-only opt-in bypass only; numeric gates still enforced; timing-only requires enablement+approval), administrator-only `POST /AngelFin/synchronization/analyze|reanalyze|approve`, wired dashboard Analyze/Reanalyze/Apply buttons and summary rows (status/method/anchors/median/temporal coverage/review reason/approval), and deterministic synthetic fixtures incl. adversarial shuffled-label, duplicate-dialogue, decoy-outlier, linear-drift-not-high-confidence and generic-label cases. Linear drift, edition-change detection, scheduled task, fingerprints and audio remain W3–W5. §5.6 amended.
- **v0.3.5 (2026-12-30):** **Filter synchronization — Wave 1 (plugin, manual timing correction).** Local, deterministic filter-timeline synchronization lets a filter authored against one release be aligned to a different local release: `PlaybackEnforcementCoordinator` applies the effective correction once per session to a COPY of the timeline before plan compilation (progress events never re-apply it; pre-sync timeline keeps serving bindings/title/audio; null service = today's behaviour). `Synchronization/` pure engines hold the §11 state/method names, key identity (sanitized+hashed storage key), result/manual/settings models with exact camelCase JSON field names and enum-name serialization, tolerant atomic JSON stores under `DataPath/angelfin/synchronization/`, immutable `TimelineTransformer` (`round(referenceMs * scale + offset)` once, AwayFromZero; clamp/drop + excessive-clipping metrics; `AnyChange == false` returns the original instance), and `FilterSynchronizationService` (manual precedence with stale-runtime re-confirmation and per-record disable; automatic results report-only by default and applied only when `reportOnly == false && autoApplyHighConfidence == true`, gated by status/confidence/offset/scale/drift/version/runtime freshness). Administrator-only `/AngelFin/synchronization` API (panel fragment, status, local media candidates, manual set/reset, disable toggle, preview with ≤12 original/adjusted samples, settings read/partial-update+Clamp) plus dashboard Filters-row `Timing` button + `#afSyncPanel` delegated controls in the settings JS. No LLM/GPU/external service, no media modification, no upload. §5 (new §5.6) amended.
- **v0.3.4 (2026-12-26):** **Filter-ready tagline indicator (plugin v0.5.4.0).** Items whose loaded AngelFin filter would be enforced (`MatchOutcome.Confirmed` through the existing EditionMatchService decision; v1/v2 movie = TMDB id + runtime ±60 s, v3 series = per-episode block runtime match, series item ready when at least one episode is ready) get their Jellyfin Tagline replaced with the exact text `AngelFin filter ready` (client detail pages render it: Moonfin `DetailSection.tagline` in all styles, Jellyfin Web `Taglines[0]`). The original tagline is recorded in `DataPath/angelfin/tagline-indicator.json` before the first write and restored when the item is no longer ready; a user-edited tagline is left alone on restore and the record dropped. Refresh survival via `ICustomMetadataProvider<Movie|Series|Episode>` (after remote merge, before save; error-swallowing) and a startup + 5-minute interval reconcile task with best-effort triggers after local filter deploy/delete. No config toggle/UI/route; JCF sidecars not evaluated. §5.2 amended.
- **v0.3.3 (2026-12-24):** **Truthful scans — subtitle quality gate, track choice, scan evidence, movie revisions and wordlist forms.** Embedded subtitle extraction selects full English SDH/CC, then full English text, with unknown/"und"/untagged tracks tried LAST and accepted only on the text check (never forced or signs-and-songs tracks; a known non-English track is never accepted when English is wanted); each failing candidate falls through to the next. ONE shared quality gate applies to embedded and downloaded subtitles: cleaned-English likelihood (sound descriptions, music lines, speaker labels and formatting removed before measuring; 1–2-word short cues neutralized; line ratio ≥ 0.80 AND non-English stopword ratio ≤ 0.25 to reject Spanish/French/German/Dutch/Italian/Portuguese), runtime match 0.85–1.15× with zero-cue failure, and a dialogue floor of 15 words/minute (minimum 10) confirmed against a 328-title audit (bad tracks ~1–2 wpm; low-dialogue genuine films ~6 wpm; real low-dialogue films ~24 wpm pass). Sparse-but-valid subtitles are used but marked `checksPassed=false`; a sparse candidate NEVER stops the search — return immediately only when checks pass, keep the best sparse candidate across remaining embedded tracks and downloads, and an embedded timeout preserves an already-found candidate. Unknown runtime stays usable/unverified. Coverage and `meta.method` derive from actual stage execution: language is `complete` only when checks passed (else `partial`); visual categories are `partial` only when a covering subtitle LLM pass or vision stage really ran (confirm/sweep cover `sexNudity`/`violence`; LLM also covers `substances`/`misc`), else `notAnalyzed`; skipped stages, missing trickplay sheets, zero analyzed windows/sheets or fully failed scans did not run. `meta.method.llm` comes from the LLM stage's own `llm-stage.json` chunk accounting (`totalChunks`/`succeededChunks`/`failedChunks`/`unparseableChunks`) and configuration fingerprint — never configuration inference — so a config-changed resume or missing legacy evidence does not claim LLM; failed chunks no longer abort remaining chunks. Optional evidence block `meta.analysis` (movie) / `episodes[i].analysis` (v3) carries `subtitles` and `vision` contract fields through draft assembly, `SeriesDraftAssembler`, `CommunityIngestMapper` and `FilterLoader`; legacy documents without it load/enforce unchanged and the current registry strips the unknown field on publish. Legacy resumed artifacts without the block reconstruct `checksPassed=false` only when the source is proven, otherwise OMIT `analysis.subtitles` instead of guessing. Acquire failure messages append rejected-track reasons after the existing sentence. Regenerated movies publish as a REVISION of the prior same-item/same-work Community chain (clear failure on missing/foreign chain, never silent duplicate; first-time movies unchanged). Wordlist gains a reviewed list of inflected/compound/censored/elongated forms at base severity with whole-token lookarounds (no substring false positives), and wordlist+LLM same-cue language entries are deduplicated at draft assembly. Item-8 investigation: the 2026-12-21 runtime-ratio anomalies (Stop-Motion 0.028, M3GAN 2.0 0.030, Charlie the Wonderdog 0.094, Ash 2.04) and Ash→Avatar: Fire and Ash title match all ran before commit c7c5ab1 (v0.5.0.8, 2026-12-21 23:27 UTC) which introduced `RuntimeMatches`, `RuntimeMs` propagation and strict prefix title matching — those scans used a pre-v0.5.0.8 deployed build, not a current bypass. Review 3 refinements: LLM chunk retries are bounded (3) with cancellable delay, persistent failure fails the stage with counts and removes stale `llm.json`; language coverage requires full LLM success evidence when LLM is required (word-list-only stays complete when the subtitle gate passed); wordlist takes the HIGHEST severity per cue and drops commonly non-profane additions; dedupe merges wordlist+LLM same-cue language mutes only when the union is ≤1.5× the word-list cue span (merging to the higher severity + union span, dropping the LLM entry only when merged entries fully cover its span; otherwise both entries stay unchanged, so no muted millisecond is lost and max severity is never lowered — verified by property test and the existing overlapping-mute playback tests); unreadable prior drafts still target the existing chain; manual publish offers explicit confirmed publish-as-new only after actual HTTP 404 (never 403, status-code based) and renders a confirmed "Publish as new chain" button on the server-rendered result page only for that 404 offer; registry 400 `edition-identity-violation` produces a clear specific message with no new chain/duplicate. Regenerating a review-trimmed guide still lands as PENDING_REVIEW and the approved guide stays live until reviewer approval (existing registry contract, no plugin change). Playback enforcement is unchanged. §3.4, §3.6, §6.1, §6.3 and §6.5 amended. **Security hardening (same uncommitted release, 2026-12-24):** every `/AngelFin/*` route now requires Jellyfin `RequiresElevation` (administrator) by explicit `[Authorize]` plus a default `AngelFinAuthorizeConvention` for new controllers; the anonymous allow list is EMPTY (standalone `/AngelFin` landing page removed; `/AngelFin`, `/dashboard`, `/generate` and `styles.css` all return 401 anonymously, admin HTML/cards remain for the settings page). Browser settings/dashboard/generate requests carry the web client's Authorization header via its API client in scripted requests, and native form posts (including publish confirmation/publish-as-new) are converted to scripted fetch; standalone-only inline scripts were removed from server pages. `GET /AngelFin/claims` is admin-protected (watcher already sends its Jellyfin API-key header; API keys get the Administrator role in Jellyfin 12.4); `generation-config/models` only sends a saved LLM key to the saved endpoint's own origin and both probes accept only absolute http/https URLs; docs/comments claiming authenticated scope/no-auth are corrected; post-deploy live checks run anonymous GETs first, use only proven-harmless anonymous POSTs, never POST generation-config anonymously, and verify an already-installed Community guide import (`scripts/post_deploy_auth_check.py`, §5.5).
- **v0.3.2 (2026-12-23):** **Playback caps, clustering order, audio binding and user-seek semantics.** §7 skip hard cap raised from 30% to 50% (mute cap remains 30% configurable; 15% skip warning unchanged) across loader, compiler, sanity caps, JCF converter and generation gates. The skip hard cap is measured on the UNION of unclustered eligible skip cues — not cluster-expanded spans and not padding; same-category clustering runs AFTER the cap decision with the configurable gap and a 120,000 ms maximum block span (blocks split at cue boundaries, non-overlapping; language/mute never merge), so clustering can never inflate the cap basis and drop legitimate skips. Spoken-language binding normalizes ISO 639-1 and ISO 639-2 B/T (including bibliographic codes) to a canonical code; null/blank/`und`/`unknown` remain unknown and take the degrade path. User-seek landed suppression clears when the playhead leaves the block window on either side; seek detection classifies position deviations even after paused or stale (>5 s) report gaps (paused compares against the held anchor; stale clamps the expected advance to the staleness threshold and exempts wall-time-consistent continuous playback). §3.3, §3.6, §3.7, §4, §5.3, §6.3 and §7 amended.
- **v0.3.1 (2026-12-22):** **JCF sidecar import (§3.7).** The plugin parses sibling Jellyfin Content Filter / MovieContentFilter WebVTT sidecars (`<media stem>.jcf`, then `.JCF`; legacy `WEBVTT MovieContentFilter` headers accepted, non-WEBVTT rejected with `FormatException`) and converts them to in-memory AngelFin filter documents: schemaVersion 1 movie documents or schemaVersion 3 series documents with one episode block for episode snapshots, deterministic `filterId` `jcf_<itemId N>`, mapping into the five categories with kebab subcategories, severity/action tables, structural drops, normalization (600,000 ms interval splitting, runtime clamps, 30% cumulative caps with chronological-suffix drops), `imported` provenance, `partial` coverage and recomputed counts. Resolver looks up the sidecar per item path, validates through `FilterLoader`, caches per file fingerprint and logs one warning on failure without breaking playback. Coordinator evaluates the sidecar only when no JSON filter produces a Confirmed match; missing snapshot TMDB id/runtime leaves behavior report-only/no-enforcement. VidAngel fetching remains out of scope. §3 (new §3.7) amended.
- **v0.3.0 (2026-12-19):** **Series filters (schemaVersion 3).** One filter document per series carrying per-episode timelines in `episodes[]` (season/episode coordinates, per-episode edition runtime, coverage, entries) with no top-level `edition`/`entries`/`coverage`; loader accepts schemaVersion 1|2|3. Series identity matching = series TMDB id + (season, episode) + that episode block's edition runtime ±60s, never the title+year fallback; unconfirmed matches revalidate accepted bindings per episode item id using the episode block runtime. One registry chain per series (`flt_<series-slug>_<year>`); later batches publish whole-series revisions of the same chain. Series generation batches discover library episodes (Specials season 0 excluded unless requested), fan out per-episode pipeline jobs (subtitle lookup by item id, episode-aware subtitlecat gate, per-episode Trickplay), assemble one v3 document from the latest completed draft per episode across all batches of the series, deploy one local file per series and publish to Community (new chain first, revision afterwards); evidence frames upload per episode with season/episode coordinates. Community accepts schemaVersion 3, aggregates TV content from series-document episode blocks, reviews series revisions in an episode-tabbed editor under a series identity guard, and stores evidence episode coordinates. Plugin dashboard/settings UI gains series picker rows, season selection, a series batches table and series filter rows. §3 (opening + new §3.6), §3.3, §3.5, §6 (new §6.5), §8 (new §8.2), §9, §10 and §11 amended.
- **v0.2.6 (2026-12-16):** Reviewer evidence frames. A PENDING_REVIEW revision may carry one cropped trickplay thumbnail per surviving vision hit (confirm-confirmed entries + sweep hits inside vision-sweep skip entries), uploaded by the plugin after publish (`POST /filters/{filterId}/revisions/{revisionId}/evidence`) and shown inline under the matching entry in the Community review editor. Reviewer/moderator-only, served private/no-store, deleted the instant the revision is approved, corrected or rejected; the plugin does not ship hosted frames otherwise. §6.2, §7, §8 and §8.1 amended accordingly.
- **v0.2.5 (2026-12-14):** Generation→Community flow change (open-source community growth): every generated filter is **published to Community automatically** on job completion — the plugin posts the mapped draft as a NEW filter chain (`via: "plugin"`), which lands PENDING_REVIEW for review per §8.1 — replacing the private-draft + explicit-publish flow (the private `/ingest` endpoint and manual approval step are retired for the plugin's generation path; the manual Publish action remains as a retry/revision fallback). Local auto-deploy on completion is unchanged, so the generating user is enforced without waiting for review. Because publishing is mandatory, generation now REQUIRES a configured Community registry URL and a publish-scoped device token: enqueue fails closed without them (local-only generation mode is removed). §6/§6.1 rewritten accordingly.
- **v0.2.4:** Studio retired entirely — **two products remain**: Plugin (execution + generation) and Community (distribution + single UI). Generation pipeline moves into the C# plugin as serialized idle-priority Jellyfin scheduled tasks, reading subtitles/Trickplay from local disk and calling a user-configured LLM endpoint; §6 rewritten with normative porting rules from the legacy TypeScript pipeline (§6.3: subtitle fallback/English gate, lenient LLM JSON parsing, action contract, merge rules, validation gates) and generation configuration (§6.4). `/api/studio/v1` (old §6.3) deleted; PLG-052's Studio-client surface becomes internal. Migration: AngelFinApp retires only after plugin generation + Community review/deploy verified end-to-end.
- **v0.2.3:** Removed the local Studio editor entirely — Studio is a headless API-only worker; the Next.js timeline component is donated to Community as the platform's single user-facing interface. Studio drafts submit to the author's Community account as private drafts, edited in the browser; the authorReviewed flag is dropped. Local-only mode (no Community) has no editor: report-only until opted in, or the plugin dashboard binding flow as minimal approval. Phase 3 roadmap updated.
- **v0.2.2:** Studio split into headless Studio Core + optional editor UI over one private API — generation and submission need no browser. Community becomes the primary human-review surface: review-pending queue for machine-generated submissions with a Community-hosted timeline editor (approve/correct/reject), and a fork/derive model (`POST /filters/{filterId}/fork`) letting any user copy a published filter, edit timestamps privately or publish an attributed derived revision. Scope guard added: editing/review only — generation, media hosting and inference remain Studio-side. Phase 3/4 roadmap items added accordingly.
- **v0.2.1:** Review amendments — clustering default restored to 60s (validated live; user-adjustable in plugin preferences); Phase 1 test plan now cites known Moonfin constraints (query-param-only seek, ~1s position lag, unreliable IsMuted reporting); v1 edition-matching predicate defined (TMDB id + runtime ±60s = confirmed, else user-confirmed or report-only); audio-track language binding specified for dialogue mutes.
- **v0.2:** Three deployable products; local Studio authoring; metadata-only Community; Plugin control plane; edition-aware schema; revised trust, API and roadmap. Incorporates architecture discussion and review recommendations as draft design choices, not implemented or benchmarked capabilities.
- **v0.1:** Initial two-component web platform/plugin split, including proposed hosted generation and frame contribution.
