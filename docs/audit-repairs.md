# Audit repairs and follow-up verification

Baseline: `main` commit `3229584a368372ff4fed6486d502cf6ded28d809`.
This branch implements the November 2026 broad audit's 13 defect groups and the
measured archive-streaming repair. It also adds hosted-content checks, bounded
alias generation/diagnostic sampling, and explicit compression policy selection.

## Coverage map

| Audit item | Repair | Regression coverage |
| --- | --- | --- |
| F01: non-atomic destination deletion | Preserve destination, preflight all conflicts, create new files when overwrite is false, reject existing symlink traversal | `ExtractionSafetyTests` |
| F02: successful empty test runs | Explicit xUnit VSTest adapter, shared/CI runsettings fail empty selections, retained TRX files, CLI test project | Normal `dotnet test`; deliberate nonmatching-filter check exits 1 |
| F03: meaningful HTML/CSS mutation | Preserve parsed text exactly; exact text fingerprint; context-aware CSS marker/selector repairs | `StandardSnapshotProcessorTests`, `BlazorInlineCssProcessorTests` |
| F04: dispatch outside watchdog | One route deadline covers dispatch and result; startup and cleanup are bounded; late operations are observed | `BrowserWorkerTests` |
| F05: route representation ambiguity | Decoded logical `Path`/manifest values; escaped `UrlPath` at URL boundaries; strict URL input validation; no second manifest decode | `RouteContractTests`, hosted tests, archive processing regression, client behavior tests |
| F06: invalid output namespace | One target-aware file/directory namespace for source, generated, manifest and provider output | `OutputNamespaceTests` |
| F07: synchronous head script skips version checks | Defer metadata read until DOMContentLoaded | Client behavior tests using generated output |
| F08: visitor query loss | Preserve search/fragment through canonical and version recovery, including metadata-free fallback and aliases | Client behavior tests, alias output checks |
| F09: stale readiness metadata | Use the exact selected fresh readiness element; remove all protocol wrappers from the copy | Client executor behavior tests |
| F10: Netlify block reordering | Replace managed block in its original position; encode route tokens | `OutputNamespaceTests` |
| F11: inline alias script boundary | Segment-encode target URL and use HTML-safe default JSON serialization | Alias HTML parsing regression |
| F12: sitemap basename guessing | Exact local path resolution; missing/unknown child state remains conservative | `RenderingMetadataTests` |
| F13: CLI option arity and silent numeric fallback | Explicit flag/value sets, delimiter, strict usage validation, usage exit code 2 | `CommandLineTests` |
| P01: repeated ZIP metadata loading | One independent archive/seek stream per worker, reused across files | `ParallelStreamingTests`, portable before/after benchmark |
| G01: successful HTTP fallback accepted | CLI defaults to HTML + generated-route metadata checks; optional exact hash; bounded requests/body capture | `HostedContentTests` |

The audit's three fixture/expectation failures were corrected precisely: read
BOM-bearing XML as a stream, measure actual processed bytes without assuming
metadata additions always shrink a page, and emit required route metadata from
fake renderers. A new literal-percent fixture also includes the required loader.
Product validation was not relaxed to make these tests pass.

The first real Chromium CI run exposed an additional archive-validation defect:
an inline JavaScript template containing the text `<snapshot-ready>` was mistaken
for a leftover protocol element. Archive validation now parses the output HTML
and inspects actual elements. Script text cannot trigger the wrapper check or
satisfy the required head metadata/canonical-link checks. Focused regressions
cover both false rejection and false acceptance; the loader-only browser scenario
retains its original assertions.

## Local verification

On Linux with .NET SDK 10.0.404 / runtime 10.0.15:

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Protocol | 82 | 0 | 0 |
| Processing | 34 | 0 | 0 |
| Archive | 26 | 0 | 0 |
| Browser worker/localhost (without Chromium) | 9 | 0 | 0 |
| CLI | 14 | 0 | 0 |
| **Total .NET cases** | **165** | **0** | **0** |
| JavaScript (17 DOM/behavior + 5 existing checks) | **22** | **0** | **0** |

The solution build/test used the normal VSTest path, with the real Chromium class
excluded. Processing was rerun after its final fixture correction. The client
build also passed. A filter deliberately selecting no CLI tests returned exit 1,
confirming that the empty-run guard is active even without explicitly supplying
`--settings` locally. Both benchmark projects compiled; all benchmark payload and
manifest/hash checks passed. `git diff --check` passed.

The repository SDK pin remains unchanged. CI uses that pin and exercises the
supported OS matrix. Local builds were serialized (`-m:1`, no compiler server)
after a temporary execution-environment disconnect. The disconnect did not lose
the source, lockfile, tests, or recorded measurements.

The local browser coverage uses real DOM execution through jsdom and mocked
Playwright interfaces for stalled transport/cancellation. CI runs the .NET and
JavaScript suites on Linux, Windows and macOS, and enables Chromium through
`SNAPSHOT_E2E=1` in a separate job. That job runs 11 cases: two actual browser
scenarios plus the same nine worker/localhost checks counted above. The browser
scenarios exercise a published Blazor application and a loader-only root that
navigates to a ready route. Ubuntu CI also packs the libraries/CLI, checks the
compact CLI package and installs it from the local package feed.

