# Responsive scrolling and faster indexing

Proposed 15 December 2026. Implementation is in local commits. Physical desktop timing remains open.

## Implementation notes

The initial benchmark extensions are in `9ae22a1`. The viewport comparison builds are `7fe805e` and the manual-scroll refinement `c175ec4`. They preserve overlapping rows, coalesce selection and width updates, and allow closely spaced navigation requests to start sooner. The first two long-line presenter variants added significant delay to some UTF-16 transitions. Replacing a row in each stable position also made several full jumps more expensive. The viewport comparison builds used the original renderer and a collection reset for full jumps. Diagnostic builds and raw timings are in the local `artifacts/scrolling-indexing-implementation` directory.

The current scrolling experience is acceptable. A small measured slowdown can be considered when the indexing gain is substantial. The original limits still flag individual scenarios for review. Acceptance considers the magnitude and repeatability of the change against both the current build and the improved viewport.

### Isolated component comparisons

Each comparison used two sessions of seven pairs. The ranges below are the paired median elapsed-time savings across the mixed and long cases in both sessions. All offset digests, extents and line counts matched.

| Change | Workload | Savings |
| --- | --- | ---: |
| UTF-8 and ANSI scanner | UTF-8 | 28–55% |
| UTF-8 and ANSI scanner | ANSI | 44–60% |
| UTF-16 scanner | LE and BE | 37–51% |
| Adaptive local reads | UTF-8 through the dashboard scheduler | 21–32% |

The byte-only build's scalar UTF-16 control exceeded the elapsed-time guardrail in the first session. The UTF-16-only build's ANSI long-line control also crossed it in the first session. Both sets of control cases cleared the guardrail in the second session. With adaptive reads, the 24 suspended builds took 7–8% longer by paired median and stayed within the guardrail. These runs used real local files and uncontrolled filesystem caches.

Each scanner passed 92 focused correctness tests on its own. The adaptive-only build passed 93 Core tests and 90 scheduler and viewport tests.

Seven component pairs with both scanners enabled saved 43–57% on UTF-8 mixed and long files, 51–58% on ANSI, and 36–52% on UTF-16. This comparison used 64 KiB reads. An independent scheduler comparison measured the effect of larger local reads. The combined build passed 93 focused index tests.

### Desktop measurement conditions

The PC was in active use during the desktop comparisons. In one UNC diagnostic, two runs with identical viewport binaries both performed 512 reads. Those reads took 5,273 ms in one run and 58 ms in the other. The return to the dump region took 136 and 183 ms respectively. The local-read candidate also issued 512 UNC reads in that comparison. These controls show why a large timing gap alone is insufficient to attribute a regression to the read policy.

The desktop candidates used the same viewport runtime before they were combined. The byte scanner reduced the paired median time for the 3.5 GiB local load by 44%. Adaptive local reads saved 13% in the same comparison. A dispatcher-settlement measurement can include substantial long-row formatting work. Standalone UTF-16 indexing showed clear component gains. Its two desktop comparisons flagged some jumps into long rows, and the 16 MiB dashboard workload was too variable to establish a total-load improvement.

The off-screen profile can read the staged UNC fixtures before recording the desktop samples. Set `LOGREADER_BENCH_PRIME_UNC=1` for a warm-cache comparison. The benchmark records this setting in the report. An active desktop can still affect the result. Physical gesture timing requires an idle input desktop.

Set `LOGREADER_BENCH_RENDER_FRAMES=1` to compare single-file navigation through the first WPF rendering callback with the requested leading row. The report also records when the dispatcher settles. Use `ui-scroll-with-indexing` to capture those timings with a second file indexing on the same storage, then check page navigation and horizontal travel. A rendering callback does not measure monitor presentation.

The concurrent profile releases the background scan when the first scroll starts. It rejects a run at `verify-background-index-overlap` if neither scroll overlaps a background indexing turn before its first frame. Check `BackgroundIndexOverlapMilliseconds` for each sample before attributing its timing to concurrent work.

For a comparison across assembly versions, build the harness once against the oldest assembly version in the comparison. For example, to compare the original 2.1.6 renderer with 2.1.7, run this from the repository root.

```powershell
dotnet build LogReader/LogReader.Tests/UncPerformanceHarness/UncUiPerformanceHarness.csproj -c Release -m:1 --artifacts-path artifacts/scroll-comparison -p:AssemblyVersion=2.1.6.0
```

Copy `artifacts/scroll-comparison/bin/UncUiPerformanceHarness/release` to a separate directory for each variant. Replace `WeezTail.dll`, `LogReader.Core.dll` and `LogReader.Infrastructure.dll` in each copy with the corresponding preserved runtime files. Check that the reports show identical `LogReader.Tests` hashes. The harness detects the long-line control at runtime and checks the visible text block on older builds.

