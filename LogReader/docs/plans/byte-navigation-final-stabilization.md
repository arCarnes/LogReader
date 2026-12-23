# Final stabilization of desktop byte navigation

**Status** — Complete. The final measured runtime is `7b0e78d`. The starting revision, confirmed defects, validation and performance comparisons are recorded below. The [previous round](byte-navigation-follow-up.md) documents the earlier fixes and the historical baseline.

## Starting point

- [x] Read [AGENTS.md](../../../AGENTS.md), inspect Git status and record the actual starting revision. Preserve unrelated work and leave the completed plans intact.
- [x] Before runtime edits, build and freeze the Release app and its matching [UI timing harness](../../LogReader.Tests/UncPerformanceHarness/UncUiPerformanceHarness.csproj) in a separate, ignored local directory. Record hashes, SDK and fixture identities. If the new measurements need harness changes, arrange for the same instrumentation to run against both builds.
- [x] Check the private fixture manifest at `artifacts/byte-baseline-b03/matrix/manifest.private.json`. Resolve the user-provided `S:\Test` location to its underlying UNC path in the actual Windows session. Verify fixture hashes before use. Keep originals read-only and use owned disposable copies for appends or replacement tests. Keep raw paths, log text, manifests and reports out of Git.

Preserve public behavior, explicit ordinal lookup, unknown line numbers, indexed compatibility, MCP contracts, cancellation, source validation, the 1 MiB viewport budget and existing memory limits. Keep ordinary navigation free of historical scans and automatic dense indexing. Leave mapped-drive scheduling, thumb cancellation and cache budgets alone unless new evidence directly implicates them.

## 1. Show the match and maintain the caret in oversized rows

Start with [byte session tests](../../LogReader.Tests/ByteFileSessionTests.cs), [WPF input tests](../../LogReader.Tests/LogViewportViewTests.cs) and [window reader tests](../../LogReader.Core.Tests/ByteWindowReaderTests.cs). Reproduce each case independently. For any case already handled correctly, record the evidence and skip speculative edits.

- [x] **Search destination.** Put one unique match near the beginning, middle or end of a 3 MiB row, with normal rows on both sides. Exercise the actual result command with and without an active filter. Assert that the displayed fragment contains the match and that copying the selection returns the complete row exactly once. Include a match crossing a page boundary, UTF-8 multibyte characters and UTF-16 surrogate pairs before the match.
- [x] **Position conversion.** Trace [original match coordinates](../../LogReader.App/ViewModels/SearchHitViewModel.cs) through [navigation and verification](../../LogReader.App/Services/LogViewportService.ByteNavigation.cs). Translate the original decoded character position using the effective encoding. Account for preambles, clipping and code-unit boundaries. Reuse the existing explicit full-row verification where practical. Preserve rejection of changed text, replacement and superseded reads.
- [x] **Keyboard movement.** Select the first and an interior fragment. Exercise repeated Up, Down and Shift movement across both ends, including a one-row viewport. [Caret lookup](../../LogReader.App/ViewModels/LogTabViewModel.ByteSelection.cs) currently compares the fragment's previous offset with the complete row start. Distinguish the owning row from the visible interval. Verify progress, reversal, adjacent-row access, range extension and full-row copy without duplicates. Keep hidden rows out of filtered navigation.
- [x] Share row identity checks among hit navigation, caret lookup and selection where they express the same rule. Test cancellation, resize and a newer user selection arriving during an outstanding read. A stale operation must never publish a selection.

## 2. Preserve search hits when only the terminator changes

