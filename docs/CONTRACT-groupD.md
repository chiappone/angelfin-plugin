# CONTRACT — Group D wave (PLG-054, PLG-055, PLG-060)

Lead-owned (subagents must NOT edit): `Directory.Build.props`, `docs/ARCHITECTURE-v2.md`,
`docs/BACKLOG-plugin.md`, GitHub issues/board. All remote pushes are done by the lead.

## Shared facts (baseline, verified 2026-12-11)
- Plugin repo `~/Projects/AngelFin/angelfin-plugin`, build `~/.dotnet/dotnet build` (net10.0,
  TreatWarningsAsErrors — zero warnings required), tests `~/.dotnet/dotnet test`
  (baseline: 678 passed / 0 failed).
- Community repo `~/Projects/AngelFin/angelfin-community` (Next.js). No unit-test runner;
  verify with `npx tsc --noEmit` and `npm run build`.
- Community API base path: `api/registry/v1`. `GET .../filters/{filterId}/revisions/{revisionId}`
  already serves a strong ETag and honors If-None-Match → 304 (server side of PLG-054 done).
  `src/lib/auth.ts` has scopes `read | publish | report`; prisma has a `Report` model.
  `src/lib/etag.ts` has `etagMatches`; revision envelope shape:
  `{ status, revisionId, revision, etag, document }`.
- Plugin Community client: `Registry/CommunityDraftClient.cs` (`ICommunityDraftClient`,
  `FetchLatestAsync(filterId, cachedEtag, ct)` already ETag-aware) and
  `Registry/JellyfinCommunityRegistryClient.cs` (`IRegistryClient.FetchRevisionAsync` —
  NOT yet conditional).
- Token/scopes plugin-side: `Security/DeviceTokenStore.cs` (`TokenScope`, `ScopeGate.Require`
  — publish fails closed). Dashboard: `Api/AngelFinDashboardController.cs`,
  `Api/AngelFinDashboardPage.html`, `Api/AngelFinDashboard.css`.
- Filter document schema v1: `Filters/FilterDocument.cs` (+ validation in `Filters/FilterLoader.cs`,
  schemaVersion major 1 only). App filter actions mapping: `AngelFinApp/src/lib/filter-actions.ts`.

## Agent A — PLG-054 (#46): conditional fetch + revocation freshness (plugin repo ONLY)
Owns (disjoint): `src/AngelFin.Plugin/Registry/JellyfinCommunityRegistryClient.cs`,
`Registry/RegistryMatchService.cs`, `Registry/FilterCache.cs`, `Registry/RegistryMatchModels.cs`,
`Registry/RevisionUpdateDecider.cs`, `Registry/CommunityDraftClient.cs`, new/updated tests in
`tests/AngelFin.Plugin.Tests/` (Registry-named files only).
Deliverables:
1. `FetchRevisionAsync` sends `If-None-Match` from a caller-supplied cached etag; 304 → return a
   not-modified result (extend `RegistryFetchResult` or add a result type) with no body download.
   `RegistryMatchService`/cache passes the cached etag it stored.
2. Revocation: when a fetched/matched revision's status is REVOKED, it is NOT selected for
   playback — deselect and fall back per PLG-040 behavior. Surface "freshness unknown/stale"
   state (cache age) in the match/status model so the status surface can show a stale banner
   (model + log only; do NOT edit dashboard files — the banner lands post-wave).
3. xUnit tests: 304 path (stub HttpMessageHandler asserting If-None-Match header + no body read),
   revoked-deselection, stale-freshness flag. Fake-clock `ITimeProvider` pattern for cache age.
Do NOT touch: `Api/**`, dashboard files, `Security/**`.