### Combined comparison

Seven balanced rounds compared the original runtime, the first viewport comparison build and the combined candidate. All three used the same off-screen harness and verified the same indexed and displayed results. The table uses the separate process medians from the original and combined builds.

| Scenario | Original | Combined |
| --- | ---: | ---: |
| 3.5 GiB local mixed file load | 5.02 s | 1.81 s |
| Local batch load | 1.39 s | 0.74 s |
| Local single file, dense three-line moves | 92 ms | 18 ms |
| UNC single file, dense three-line moves | 208 ms | 22 ms |
| UNC single file, return from dense to mixed rows | 24 ms | 34 ms |

The first local jump into dumps added 19–21 ms by paired median. Some UTF-16 jumps into dumps and some UNC contention loads also exceeded the regression limits. These measurements end at dispatcher settlement. The separate frame comparison checks how much of the delay occurred before WPF rendered the requested row.

### Accepted renderer and tradeoff

The last revision keeps a single row template. The panel creates a text presenter only for eligible left-to-right Consolas rows with safe segment boundaries. It measures the full horizontal extent and draws the segments near the visible range. The model retains the full source text. Other rows use the native text block.

Three balanced first-frame comparisons tested that revision with all three indexing optimizations. The values below are separate process medians. Warm UNC fixtures, active desktop use and the small sample limit conclusions about tails.

| Scenario | Original | Final candidate |
| --- | ---: | ---: |
| 3.5 GiB local mixed file load | 5.23 s | 1.99 s |
| Local dense three-line move, first frame | 84 ms | 11 ms |
| UNC dense three-line move, first frame | 191 ms | 12 ms |
| UNC jump back into dumps, first frame | 129 ms | 84 ms |
| UNC return to mixed rows, first frame | 21 ms | 27 ms |

Some first short jumps or returns to mixed rows were 5–14 ms slower by paired median. The larger local indexing gain and faster dense movement justify that measured tradeoff. The two scanners also retained their isolated component gains. Adaptive reads apply to eligible fixed local drives.

The first-frame comparison did not requalify UNC dashboard contention. Identical-runtime controls showed large I/O timing swings, and the physical-input lane requires an idle desktop. The off-screen runs check routed viewport behavior and WPF rendering without taking focus.

The final Release solution built with zero warnings and errors. All 2,783 headless tests passed. The renderer is in `72c3039`, the scanners are in `4a84ce3`, and the adaptive local reads are in `a8a336a`. The headless run excluded the interactive desktop category while the PC was in use.

The final binaries also passed the off-screen scrolling, concurrent indexing, page navigation, horizontal travel and scheduler smoke profiles. The final UNC contention diagnostic took 927 ms on the accepted build and 2,690 ms on the original build. The read portions differed by nearly 1.9 seconds, so this is a smoke result. It does not resolve the variability of the UNC contention comparisons.

Keep the accepted 65,536-offset initial index batch from `01564bb` and the 8,192-offset tail batch. Start with the runtime and test coverage at `ad77bfd`. Improve the viewport first, then qualify each indexing change against that faster viewport. A user who gets smoother scrolling should keep it when the faster indexers arrive.

## Why this order

The original scroll timer starts after indexing finishes. In one local batch comparison the first long jump went from 114 to 137 ms. Indexed reads took under 1 ms in both builds. WPF render-priority work accounted for 103 and 120 ms respectively. Dispatcher waiting and GC also varied. These intervals overlap and the experiment did not establish that the scanner caused the slowdown.

Drawing only visible long-line segments, retaining overlapping rows and changing the scroll interval together cut repeated three-line moves through dense local UTF-8 rows from 250 to 26 ms in a prototype. **Returning to mixed rows remains the blocker.** With the delay before reading below 0.2 ms, local UTF-16 LE still went from 28 to 41 ms and BE from 28 to 43 ms. Investigate row regeneration and template changes before tuning delays. These observations came from programmatic WPF requests and dispatcher flushes. They give no guarantee about actual wheel or thumb input.

The local investigation is in `artifacts/scroll-investigation/Findings.md`. The candidate snapshots in `artifacts/index-scan-acceptance` are references only. Recheck each change against current source. The plan can run without those scratch builds.

## 1. Establish the comparison before changing the viewport