- [x] Capture a disk search hit at EOF, append LF or CRLF to an unterminated row, or complete a trailing CR with LF. Wait for the new snapshot and navigate using the original result. Cover regular and oversized rows, filtered and unfiltered, including a truncated search preview.
- [x] Compare [hit verification](../../LogReader.App/Services/LogViewportService.ByteNavigation.cs) with [exact text reads](../../LogReader.Infrastructure/Services/ByteLogContentReader.cs) and [result copy](../../LogReader.App/ViewModels/SearchPanelViewModel.Copy.cs). Allow verified delimiter completion only when source identity, encoding, row start, content endpoint and complete text still agree. Use current validated bounds for selection and copy. Confirm copy preserves the previous clipboard on failure.
- [x] Reject appended content within the matched row, altered text behind a clipped preview, truncation, replacement and encoding changes. Check that split CRLF creates no phantom row or duplicate monitored hit. Keep strict [byte bounds](../../LogReader.Core/Models/ByteLineBounds.cs) equality for callers that depend on exact extents.

## 3. Simplify filtered selection ranks

- [x] Measure how often [selection projection](../../LogReader.App/Views/LogViewportView.xaml.cs) calls [FindRank](../../LogReader.Core/Models/ByteFilterMap.cs) for a visible selection in a mixed block. Include dense, sparse and inverse filters, disjoint Ctrl selections and Shift extension across a block boundary.
- [x] For visible rows, prefer the applied window's starting rank plus the visible index when the row and map are current. Avoid replacing repeated rank scans with repeated linear list searches. Retain physical-ordinal lookup for arbitrary targets and saved anchors. Choose the smallest change supported by the measurements.
- [x] Verify fragments count as one visible row. Exercise overlapping windows, resize, append, map replacement, clear and restore. Compare selected text and order against an independent expected sequence. Record before/after lookup counts and any measurable UI cost.

## 4. Measure sustained scrolling and revisit UTF-16 over UNC