See the [PR checks](https://github.com/magiccodingman/Snapshot/pull/12/checks) for
the current commit's CI status. Every test job retains TRX files, and explicit
console logging exposes failure messages and stack traces in workflow logs.

## Measured streaming improvement

The same portable harness ran against the baseline and repaired implementations,
with three repetitions per case. At four workers:

| Tiny ZIP entries | Baseline median | Repaired median | Baseline cumulative allocations | Repaired cumulative allocations |
| --- | ---: | ---: | ---: | ---: |
| 500 | 126.17 ms | 2.42 ms | 231.61 MiB | 2.52 MiB |
| 2,000 | 3,470.39 ms | 13.58 ms | 2,963.71 MiB | 8.22 MiB |
| 5,000 | 19,898.67 ms | 41.83 ms | 17,357.36 MiB | 19.45 MiB |

The largest case measured about 476x less elapsed time and 893x less cumulative
allocation. Allocation totals describe churn across a run. Sequential execution
can still win with a cheap handler; this is not a blanket parallel-speed claim.
The harness also covers compressed/random data, delayed sinks and DOP 1/2/4/8.

[Streaming benchmark, commands and raw samples](../eng/benchmarks/Snapshot.Archive.Benchmarks/README.md).

## Compression experiment

All 36 complete synthetic builds succeeded with identical decompressed payload
hashes across SmallestSize, Optimal, Fastest and NoCompression. The default remains
SmallestSize; callers can select a policy through the API or CLI `--compression`.

Repeated text benefited from SmallestSize (9,062-byte ZIP / 8.36 ms median), while
Optimal produced 16,239 bytes / 4.95 ms. For pre-gzipped random inputs, SmallestSize
used 51.24 ms / 2,100,104 bytes; NoCompression used 5.84 ms / 2,100,641 bytes.
These fixtures demonstrate the tradeoff, not an automatic file-extension policy.

[Compression benchmark, commands and raw samples](../eng/benchmarks/Snapshot.Compression.Benchmarks/README.md).

## Compatibility and behavior decisions

- Non-atomic extraction preserves unrelated destination files. Atomic overwrite
  still explicitly replaces the destination directory as a whole; callers should
  choose the mode matching their intended publication semantics.
- Text whitespace is preserved even when HTML compaction is enabled. CSS styling
  may be external or applied after hydration. Comment/JSON/CSS compaction remains.
- Manifest routes are logical paths. HTML route metadata and URLs are escaped
  paths. Rebuild legacy artifacts whose relative percent-encoded routes were
  stored inconsistently; do not guess by decoding manifest percent sequences.
- A file/directory or target-case conflict now fails planning before publication.
  Exact manual source pages retain their precedence at canonical output paths.
- The original hosted-validator overload keeps its status/ETag behavior. Its new
  options overload and the CLI support content validation; the CLI defaults to
  route checks. Manual source pages require HTML but not generated route metadata.
- Hash validation is explicit because a host can transform response bytes. The
  root snapshot is requested at `/index/`, preserving the original root loader.
- Unknown CLI options and invalid numeric values now produce usage errors instead
  of being ignored or becoming defaults. Boolean options no longer take values.
- Bounded worker resources, alias caps during enumeration, and sampled diagnostics
  avoid unnecessary growth. Compression defaults and release versions are unchanged.

## Follow-up agent checklist

1. Check the PR's full CI matrix, including the real Chromium job and package/tool
   installation. Preserve TRX counts; do not bypass discovery or drop assertions.
2. Reproduce the extraction cases on native Windows and a case-sensitive filesystem,
   including overwrite modes, case conflicts, directory conflicts, cancellation,
   and junction/symlink rejection. OS behavior must agree with selected target mode.
3. Exercise a real published SPA with a synchronous head client, delayed readiness,
   stale consumed readiness nodes, retries, version/force-origin recovery, and
   visitor query/hash state. Include root and space/Unicode/literal-percent routes.
4. Deploy a disposable Netlify fixture with managed rules before a catch-all.
   Regenerate it twice; verify routes, ordering, response content and conditional
   GETs. Determine actual `ETag: ""` provider behavior before changing that syntax.
5. Repeat the portable benchmarks on representative large/compressed archives and
   realistic sinks. Compare DOP, peak working set, CPU, elapsed time and allocation;
   retain contents/hash checks. Avoid timing thresholds in unit tests.
6. Profile remaining optional optimizations before changing ownership or safety:
   reuse a validated Chromium launch; share a per-page DOM while retaining a fresh
   parse of serialized output; overlap source copying with bounded route rendering.
   These experiments are documented but deliberately not presented as completed
   or measured improvements.
7. Select independent package/client versions as part of the normal release
   workflow after validation. This PR does not publish packages or merge itself.