- [x] Freeze an unmodified Release runtime as **B**. Extend [LargeLogMeasurements](../../LogReader.Tests/UncPerformanceHarness/LargeLogMeasurements.cs) with an opt-in scrolling profile. Preserve the existing `ui-index-sample`, `ui-utf16-sample` and `ui-large-sample` recipes for comparison with earlier runs.
- [ ] Time the first short jump, first jump into dumps, ten forward and five reverse three-line steps, return to mixed rows, repeated mixed steps and re-entry into dumps. Separate first-use and warmed observations. Add alternating short and long rows with unique text so swapping stale rows or caching identical strings cannot pass.
- [ ] Record request, read start/end, UI apply, first WPF rendering callback with the requested rows and dispatcher settlement separately. In diagnostic runs count collection notifications, container and template changes, queued callbacks, allocations, GC pauses, read calls and bytes. Leave intrusive probes out of acceptance timings. A rendering callback is a proxy for display latency.
- [ ] Extend [ScrollGestureMeasurements](../../LogReader.Tests/UncPerformanceHarness/ScrollGestureMeasurements.cs) beyond its UNC-only dense destination. Exercise spaced and rapid wheel input, reversals, thumb drag and release, Page Up/Down and horizontal travel on both storage types. Use an unobstructed interactive desktop. Record injected and routed events separately, allow OS coalescing for bursts and require the exact destination for routed input. Fail missing spaced events or a stuck drag.
- [ ] Run both after load and while other tabs index, publish previews or tail. Check visible line numbers, text, selection, realized data contexts and the final requested position. Keep raw reports local and use only existing verified read-only UNC fixtures within the [approved scope](unc-performance/README.md#scope-and-limits). Use local fixtures or test doubles for mutations and failures.

## 2. Preserve rows on small moves

- [x] Carry the signed display shift in [LogViewportService](../../LogReader.App/Services/LogViewportService.cs) for moves of one to eight rows. Use immutable worker snapshots. Resolve live row objects on the UI thread after request-version checks for manual scrolling.
- [x] In [LogTabViewModel](../../LogReader.App/ViewModels/LogTabViewModel.cs) preserve matching objects and remove and insert only entering and leaving rows inside the existing mutation guard. Verify the overlap against line identity, text and colors, including noncontiguous filtered lines. Discard stale requests. Use full replacement for incompatible results and ordinary viewport loads.
- [x] In [LogViewportView](../../LogReader.App/Views/LogViewportView.xaml.cs) coalesce selection projection and width measurement by active tab and list. Preserve realization and navigation retries triggered by resets. Invalidate pending callbacks on tab changes and unload.
- [x] Test both directions at 1, 3, 8 and 9 rows, filtered movement, persistent selection and reversal during an in-flight read. A three-row shift over 33 compatible rows retains 30 identities, reads only the incoming rows and issues no reset. The desktop profiles also verify WPF realization.

## 3. Fix full jumps and long rows

- [x] Compare equal-sized jumps with the stock template and with item replacement in stable positions. Keep the reset after the replacement experiment increased jump times.
- [x] Keep short rows on their native text path. Use the same row layout for long unwrapped rows and add the segmented presenter only to eligible rows. Compare jumps in both directions, including a jump immediately after a small step.
- [ ] Use WPF text formatting to preserve the entire horizontal extent and draw only the visible range plus a small margin. Use the prototype's roughly 1,024-code-unit chunks as a measurement starting point. Respect shaping, grapheme boundaries, tab stops and bidirectional context. Fall back to a complete context-aware layout when safe segmentation cannot be guaranteed. Never truncate the model, copy, search or accessible text.
- [ ] Bound retained drawings by visible rows and a measured memory budget. Dispose formatting resources, detach scroll listeners on recycle/unload and invalidate affected layout or paint on content, DPI, font, theme, selection, color and viewport changes. Preserve row count, line-number alignment and the existing horizontal width retention rules.
- [ ] Verify the actual drawn prefix, segment boundaries and far-right suffix against a complete reference. The baseline drew only 9,600 of 10,000 UTF-16 units on the dump fixture despite a matching model hash. Check the final property, distinct long rows, emoji, combining marks, tabs, RTL, fallback fonts, scaled DPI, resizing and repeated recycling. Require bounded memory after traversing many unique rows.

## 4. Decide whether a faster cadence helps

- [ ] With rendering fixed, compare the original 33 ms interval against 16 ms for small moves only. Separately test starting the first large jump after small moves immediately while retaining the large-jump throttle. Use monotonic elapsed time, one active drain and the latest target. Recheck queued work after delays and cancellation.
- [ ] Test rapid reversals, supersession during a slow read, auto-scroll changes, tab switching and shutdown with deterministic gates. Track outstanding work, bytes and calls per gesture, preview latency and final position under contention. Preserve scheduler admission and cancellation limits. Keep 33 ms if native gestures show no repeatable benefit or the faster policy overloads UNC.
- [ ] Freeze the best passing viewport as **V** with original scanners and read policy. Require faster repeated dense movement and long jumps in both sessions and all protected checks against B. A failed optional experiment does not block a simpler passing viewport.

## 5. Restore indexing gains independently

Build three candidates directly from V. Keep the other two optimizations disabled by construction. Reuse [newline boundary tests](../../LogReader.Core.Tests/LineIndexEncodingTests.cs) and the Core `index-batches` harness. Prior savings are component observations on local mixed and long files, with no promise of equivalent network gains.

| Candidate | Change and scope | Independent verification | Prior savings |
| --- | --- | --- | --- |
| UTF-8 and ANSI | In [ChunkedLogReaderService](../../LogReader.Infrastructure/Services/ChunkedLogReaderService.cs), use span searches for CR/LF after resolving pending CR. Local and UNC, including tail scans. | Compare scalar and accelerated offsets for UTF-8 and ANSI. Time each encoding separately, including high-bit ANSI data. | 44–57% on UTF-8 |
| UTF-16 | Search aligned 16-bit units with correct byte order after resolving a split unit. Local and UNC. Leave byte scanning unchanged. | Test LE and BE independently with odd reads, misleading delimiter bytes, split CRLF and incomplete final units. Run both desktop encodings. | 49–59% |
| Adaptive local reads | Use [DashboardLoadScheduler](../../LogReader.App/Services/DashboardLoadScheduler.cs), FileSession and the [interactive reader](../../LogReader.Infrastructure/Services/ChunkedLogReaderService.Interactive.cs). Allow pooled reads up to 1 MiB only for an uncontended fixed local root with no pending work. | Compare against 64 KiB through the real scheduler. Restore the scheduled benchmark as test tooling. Verify contention, near-EOF reads, cancellation, suspension, pool return and cleanup. | 28–30% |

Classify local drives once per job off the UI thread. Keep mapped, unknown and non-fixed drives on the conservative path. Preserve the existing UNC policy and 4 MiB turn budget. Recheck eligibility each block and avoid a large rental when the remaining snapshot or turn fits 64 KiB. Do not add read-ahead. Test 24 suspended builds with four workers.

For both scanners cover empty input, BOM boundaries, lone CR, LF, CRLF across reads and turns, dense delimiters, unterminated lines, append, cancellation and resume. Compare exact offsets, line counts, extents and indexed text across standard, interactive and tail paths.

## Decision rules and delivery

1. Screen each viewport change against its preceding build and B. Run formal comparisons for V against B, each index candidate against V, then the combined passing set against **both V and B**. If the combination fails, isolate interactions by adding one passing change at a time. Document any small scrolling tradeoff and the corresponding indexing gain.
2. Use two sessions of seven alternating pairs in fresh Release processes with matched fixtures, harness, warmup, scenario order, DPI and window size. Avoid concurrent builds or tests. Record binary and fixture hashes and cache conditions. Compare local and UNC separately, including the 3.5 GiB local and 512 MiB UNC mixed cases, batches, contended previews and 16 MiB LE/BE fixtures. Summarize repeated steps within each process before comparing pairs.
3. Use the existing regression limits per scenario and session. A median increase exceeding **both 10% and 5 ms** flags a regression, with **16 ms** replacing 5 ms for preview and first content. Protect short and mixed movement, both transitions, long jumps, load and preview independently. Apply the same proposed 10% and 5 ms check to native input-to-render, text-update gaps and release-to-final-rows medians. Report p95 and stalls separately across repeated gestures. Investigate repeatable tail regressions and record the paired time difference for any accepted tradeoff.
4. Proposed indexing target is at least **15% paired median time saved** on the intended local mixed and long component cases in each session. Report desktop gains separately. Protect short and delimiter-dense inputs, suspended builds and unaffected storage types. Repeat an inconclusive comparison once as two complete sessions, retain all results and hold any unresolved candidate.
5. Incorrect text, stale rows, lost selection, undrained work, leaks or mismatched digests block acceptance. For async UI tests use `WpfTestHost` through setup and cleanup. Repeat focused concurrency tests. Build and test the affected projects first, then run the following from the repository root in sequence.

```powershell
dotnet build LogReader/LogReader.sln -c Release -m:1
dotnet test LogReader/LogReader.sln -c Release --no-build --no-restore -m:1 --filter "Category!=InteractiveDesktop"
& ./.github/scripts/Invoke-InteractiveDesktopTests.ps1 -Configuration Release
```

Record the separate desktop run and native performance results. Missing desktop or UNC coverage remains open. Commit the harness, each accepted change with tests and the final comparison record in coherent local steps. Keep diagnostic experiments out of production.
