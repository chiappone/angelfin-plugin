# AngelFin Platform Architecture & Specification

> **Status:** DRAFT — for review  
> **Version:** 0.2.6 (2026-12-16)  
> **Supersedes:** v0.2.5 (2026-12-14)  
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

## 3. AngelFin Filter Document (schema v1, proposed)

One portable JSON contract. A logical filter has a stable identity; each published revision is immutable. Local drafts can be edited and exported without a Community account. Example values are illustrative, not verified movie data.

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

Community and the plugin validate against a shared JSON Schema with cross-language test fixtures (TypeScript/Zod from the legacy app and C#). Reject unsupported schema versions, unknown required action/category values and invalid timestamps. Ignore unknown optional fields.

- Integer millisecond offsets on the media playback timeline; start inclusive, end exclusive.
- `0 <= startMs < endMs <= edition.runtimeMs`; maximum single interval 600,000 ms by default (§7).
- Sort entries by start time; allow overlapping raw annotations, normalize execution intervals.
- Severity is 1–5; machine confidence, when present, is 0–1 and is not a calibrated probability unless validated.
- Counts recomputed on publication. Registry derives author identity, revision metadata and verification status rather than trusting uploaded claims.
- Published revision content is immutable; a digest of canonical JSON can support integrity checks (canonicalization must be specified before implementation).

### 3.3 Media identity and edition matching

A TMDB/IMDb ID identifies a work, not a particular timeline. Theatrical, extended, international and differently paced releases may have incompatible timestamps. Multiple encodes can share an edition if their timelines match.

- Require runtime for publication and matching; preserve optional edition labels, frame rate, audio language and versioned fingerprints.
- Resolve work via Jellyfin ProviderIds; title/year is a discovery fallback only.
- Compare local runtime, edition hints and available fingerprints before applying filters. Runtime alone is insufficient to prove an exact match.
- **v1 matching predicate (ship with schema validation):** a match is *confirmed* when the TMDB id matches AND local runtime is within ±60s of the edition's declared `runtimeMs` (and edition label matches, if both declare one). Any other case is *unconfirmed* → enforce only after the user explicitly accepts the binding; otherwise report-only. Fingerprint matching extends but never replaces this predicate.
- Distinguish confirmed compatible, probable/unconfirmed and incompatible matches. Require local confirmation or stronger evidence before enforcing an unconfirmed match; otherwise offer report-only mode or local generation.
- Bind dialogue filters to the relevant audio language/track; subtitle language alone does not establish spoken-language compatibility. At playback, revalidate the binding when the audio track changes (or the session's track is discovered): if the active track's language is unknown or differs from the filter's `audioLanguage`, degrade `language`-category mutes for that session to report-only rather than muting wrong-track dialogue. Skips for visual categories are unaffected (they are track-independent for a given edition).
- Cache the selected revision and local media-source binding. Revalidate when a file/edition or audio track changes.
- Defer automatic offset correction, subtitle alignment and perceptual fingerprint matching until after the initial proof of concept. Fingerprint formats and tolerances remain open design decisions.

### 3.4 Coverage and provenance

Coverage per category: `notAnalyzed`, `partial`, or `complete` (the declared analysis scope, not a guarantee of detection). Record method, sampling interval and analysis limitations in provenance as available. A 10-second visual sweep can miss short scenes; zero detections do not establish that a movie is safe.

Sources: `wordlist`, `llm`, `vision-confirm`, `vision-sweep`, `manual`, `imported`. Keep generation method, entry review, full-timeline review, edition match and moderator verification separate. Verification is revision-specific. Human review can outperform automated generation; do not rank filters solely by pipeline type.

Optional `meta.filteredContentSummary` is a plain nonblank string of at most 600 characters generated deterministically offline once from the final normalized draft entries. It summarizes categories/actions with a closed safe taxonomy (an allowlist of unambiguous subtype terms/synonyms; every other subtype falls back to the neutral broad-category wording), aggregates repeated displayed phrases, never quotes labels, words, paths or evidence, omits unknown severity, is absent on legacy documents, and when no verified visual analysis actually succeeded (not merely when vision is configured) appends one explicit three-state limitation computed from recorded stage outcomes, not inferred from final-entry provenance alone: a trusted visual analysis omits any limitation; otherwise if any vision stage changed the recommendations (confirm confirmed or dropped an entry — promotion keeps `llm` provenance and a drop removes the entry — sweep added entries, or vision provenance) the summary carries the neutral limitation `Visual analysis could not be verified.`; only when no vision decision affected the result does it use the subtitle-only disclosure. Normal, broad and compact prose use the same state, never claiming verified vision or calling the summary subtitle-only when vision influenced it. Visual-analysis evidence is tracked separately from candidate decisions and legacy sweep status accounting (the summary is an observer only and never gates, drops or rewrites sweep candidates or legacy `sheetsAnalyzed`/`sheetsFailed` counts): a confirm reply counts only when the verdict object carries a top-level content verdict field and no meaningful top-level `error`/`errors` payload (explicit negatives count; empty objects, error payloads, suffixed property names, quoted diagnostics, confidence-only or arbitrary braced text does not; error/errors is accepted in both property orders and shared with sweep), and a sweep counts only when `vision-sweep-stats.json` reports `summaryEvidenceSheets` from a reply without a meaningful top-level `error`/`errors` payload that carries a genuine top-level empty `hits` array or recognizable hit objects as direct elements of that array (unrelated arrays, error replies with placeholder arrays in either property order, sibling example objects, quoted diagnostics or hits nested inside an error payload do not count). Malformed wrappers with bare property names are credited only when the isolated `hits` value parses as a structured JSON array passing the same direct-element checks; nested arrays or unverifiable fallback values are conservatively not credited. Malformed-wrapper JSON-quoted property names are decoded before semantic checks (for example `"\u0065rror"` is treated as `error`, so a meaningful escaped `error`/`errors` payload is not credited), while Malformed-Unicode decoding failures in JSON names or string values (for example a lone escaped surrogate) yield no trusted evidence for that reply only: the observer forces decoding of names/values (including malformed-wrapper and isolated-array fallbacks) and fails closed locally without aborting generation, changing legacy candidates/status, or discarding evidence from other replies, while valid Unicode escapes still count. The gore subtype stays specific only for explicit `gore`/`gory`; `guts`, `dismemberment`, `mutilation` and similar terms fall back to broad violence wording, while `graphic violence` remains specific. Legacy checkpoints without the new counters are honored only through persisted positive evidence (confirm/drop decisions or persisted sweep hits) for verified analysis; an explicit modern zero is authoritative for verified analysis and never reclassified through legacy fallback, but persisted confirm/drop decisions still mark that the vision stage changed recommendations and therefore select the neutral limitation rather than subtitle-only wording. An empty filter reports that no mutes or skips are recommended — not that content is safe.

### 3.5 Revisions and composition

Stable `filterId`, immutable `revisionId`, monotonically increasing revision and optional `supersedes`. Support explicit revision pins, rollback, revocation and conditional fetch (ETag). Do not silently replace an active session's filter; apply approved updates at the next playback start. One selected filter per media source in v1; allow future composition without losing provenance.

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

Modes: `enforce`, `notify` (if supported), `report-only`. Clamp padding to runtime and apply limits after clustering and overrides. Clustering default: 60s gap (the value validated live on Wuthering Heights across 15s/30s/60s experiments; it is a user preference and remains adjustable per-user in the plugin). Never unmute a user who was already muted where state is observable. Provide a clear local status when a category lacks coverage or a client cannot enforce an action. Do not silently claim filtering succeeded.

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

### 5.3 Plugin playback model (v1)

Moonfin is the first validation target, using an unmodified client. Other clients are supported only after capability testing. The current Node watcher is a migration fallback, not a second simultaneous executor.

- Subscribe to Jellyfin playback start/progress/stop events and available pause/seek state. Resolve the selected media source, filter revision and user preferences before enforcement.
- Playback reports may be infrequent. Maintain a monotonic estimated playback clock anchored to the latest client position, schedule commands between reports, and reconcile on fresh events. Stop extrapolation on pause, known buffering, stale or unreliable state; invalidate timers on seeks, session changes and disconnects.
- Mute via supported session Mute/Unmute commands, preserving user mute state when observable. Port the existing watcher's `mutedByUs` / `userWasMuted` behavior and handle manual volume changes, passthrough and unsupported controls. Do not assume command acceptance proves audible muting.
- Skip via supported SeekTo commands or native Media Segments where appropriate. Track pending seeks and acknowledgments; avoid repeated seek loops, and rearm appropriately if a user deliberately seeks backward. Do not execute native skip and remote skip for the same interval.
- Compile normalized intervals with skip precedence, handle overlapping mutes, and cancel pending actions at session end. Reconcile plugin-owned mute on stop/disable where possible.
- Validate actual audio/video behavior, not only API success, against pause, seek, resume, buffering, disconnect, concurrent users and audio passthrough scenarios.
- If reliable remote muting cannot be achieved, expose the limitation and pursue a generic upstream auto-mute segment capability in Jellyfin/Moonfin. Do not require a fork or automatically substitute skip for mute without user consent.

### 5.4 Deployment and connectivity

The plugin runs wherever Jellyfin runs; generation uses Jellyfin's own file access (subtitles, Trickplay sheets are local) and an explicitly configured LLM endpoint. The LLM endpoint can be local (Ollama/vLLM, e.g. a GPU box on the LAN) or an explicitly configured external model API. External inference may transmit subtitles/images to that provider; require separate consent and disclose the provider/data flow in plugin configuration. No such inputs are sent to Community. Secrets stay local, never in filters or job logs.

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
4. The plugin assembles a schema-valid draft, deploys it into the local filter cache (bound to the edition, used for playback immediately), and publishes the document to Community as a NEW filter chain with the scoped device token (`via: "plugin"`). The submission lands PENDING_REVIEW — invisible to search/downloads until a reviewer approves it (§8.1). Returned publication identity (filterId, revision, ETag, status) is stored locally and shown in the dashboard; a publish failure never fails the completed job (the manual Publish action can retry).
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

- **Subtitle acquisition**: Jellyfin embedded-SRT extraction can hang on large files — apply a short timeout and fall back to subtitlecat immediately. subtitlecat labels uploads by *claimed* language and mislabels happen: gate on an English-likelihood heuristic (sampled cues) and fall through to the next result; percent-encode detail-page paths.
- **LLM response parsing**: model responses can carry `<think>` blocks and malformed JSON (unescaped quotes, trailing prose). Never parse the whole response as JSON — strip think blocks, then extract objects/arrays leniently (per-object regex), never `JSON.parse`/`JsonSerializer.Deserialize` on the raw reply.
- **Classification contract**: spoken words → mute, visual events/whole scenes → skip; an explicit classifier `action` overrides the category default (§3.2 action model). The classifier prompt's category strings are the keys of the default-action map — keep both sides in sync.
- **Scene merging**: same-category skip entries merge across gaps ≤ 60s (user preference lives in the plugin, not published data); language/mute entries never merge.
- **Validation gates**: skip coverage warning 15% / hard cap 30% of runtime (§7) applied at draft time.

### 6.4 Generation configuration

Plugin configuration gains: LLM endpoint URL + model selector (with auto-detect probe as in the legacy app), per-pipeline toggles (vision confirm/sweep on/off), category scope, subtitle fallback toggle, generation concurrency (fixed at 1 in v1) and consent disclosure for external inference. No tokens or endpoints are stored in filter documents.

---

## 7. Trust, Safety & Abuse Model

Filters are playback-control data; treat them as untrusted input.

- Enforce schema and sanity limits independently at Community and Plugin. Max single entry 10 minutes; proposed 15% cumulative skip warning and 30% hard default cap; enforce a configurable cumulative mute cap (initial proposal 30%). Count union durations after padding/clustering, not double-counted annotations.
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

Potential later features: hosted inference (separate service, privacy/legal review), optional self-hosted registry, paid generation credits, TV episodes and other media servers. No payment or federation infrastructure required now.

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
- [ ] Timeline editor: port the donated Next.js timeline component; wire to pending reviews, private drafts and forks with edition-identity guards (§8.1).
- [ ] Review queue: pending_review state, reviewer approve/correct/reject transitions (§8.1).
- [ ] Fork/derive: fork endpoint, private fork drafts, derived-revision publication with `provenance.derivedFrom` attribution and edition-identity edit guards (§8.1).
- [ ] Plugin draft submission: plugin POSTs drafts to author's Community account; plugin deploy/publish re-targets Community drafts (§6.1).
- [ ] Test end-to-end contributor publication and separate consumer download without sharing media.
- [ ] Public plugin distribution via custom Jellyfin repository/GitHub releases initially; consider official catalog later.

**Phase 5 — Expansion (demand-driven)**
- [ ] Additional clients, episode support, stronger timeline fingerprinting and filter composition.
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
| Episodes | Keep schema extensible; implement series/season/episode identity later. |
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

- **v0.2.6 (2026-12-16):** Reviewer evidence frames. A PENDING_REVIEW revision may carry one cropped trickplay thumbnail per surviving vision hit (confirm-confirmed entries + sweep hits inside vision-sweep skip entries), uploaded by the plugin after publish (`POST /filters/{filterId}/revisions/{revisionId}/evidence`) and shown inline under the matching entry in the Community review editor. Reviewer/moderator-only, served private/no-store, deleted the instant the revision is approved, corrected or rejected; the plugin does not ship hosted frames otherwise. §6.2, §7, §8 and §8.1 amended accordingly.
- **v0.2.5 (2026-12-14):** Generation→Community flow change (open-source community growth): every generated filter is **published to Community automatically** on job completion — the plugin posts the mapped draft as a NEW filter chain (`via: "plugin"`), which lands PENDING_REVIEW for review per §8.1 — replacing the private-draft + explicit-publish flow (the private `/ingest` endpoint and manual approval step are retired for the plugin's generation path; the manual Publish action remains as a retry/revision fallback). Local auto-deploy on completion is unchanged, so the generating user is enforced without waiting for review. Because publishing is mandatory, generation now REQUIRES a configured Community registry URL and a publish-scoped device token: enqueue fails closed without them (local-only generation mode is removed). §6/§6.1 rewritten accordingly.
- **v0.2.4:** Studio retired entirely — **two products remain**: Plugin (execution + generation) and Community (distribution + single UI). Generation pipeline moves into the C# plugin as serialized idle-priority Jellyfin scheduled tasks, reading subtitles/Trickplay from local disk and calling a user-configured LLM endpoint; §6 rewritten with normative porting rules from the legacy TypeScript pipeline (§6.3: subtitle fallback/English gate, lenient LLM JSON parsing, action contract, merge rules, validation gates) and generation configuration (§6.4). `/api/studio/v1` (old §6.3) deleted; PLG-052's Studio-client surface becomes internal. Migration: AngelFinApp retires only after plugin generation + Community review/deploy verified end-to-end.
- **v0.2.3:** Removed the local Studio editor entirely — Studio is a headless API-only worker; the Next.js timeline component is donated to Community as the platform's single user-facing interface. Studio drafts submit to the author's Community account as private drafts, edited in the browser; the authorReviewed flag is dropped. Local-only mode (no Community) has no editor: report-only until opted in, or the plugin dashboard binding flow as minimal approval. Phase 3 roadmap updated.
- **v0.2.2:** Studio split into headless Studio Core + optional editor UI over one private API — generation and submission need no browser. Community becomes the primary human-review surface: review-pending queue for machine-generated submissions with a Community-hosted timeline editor (approve/correct/reject), and a fork/derive model (`POST /filters/{filterId}/fork`) letting any user copy a published filter, edit timestamps privately or publish an attributed derived revision. Scope guard added: editing/review only — generation, media hosting and inference remain Studio-side. Phase 3/4 roadmap items added accordingly.
- **v0.2.1:** Review amendments — clustering default restored to 60s (validated live; user-adjustable in plugin preferences); Phase 1 test plan now cites known Moonfin constraints (query-param-only seek, ~1s position lag, unreliable IsMuted reporting); v1 edition-matching predicate defined (TMDB id + runtime ±60s = confirmed, else user-confirmed or report-only); audio-track language binding specified for dialogue mutes.
- **v0.2:** Three deployable products; local Studio authoring; metadata-only Community; Plugin control plane; edition-aware schema; revised trust, API and roadmap. Incorporates architecture discussion and review recommendations as draft design choices, not implemented or benchmarked capabilities.
- **v0.1:** Initial two-component web platform/plugin split, including proposed hosted generation and frame contribution.
