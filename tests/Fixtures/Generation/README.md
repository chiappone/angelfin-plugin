# Generation cross-language fixture harness (PLG-100a, Agent F)

Proves that the C# generation-analysis ports match the legacy TypeScript
pipeline **exactly**, by anchoring every fixture case's `expected` value to the
real legacy TS output — never hand-derived expectations.

```
cases/*.json                 fixture cases (name, module, input, expected[, xfail, xfailReason])
run-legacy.mjs               TS driver: regenerates / validates `expected` against the REAL TS
../../AngelFin.Plugin.Tests/Fixtures/Generation/CrossLanguageFixtureTests.cs
                             xUnit theory: runs the C# module on `input`, deep-compares vs `expected`
```

## Modules and legacy sources

| `module` value      | C# port (`src/AngelFin.Plugin/Generation/Analysis/…`) | Legacy TS (AngelFinApp, READ-ONLY) |
|---------------------|--------------------------------------------------------|-------------------------------------|
| `subtitleParser`    | `SubtitleParser.Parse`                                 | `parseSubtitles` in `src/lib/subtitle-parser.ts` |
| `wordlist`          | `WordlistClassifier.Classify`                          | `classifyWordlist` in `src/lib/classifiers/wordlist.ts` |
| `sceneMerge`        | `SceneMergeService.Merge` (default gap 60000)          | `mergeSkipEntries` in `src/lib/vision-classifier.ts` |
| `llmResponseParser` | `LlmResponseParser.StripThinkBlocks` + `ExtractEntryCandidates` | think-strip regex + lenient parse rules from `src/lib/vision-classifier.ts` + `src/lib/classifiers/llm.ts` |

## How `expected` is generated

`run-legacy.mjs` runs the **actual legacy TypeScript**:

- `subtitle-parser.ts`, `filter-actions.ts` and `classifiers/wordlist.ts` are
  copied **verbatim** into `.build/ts/` (gitignored) and compiled with the
  legacy repo's **own `tsc`** (`AngelFinApp/node_modules/.bin/tsc`).
- `mergeSkipEntries` + `VisionEntry` are sliced **verbatim** out of
  `vision-classifier.ts` (the file as a whole imports the Prisma DB layer and
  cannot be loaded standalone) and compiled the same way.
- The `<think>`-strip regex literal is extracted from `vision-classifier.ts`
  at runtime, so the harness tracks the real legacy pattern.

Two deterministic, documented projections map legacy shapes to the fixture
(schema-v1) shapes, applied to the real TS output:

- wordlist: TS `{id, startMs, endMs, action, category, subcategory, severity,
  label, fadeMs}` → schema-v1 entry (`action` → `recommendedAction`;
  `id`/`fadeMs` have no schema-v1 counterpart; `provenance:
  {source: "wordlist", reviewed: false}` added by the C# port).
- sceneMerge: fixture entries → `VisionEntry` (`recommendedAction` → `action`,
  legacy `id`/`fadeMs` synthesized, `provenance` carried through untouched by
  the TS spread), real `mergeSkipEntries(entries, 60000)` run, output
  projected back.
- llmResponseParser: the legacy code never JSON-parses raw replies — it strips
  `<think>` blocks (regex above), recovers objects leniently per-object (the
  `parseSweepJson` technique in `vision-classifier.ts`), and applies the
  `llm.ts` field rules (`category || 'misc'`,
  `Math.min(5, Math.max(1, Math.round(f.severity || 3)))`, `Math.max(0, start)`,
  `review ?? true`, label folding `` `[REVIEW] ${label}` `` with
  `label = f.label || ''`). The driver encodes exactly these rules so the C#
  parser is anchored to a runnable legacy-side reference. Note: legacy
  `llm.ts` mapped missing optional string fields to `''`; the C# contract maps
  them to `null` — the fixtures encode `null`.

## Commands (verified on this machine)

```bash
# Regenerate `expected` for every case from the real TS (only when deliberately
# adding/changing cases — this rewrites the case files):
node tests/Fixtures/Generation/run-legacy.mjs --regen

# Validate every case against the real TS (what CI/reviewers should run):
node tests/Fixtures/Generation/run-legacy.mjs

# Single case:
node tests/Fixtures/Generation/run-legacy.mjs --case wordlist-multi-severity-lowest-wins

# C# side (SDK not on PATH):
~/.dotnet/dotnet test tests/AngelFin.Plugin.Tests --filter "FullyQualifiedName~CrossLanguageFixture"
```

Caveats:

- `run-legacy.mjs` needs `node` (v22+; verified on v22.23.2) and the legacy
  repo checkout with `node_modules` installed (its `tsc` 5.9.3 is used).
  The legacy repo is located as `<plugin-repo>/../AngelFinApp`; override with
  `ANGELFIN_LEGACY_ROOT=/path/to/AngelFinApp` if your checkout lives elsewhere.
- The xUnit test locates `tests/Fixtures/Generation/cases` by walking up from
  its own binary path; out-of-repo scratch runs can set
  `ANGELFIN_FIXTURE_CASES_DIR` instead.
- `.build/` is scratch output and gitignored.

## xfail mechanism

A case with `"xfail": true` + `"xfailReason": "..."` documents a reviewed,
known divergence between the C# port and the legacy TS (a real port bug that
belongs to a module this harness does not own). The xUnit theory **passes**
while the mismatch persists and **fails (XPASS)** if the outputs ever start to
agree — remove the marker then. Currently xfail:

- `llm-missing-fields-review-defaults` — C# emits `[REVIEW]` (no trailing
  space) for a missing label; legacy `llm.ts` folding yields `[REVIEW] `
  (trailing space). Cosmetic (downstream matches on `startsWith('[REVIEW]')`)
  but an exact-behavior mismatch. Reported to the lead (PLG-100a).

## Adding cases

1. Create `cases/<name>.json` with `name`, `module`, `input`, `"expected": null`.
2. `node tests/Fixtures/Generation/run-legacy.mjs --regen <name>` (or `--regen`
   for all) — fills `expected` from the real TS.
3. Run the xUnit theory; if C# ≠ TS, do NOT hand-edit `expected` — either fix
   the C# module (if you own it) or, if it is a genuine port bug in someone
   else's module, report it and mark the case `xfail` with a reason.
4. Cases double as xUnit inputs automatically — no C# changes needed for new
   cases.