## Agent B — PLG-055 (#47): one-click reports (community + plugin repos)
Owns (disjoint): community `src/app/api/registry/v1/filters/[filterId]/report/route.ts` (new),
community `src/lib/**` only if a report helper belongs there (do not alter existing scope/auth
semantics — `requireAuth(header, "report")`), plugin `Registry/CommunityReportClient.cs` (new,
interface-first like `ICommunityDraftClient`), plugin `Api/AngelFinCommunityController.cs`,
plugin `Api/AngelFinDashboardPage.html` + `AngelFinDashboard.css` (Activity section only),
plugin tests (CommunityReport-named files only).
Deliverables:
1. Community: `POST /api/registry/v1/filters/{filterId}/report` — auth scope `report`,
   validates body `{ revisionId, kind: "wrong-skip"|"missed-content", occurredAt, note? }`,
   persists via the `Report` model, returns the report id. Reject payloads containing media/
   subtitle/frame/credential fields (§7 — content-issue descriptions only).
2. Plugin: report client posting to that endpoint with the scoped token via
   `JellyfinCommunityRegistryClient.ApplyTokenHeader`-style header logic; 401/403 → fail closed
   via `ScopeGate` semantics (token marked invalid, no retry loop).
3. Dashboard Activity section: per-event "report" action (wrong-skip / missed-content), tied to
   the event's revisionId + edition + timestamp; works in report-only mode (reports what would
   have fired); zero outbound calls when no Community endpoint/token is configured
   (private/local-only mode) — surface an inline "not configured" message instead.
4. xUnit integration test against a stub registry (HttpMessageHandler): report reaches the stub
   with correct revisionId; private mode issues zero requests.
Do NOT touch: `Registry/JellyfinCommunityRegistryClient.cs`, `Registry/RegistryMatchService.cs`,
`Registry/FilterCache.cs`, `Directory.Build.props`.

## Agent C — PLG-060 (#29): app filter export → schema v1 (AngelFinApp repo ONLY)
Owns (disjoint): new files under `AngelFinApp/scripts/export/` (export + revalidation scripts,
plain Node/TS run with the app's toolchain) — do not modify existing app source. The plugin repo
is READ-ONLY reference (do not modify, do not run builds in it).
Deliverables:
1. Export script: read Angelfin app filters (`filtersJson` — see `src/app/api/filters/` routes and
   `src/lib/filter-actions.ts` for the stored shape) from the live Postgres DB, map each filter to
   a schema-v1 `FilterDocument` (source of truth: plugin `Filters/FilterDocument.cs` +
   `FilterLoader.cs` validation: schemaVersion 1, entries sorted by startMs, no interval > 600s —
   split long skips into sub-cap chunks). resolveAction mapping preserved: language → mute
   defaults.
2. Edition revalidation script: for each exported document, re-check edition predicates
   (audio/subtitle language, edition fields) against the source filter's stored editions and
   report mismatches.
3. Output: one JSON file per filter into `AngelFinApp/scripts/export/out/`, plus a summary
   (filters exported, entries, split chunks, revalidation results). Include a README section in
   `scripts/export/` documenting the run command and DB connection assumptions.
4. Validate WITHOUT touching the plugin repo: copy `FilterLoader`-equivalent checks into a scratch
   harness under `$BH_AGENT_WORKSPACE` if needed, or reason from `FilterDocument.cs`/`FilterLoader.cs`
   source. The lead loads the output into the live plugin for final acceptance.

## Rules for every agent
- Commit LOCALLY on your current branch after `git pull --rebase`. Do NOT push — the lead pushes
  after verifying. Never `git add -A`; add only your owned paths. Never `git stash`, `git clean`,
  `git restore`/`checkout` of paths you don't own; never edit files another agent owns.
- Do not touch `Directory.Build.props` (the lead owns the version bump).
- Put throwaway harnesses in your scratch workspace, never in the repo.
- Verify before reporting: plugin agents run `~/.dotnet/dotnet build && ~/.dotnet/dotnet test`
  and quote the test count; agent B also runs `npx tsc --noEmit` in angelfin-community;
  agent C runs its export script against the real DB and quotes the summary.