The [previous comparison](byte-navigation-follow-up.md#release-verification-and-paired-desktop-timings) recorded a paired increase of **9.2 ms (12.8%)** across 12 filtered steps on 64 MiB UTF-16 over UNC. It compared `b5da348` with `a6e0dfb`. Some validation ran concurrently. The [existing filtered workflow](../../LogReader.Tests/UncPerformanceHarness/UiByteWorkflowTiming.cs) alternates between two rows and observes view-model state.

- [x] Keep the original 12-step metric for comparison. Add continuous forward and reverse movement across several membership blocks, a mid-file start, dense inverse and sparse filters, and a controlled append while scrolling. Use distinct row witnesses and assert each expected destination. Capture actual WPF render completion using realized containers and displayed text. Report view-model and rendered timings separately.
- [x] Repeat the UTF-16 case on the final runtime against the original frozen `b5da348` baseline if available. Independently compare this round's frozen starting build with the final build. Label each pair clearly. If historical binaries cannot be verified, leave that comparison open and complete the current pair.
- [x] Use [Measure-ByteJumpPairs.ps1](../../LogReader.Tests/UncPerformanceHarness/Measure-ByteJumpPairs.ps1) with `-ByteBaselineHarness`, `-TimingHarness`, `-Manifest`, `-Workflows`, `-Fixture unc:byte-utf16` and a fresh local `-OutputDirectory`. Repeat with `local:byte-utf16`. Keep builds and test suites out of timed runs. Use two rounds of seven alternating pairs in fresh processes for the primary comparison. Keep the desktop unlocked and record cache conditions.
- [x] Prioritize direct UNC and report matched local controls separately. Include 768 KiB, 64 MiB UTF-8 and UTF-16, 1.25 GiB, 3.5 GiB and 4.9 GB fixtures with mixed lengths including roughly 10,000 characters. Report file size, distinct and repeated payload bytes, read calls, sample counts, elapsed medians, scroll p95, absolute and percentage changes. Distinguish prefix reads, full scans and single observations. Application payload counts do not establish SMB wire traffic.
- [x] Investigate repeated slowdowns exceeding both 5 ms and 10% for the same workflow. Weigh absolute impact and correctness before changing behavior. If the signal disappears, document that result. Preserve the previous copy and scroll I/O savings with counting-source tests.

## 5. Simplify navigation requests and finish verification

- [x] Review [NavigateBytesAsync](../../LogReader.App/Services/LogViewportService.ByteNavigation.cs) and its callbacks, flags and captured request state. Make refresh, boundary, fractional seek, relative movement, ordinal and hit requests easier to distinguish where this removes invalid combinations or duplication. Keep one publication guard for cancellation, version, session, snapshot, filter map and follow state. Retain the current shape if a replacement adds complexity.
- [x] Repeat manual jump versus deferred refresh, follow cancellation, thumb supersession, filtered reopen, pending restore readiness, rotation, shared sessions, idle polling and shutdown coverage. Verify zero automatic dense index work. Recheck the affected step 4 comparisons after the last runtime edit.
- [x] Run the validation below. Record service-safe and interactive results separately, remaining evidence gaps and the final runtime revision. Update [developer guidance](../DeveloperGuide.md) only for verified behavior changes.

## Validation and handoff

Build the affected target before focused tests for each runtime, test or harness change. Await builds, use deterministic readiness signals and run async WPF setup, assertions and cleanup inside `WpfTestHost`. Release gates in `finally`, bound waits and drain owned work. Repeat focused concurrency cases at least three times. Run these broader commands sequentially from the repository root.

```powershell
dotnet build LogReader/LogReader.sln -c Release -m:1
dotnet test LogReader/LogReader.sln -c Release --no-build --no-restore -m:1 --filter "Category!=InteractiveDesktop"
& ./.github/scripts/Invoke-InteractiveDesktopTests.ps1 -Configuration Release
dotnet build LogReader/LogReader.Tests/UncPerformanceHarness/UncUiPerformanceHarness.csproj -c Release -m:1
```

Report the service lane's desktop exclusion explicitly. Require an unlocked desktop, nonzero execution and no skipped interactive cases. Record failures and retries accurately. Continue independent work when a lane or fixture is unavailable and leave its checkbox open.

## Execution record

Update the checkboxes and append concise entries after each coherent change. Include step, commit subject or revision, reproduction, outcome, test counts, performance evidence, risks and next action. Resume at the first unfinished item.

### Starting snapshot

- Started on `codex/byte-offset-navigation` at `15414cd958ffe22220cce351b3d96081535e976e`. The working tree already contained an edit to `AGENTS.md` and an untracked P1/P2 plan. The completed plans were left intact.
- Built the Release harness and its app dependency with SDK 10.0.404 and froze both outputs under ignored `artifacts/byte-final-stabilization`. Application SHA-256 `16A8EFC5F5AAE9EAF94C182157355809DB75073E385E718488E009812F613547`. Original harness SHA-256 `1DF5D662BE53E33161BA9CD33E8FE1790EA2F8948493CBEE63F66FAA3A07D1A9`. The verified historical app hash matches the recorded `b5da348` hash.
- All six local fixtures matched their private manifest SHA-256 values before use. The sandbox required a separate Windows session process for direct UNC access. The manifest itself and the frozen metadata remain ignored.

### Steps 1 and 2 — Position oversized search hits and preserve delimiter completions

- The focused reproductions on the frozen starting runtime passed 5 and failed 10 of 15 cases. Both near-start matches worked. Four deeper UTF-8 or UTF-16 matches were outside the displayed fragment, two keyboard cases failed at first or interior fragments, and four delimiter-only cases failed. Both appended-content cases were already rejected.
- Match navigation verifies the whole captured row, translates the original UTF-16 character coordinates using the effective file encoding, and publishes a bounded fragment containing the match. The UTF-8 replacement-character case measures original bytes when re-encoding would change the offset. Selection uses the verified current extent. Keyboard continuation tracks the owning row separately from the visible interval and keeps one copy range.
- Ordinary row verification accepts a matching content endpoint and valid current delimiter. Oversized navigation and truncated-result copy verify the delimiter at the captured content endpoint and the whole text witness. Strict bounds equality and copy of complete captured search results retain their established behavior.
- The Release solution built and all 19 focused tests passed, including malformed UTF-8 byte coordinates, late selection and resize while a hit read is pending, replaced files and changed text behind a preview. The split-CRLF monitoring and filtered selection matrix still need dedicated verification.
- The live S: mapping agrees with the persistent mapping. The manifest's UNC folder is a descendant of its Test directory. All six direct UNC fixture hashes matched in the actual Windows session. Reads were made against the original fixtures and append tests used owned temporary files.

### Step 3 — Use applied display ranks for filtered selection

- Each filtered display row carries its applied rank from the window, including a single rank for an oversized fragment. Selection validates the active map, snapshot, and row at the derived visible index. Explicit ordinal targets and saved anchors still use physical membership lookup.
- Dense, inverse, and sparse cases used disjoint Ctrl selections with Shift extension across a membership block. Copy stayed in source order through an overlapping scroll and resize. Append, filter clear and restore invalidated old ranks correctly. Live split-CRLF monitoring produced physical rows 1, 2 and 3 with no empty or duplicate result.
- The first wider focused run passed 51 of 52 desktop cases and all 14 Core cases. One append test started navigation when the new file size was published and the viewport was still refreshing. The test now awaits the new viewport. The rebuilt desktop group passed 52 of 52. Timing and projection counts follow with the sustained harness.

### Step 5 — Capture byte navigation state before reading

- Refresh bundles its anchor, offset, and tail error policy. Readers receive the captured session, snapshot, row count and previous offset. Refresh publication checks captured follow state alongside request version, cancellation, session, snapshot and filter map. A verified lone fragment stays in place when capacity changes.
- Added changed-row-start, truncation and encoding rejections for a captured clipped hit. Navigation failed and result copy preserved the previous clipboard in all three cases. Existing replacement and changed-preview regressions still passed. The resized search window retained both the match and whole-row selection.
- Release solution build succeeded. Focused byte navigation, copy, tailing and window reads passed 58 desktop and 14 Core cases. Three runs of the 19 concurrency cases passed. Coverage includes deferred visibility, follow cancellation, issued and queued thumb reads, filtered reopen, pending restore, shared sessions, rotation, polling and shutdown. The byte session fixtures assert zero automatic index builds or indexed reads.
- The first service-safe run in the sandbox passed all 1,232 Core cases and 1,706 of 1,758 desktop-assembly cases. The native Windows rerun passed all 1,758 desktop-assembly and 1,232 Core cases with `InteractiveDesktop` explicitly excluded. The separate unlocked interactive lane passed all 21 cases with none skipped. The solution and Release timing harness builds succeeded. NuGet vulnerability-feed queries produced NU1900 warnings in the restricted network environment.

### Step 4 — Measure sustained filtered scrolling on the desktop

- The timing harness preserves the original 12-step alternating view-model metric. The sustained scenarios add separate view-model and rendered samples, realized WPF row witnesses, forward and reverse sweeps, dense inverse and sparse membership, and disjoint and extended selection projection. The append scenario writes only to an owned copy and observes the refreshed filtered result mid-sweep.
- The smoke run passed for the starting app on direct UNC and for the final app with a controlled local append. Each checked 48 dense mid-file steps, 152 dense long-row steps and 48 sparse steps. The sparse sweep crossed nine membership block boundaries in each direction. The dense long-row sweep crossed one.
- Froze the final runtime from `7b0e78df97961ec0c6a080e3b94152f669516e26`, app SHA-256 `4419844731B730DEC02FF958AB18EBCC781FDCFF256C6E635EF3205B00545BEC`. All three frozen runtime directories use timing harness SHA-256 `617D4EB76D7697BF1415B47EC86F76EB59EF0BD5FF724CE2840F23450834240C`. The starting and historical app and dependency DLLs are preserved. Benchmarks run after the final runtime build and validation.

#### 64 MiB UTF-16 paired comparisons

The historical comparison uses the verified frozen `b5da348` binary. The current comparison uses this round's frozen `15414cd` build. Each row is two rounds of seven alternating pairs in fresh processes. The fixture hash was verified before and after each round. The desktop stayed unlocked and compiler and test processes were idle. OS and SMB caches were uncontrolled, with fixture verification preceding each round and no application warmup. Deltas are paired medians, so they can differ from the difference between the displayed standalone medians.

| Storage | Baseline | Original 12 filtered steps, median ms | Paired delta | Round deltas | Rendered jump paired delta | Unfiltered scroll p95 paired delta |
|---|---|---:|---:|---:|---:|---:|
| Direct UNC | Current | 70.26 → 87.96 | +10.00 ms (+12.8%) | +15.4, +3.2 ms | −0.65 ms (−0.3%) | −0.63 ms (−5.7%) |
| Direct UNC | Historical | 79.54 → 89.24 | +4.73 ms (+5.4%) | +4.6, +4.9 ms | −5.24 ms (−2.1%) | +0.38 ms (+3.8%) |
| Local | Current | 52.84 → 25.92 | −2.00 ms (−7.0%) | −27.1, −0.5 ms | −0.49 ms (−0.2%) | −0.11 ms (−1.3%) |
| Local | Historical | 58.22 → 62.46 | +5.32 ms (+9.3%) | +33.0, +1.9 ms | +2.20 ms (+0.9%) | +0.20 ms (+2.4%) |

- The 67,108,864-byte fixture includes a two-byte preamble. Opening and jumping fetched 196,606 distinct bytes with zero repeated bytes in three calls. The no-hit search scanned 67,108,862 distinct bytes in 68 calls. Sparse and inverse filtering scanned the same distinct extent with 20,004 and 65,536 additional repeated bytes in 70 and 69 calls. These counts were the same across the matched local and UNC runs.
- Both current builds read 65,536 distinct bytes in one call across the 12 filtered steps. The historical baseline made 12 calls for the same distinct bytes plus 720,896 repeated bytes. Filtered copy read 65,536 distinct and 516 repeated bytes in five calls for all pairs. Copy changed by −0.14 ms on UNC and −0.26 ms locally versus the current baseline.
- For the first current UNC comparison, the paired median was −2.5 ms when the starting app ran first and +15.9 ms when the final app ran first. The per-round threshold was exceeded only in the first round. The historical pair did not reproduce the earlier +9.2 ms (+12.8%) result. A separate current UNC repeat follows.

#### Sustained scroll and selection projection

Three fresh-process pairs per storage compared `15414cd` with `7b0e78d`. Each value below pools forward and reverse steps on the 64 MiB UTF-16 fixture. The p95 delta gives absolute and percentage changes. The cold and warm mix can vary between individual runs.

| Storage | Filter and start | Steps per build | View-model median ms | View-model p95 ms (delta) | Rendered median ms | Rendered p95 ms (delta) |
|---|---|---:|---:|---:|---:|---:|
| Direct UNC | Dense inverse, mid-file | 144 | 5.84 → 5.70 | 8.38 → 8.72 (+0.33, +4.0%) | 6.85 → 6.37 | 8.74 → 10.08 (+1.34, +15.3%) |
| Direct UNC | Dense inverse, long rows | 456 | 8.09 → 6.83 | 15.19 → 15.36 (+0.17, +1.1%) | 10.02 → 10.81 | 15.48 → 16.39 (+0.90, +5.8%) |
| Direct UNC | Sparse, mid-file | 144 | 6.45 → 6.01 | 8.83 → 9.21 (+0.38, +4.3%) | 8.04 → 8.16 | 11.52 → 11.14 (−0.38, −3.3%) |
| Local | Dense inverse, mid-file | 144 | 2.99 → 3.09 | 3.70 → 3.80 (+0.11, +2.8%) | 3.15 → 3.17 | 4.00 → 4.20 (+0.20, +5.0%) |
| Local | Dense inverse, long rows | 456 | 5.01 → 5.45 | 11.15 → 11.87 (+0.72, +6.5%) | 7.00 → 6.86 | 13.20 → 13.64 (+0.44, +3.3%) |
| Local | Sparse, mid-file | 144 | 2.96 → 3.03 | 4.23 → 4.07 (−0.15, −3.6%) | 3.44 → 3.13 | 4.60 → 4.25 (−0.35, −7.7%) |

- Payload per sweep matched the current baseline on both storage types. Mid-file dense fetched 327,680 distinct bytes in five calls forward and zero payload in reverse. Dense long rows fetched 2,084,198 bytes in 32 calls forward and 1,043,990 bytes in 16 calls in reverse. Sparse sweeps fetched 12,290 bytes in 48 calls. These intervals had no repeated payload bytes.
- WPF realized the expected selection for all plain, Ctrl and Ctrl+Shift actions. The original projection makes one rank lookup per previously selected numbered item and per visible numbered item with a current selection. Counts derived from those actual WPF collections were 102 for the three mid-file actions and 93 for the three long-row actions, versus zero with applied ranks. The separate dense-inclusive, inverse and sparse copy tests covered selection order across a block boundary and window lifecycle changes.
- The three sparse selection actions took a median of 21.37 → 3.26 ms on UNC (−18.12 ms, −84.8%) and 11.13 → 3.23 ms locally (−7.90 ms, −71.0%). These timings include dispatcher completion. Dense selection took 19.30 → 12.53 ms at the UNC midpoint and 2.92 → 3.67 ms on UNC long rows. The local dense observations were 4.00 → 3.95 ms and 3.34 → 3.25 ms.
- In one matched local observation the controlled append refreshed the rendered mid-file row and the filter extent in 327.5 → 366.0 ms (+38.6 ms, +11.8%). Both read 887,898 distinct bytes in 10 calls during the append interval. The append-to-render clock includes polling. Each run deleted its disposable copy.

#### Other fixture sizes

One fresh-process observation per runtime and storage compared the current starting and final builds. These fixtures include short and medium rows, rows around 2,000 characters and 10,000-character rows. Times are in milliseconds with absolute and percentage changes. The opening and rendered-jump clock starts before opening the file. The full scan and scroll clocks measure their own workflows. All rendered row witnesses agreed. These one-off observations include cache order effects.

| Storage | Fixture bytes | Cumulative rendered jump | Full no-hit search | Scroll p95 |
|---|---:|---:|---:|---:|
| Direct UNC | 786,432 | 255.0 → 270.7 (+15.7, +6.2%) | 57.0 → 45.4 (−11.5, −20.3%) | 11.5 → 12.6 (+1.1, +9.5%) |
| Direct UNC | 67,108,864 UTF-8 | 255.2 → 270.8 (+15.5, +6.1%) | 747.8 → 98.3 (−649.5, −86.9%) | 11.4 → 11.8 (+0.5, +4.0%) |
| Direct UNC | 1,342,177,280 | 328.8 → 369.7 (+40.9, +12.5%) | 13,709.5 → 744.3 (−12,965.3, −94.6%) | 15.2 → 14.2 (−0.9, −6.1%) |
| Direct UNC | 3,758,096,384 | 257.4 → 280.3 (+22.9, +8.9%) | 36,786.6 → 1,418.7 (−35,367.9, −96.1%) | 12.0 → 11.7 (−0.3, −2.4%) |
| Direct UNC | 4,900,000,000 | 267.0 → 319.8 (+52.8, +19.8%) | 48,126.6 → 1,945.9 (−46,180.7, −96.0%) | 11.9 → 12.8 (+1.0, +8.4%) |
| Local | 786,432 | 248.2 → 311.5 (+63.3, +25.5%) | 40.7 → 39.4 (−1.3, −3.1%) | 7.3 → 7.2 (−0.04, −0.6%) |
| Local | 67,108,864 UTF-8 | 252.2 → 259.1 (+6.9, +2.7%) | 98.9 → 90.6 (−8.2, −8.3%) | 8.1 → 8.0 (−0.1, −1.7%) |
| Local | 1,342,177,280 | 304.8 → 321.6 (+16.8, +5.5%) | 612.7 → 1,055.8 (+443.1, +72.3%) | 9.6 → 9.2 (−0.5, −4.7%) |
| Local | 3,758,096,384 | 264.8 → 255.3 (−9.5, −3.6%) | 1,532.0 → 1,531.8 (−0.2, 0.0%) | 7.2 → 8.0 (+0.9, +12.5%) |
| Local | 4,900,000,000 | 250.1 → 272.9 (+22.9, +9.1%) | 1,928.4 → 2,024.5 (+96.1, +5.0%) | 7.7 → 8.5 (+0.8, +10.2%) |

| Fixture bytes | Open and jump window bytes | Window calls | Full no-hit search bytes | Full search calls |
|---|---:|---:|---:|---:|
| 786,432 | 131,072 | 2 | 786,432 | 5 |
| 67,108,864 UTF-8 | 196,608 | 3 | 67,108,864 | 68 |
| 1,342,177,280 | 458,752 | 7 | 1,342,177,280 | 1,284 |
| 3,758,096,384 | 196,608 | 3 | 3,758,096,384 | 3,588 |
| 4,900,000,000 | 196,608 | 3 | 4,900,000,000 | 4,677 |

- Both builds and both storage types had the same managed payload counts with zero repeated read bytes for open-through-jump and no-hit search. Sparse filtering added 10,005 repeated bytes and two calls to the full scan. Dense inverse added 65,536 repeated bytes and one call. The 12-step scroll used 65,536 distinct bytes in one call. Filtered copy used 65,536 distinct and 260 repeated bytes in five calls. The current build keeps these byte and call budgets. These are managed application reads. SMB wire traffic was outside the instrumentation.

#### Timing confirmation and final verification

- The extra current-build UNC comparison repeated the same 64 MiB UTF-16 original workflow in two seven-pair rounds. The 12-step median changed from 93.48 to 94.54 ms, with a paired +1.01 ms (+1.1%). Round deltas were +1.8 ms (+2.0%) and −7.3 ms (−6.6%). The earlier current-build increase did not persist. The confirmation rendered-jump delta was +5.63 ms (+2.2%), with rounds of +30.2 and −7.5 ms. The repeat and sustained timings did not show a consistent slowdown exceeding both thresholds.
- The largest one-observation rendered-jump increases were investigated with five fresh-process alternating pairs on each affected fixture. The 1.25 GiB and 4.9 GB direct UNC paired deltas were −5.0 ms (−1.5%) and +1.5 ms (+0.6%). The 768 KiB local delta was +2.0 ms (+0.8%). From first rendered content to the jump, the paired changes were +1.4, +1.3 and approximately 0 ms respectively. The single larger jump differences did not persist. The full-scan observations kept identical byte extents and calls, with cold and warm UNC cache effects visible in the absolute times.
- Verified 206 reports against the frozen application, Core, Infrastructure and harness SHA-256 values, the manifest hash and each fixture label's size and hash. Paired rendered witnesses matched. Final runtime sources and version still match `7b0e78d`. All six local and all six UNC fixtures retained their recorded size and write time, and no disposable append copies remained. Raw timing reports, test reports and fixture details are ignored. No runtime tuning was warranted by the repeats.
- Remaining measurement limits are the uncontrolled OS and SMB caches, the single full-scan observation per side for the larger fixtures, and one local controlled append per build. All planned validation lanes and fixture sizes completed.
