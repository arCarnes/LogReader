# Byte navigation follow-up and UNC verification

**Status** — Complete. The four navigation and readiness defects were reproduced and fixed. The Release service-safe and unlocked interactive desktop lanes passed. Implementation and performance evidence appear in the execution record. The [previous cleanup](byte-navigation-cleanup.md) covers the original two-row navigation and filtered reopen cases.

## Before implementation

- [x] Read [AGENTS.md](../../../AGENTS.md), review the execution record below and inspect the current branch, revision and working tree. Preserve unrelated edits. Work from the current checkout.
- [x] Freeze the starting Release app and its matching [UI timing harness](../../LogReader.Tests/UncPerformanceHarness/UncUiPerformanceHarness.csproj) in a separate local artifact directory before runtime edits. Record revisions and hashes. Capture baseline results for filtered scrolling, filtered copy and the storage comparisons in step 5. If new instrumentation is needed, use the same measurement implementation on both builds.
- [x] Check the existing private manifest at `artifacts/byte-baseline-b03/matrix/manifest.private.json`. The user identified `S:\Test` as the network test location. All six UNC entries matched the files there by path, size and write time during preflight. Recheck the mapping in the actual Windows session and verify content hashes before timing. Do not assume the drive is visible to a sandbox or service account.

Preserve bounded reads, generation and encoding checks, cancellation, filter memory limits, clipboard integrity, public constructor behavior, supported indexed APIs and MCP contracts. No automatic dense indexing on open, navigation, failure or recovery.

## 1. Reproduce and fix navigation and readiness defects

Use production byte-mode fixtures in [ByteFileSessionTests](../../LogReader.Tests/ByteFileSessionTests.cs) and [LogViewportViewTests](../../LogReader.Tests/LogViewportViewTests.cs). Write focused regressions first. For each finding, record the observed failure and fix, or the evidence that current behavior is correct.

- [x] **Oversized filtered search hit.** Filter a file containing a matching 2 MiB row followed by a normal match. Navigate through the actual search result command. [Filtered validation](../../LogReader.App/Services/LogViewportService.ByteNavigation.cs) checks complete rows even when the [reader](../../LogReader.Infrastructure/Services/ByteFilteredWindowReader.cs) returns a fragment. Reuse full-row verification for explicit navigation. Confirm selection, full copy, forward movement and rejection after replacement. Never accept clipped text as proof.
- [x] **Reverse paging.** Use ten distinct matching rows of about 600 KiB each, a 50-row capacity and intervening hidden rows. Page Down twice, then Page Up. Expect matches 1, 2, 3, 2. Check wheel and scrollbar movement, inverse filters, resize, variable row lengths and both file boundaries. Calculate preceding coverage within the 1 MiB budget, including when forward and backward windows hold different numbers of rows.
- [x] **Keyboard selection across disjoint windows.** Select a row, move Down and Up with and without Shift, then copy. Test both a one-row viewport and large filtered rows. [MoveByteSelectionAsync](../../LogReader.App/ViewModels/LogTabViewModel.ByteSelection.cs) currently searches for the old caret after scrolling. Verify the new caret and selected text when the previous row disappears. Preserve direction, extension anchor, additive selection and stale-request guards.
- [x] **Search readiness after filter restoration.** Hold a selected tab's restore with an explicit gate while a sibling remains blocked. Check [search controls](../../LogReader.App/ViewModels/SearchPanelViewModel.cs) during restore, after success and after explicitly clearing a canceled restore. Assert property and command notifications as well as getter values, without switching tabs or settling the sibling. If needed, publish the filter-wait transition through [MainViewModel](../../LogReader.App/ViewModels/MainViewModel.Scope.cs). Preserve silent readiness during ordinary scrolling.

Commit confirmed fixes separately with their tests. Repeat the existing bounded-window, compatible reopen, manual jump, follow cancellation and zero-match filter regressions.

## 2. Reduce repeated filtered I/O

- [x] Instrument [filtered copy](../../LogReader.App/ViewModels/LogTabViewModel.ByteSelection.cs) with a counting source. Copy 4,096 visible UTF-8 rows of 256 bytes each including LF, then disjoint ranges, sparse matches and an oversized row. Record actual bytes and reads. The 64-row batches may repeatedly scan the same block prefix. Stream each touched dense block once where practical, preserving ordering, cancellation, selection evidence, capacity errors and final validation before clipboard publication.
- [x] Measure repeated single-row scrolling in both directions through dense inverse and sparse filters. Check [block reads](../../LogReader.Infrastructure/Services/ByteFilteredWindowReader.cs) and overlap reuse. Reuse validated coverage only if the measurements justify it. Bound memory and invalidate on map changes, mutable suffix changes, encoding changes and replacement.
- [x] Measure rapid thumb dragging with a delayed read in flight. Track started, canceled and published reads. If obsolete seeks materially increase work, coalesce pending thumb destinations while preserving exact key and wheel steps, final position, follow guards and responsiveness. Keep the simpler implementation if there is no measurable benefit.

## 3. Simplify navigation state

- [x] Review [NavigateBytesAsync](../../LogReader.App/Services/LogViewportService.ByteNavigation.cs). Separate target resolution, bounded reading, hit verification and guarded publication where this removes duplication. Preserve a single final check of request ownership, session, snapshot, filter map and follow state.
- [x] Trace pending anchors, offsets, filtered ranks and the pre-filter offset through restore, clear, hidden tabs, replacement and encoding changes. Consolidate mutually exclusive state and document precedence. Keep byte offsets, physical ordinals and display ranks distinct. Test superseded reads and resetting stale positions.
- [x] Remove repeated visible-row list copies in keyboard movement. Split large desktop scenarios into focused regressions where useful. Keep one end-to-end dashboard scenario and historical benchmark labels.

## 4. Contain indexed compatibility code

- [x] Trace creation from [desktop composition](../../LogReader.App/Services/AppCompositionBuilder.cs) through the workspace, registry and tab. Distinguish production callers from public indexed constructors, injected readers, compatibility tests and historical harnesses.
- [x] Group indexed-only operations in [FileSession](../../LogReader.App/Services/FileSession.cs), [LogViewportService](../../LogReader.App/Services/LogViewportService.cs), [LogTailCoordinator](../../LogReader.App/Services/LogTailCoordinator.cs) and [LogFilterSession](../../LogReader.App/Services/LogFilterSession.cs) where doing so simplifies callers. Preserve shared scheduling, recovery, ownership and shutdown. Remove proven dead branches only after checking XAML, generated commands and separately built harnesses.
- [x] Record remaining compatibility paths and their callers. Validate byte and indexed behavior independently. Avoid a broad rewrite or a switch-count target.

## 5. Verify behavior and network performance

Build each affected project before focused tests. Run async WPF setup, assertions and cleanup inside `WpfTestHost`. Use thread-safe doubles, explicit signals, bounded waits, gates released in `finally` and drained work before disposal. Repeat concurrency regressions at least three times. Run the broader checks sequentially from the repository root.

```powershell
dotnet build LogReader/LogReader.sln -c Release -m:1
dotnet test LogReader/LogReader.sln -c Release --no-build --no-restore -m:1 --filter "Category!=InteractiveDesktop"
& ./.github/scripts/Invoke-InteractiveDesktopTests.ps1 -Configuration Release
dotnet build LogReader/LogReader.Tests/UncPerformanceHarness/UncUiPerformanceHarness.csproj -c Release -m:1
```

- [x] Report service-safe counts with the desktop exclusion, then real desktop counts separately. A missing desktop or zero executed interactive tests is a failed lane. Verify zero automatic index activity, no historical reads during stable idle polls and full resource cleanup.
- [x] **Direct UNC is the primary network comparison.** Resolve the share behind `S:\Test` with `Get-PSDrive -Name S` and check that the manifest's UNC paths refer to that directory. Use [Measure-ByteJumpPairs.ps1](../../LogReader.Tests/UncPerformanceHarness/Measure-ByteJumpPairs.ps1) with `-ByteBaselineHarness` and `-TimingHarness` pointing to the respective Release harness directories, `-Manifest`, a fresh local `-OutputDirectory` per run and `-Fixture unc:byte-small` or another storage-qualified label. Both builds must use byte navigation. Preserve the indexed comparison mode.
- [x] **Mapped-drive scheduling is a separate experiment.** [AdaptiveParallelismPolicy](../../LogReader.Core/AdaptiveParallelismPolicy.cs) classifies drive-letter roots as local. Compare the same network files through `S:\Test` and direct UNC on the same build. Confirm the paths reaching the scheduler, host/share grouping, concurrency, contention and impact on unrelated local work. Use a private manifest copy or focused diagnostic. Keep mapped results separate from both local disk and direct UNC. Report whether policy changes are warranted. Do not change global path classification solely on a timing difference.
- [x] **Local controls and coverage.** Use matched local and UNC fixtures labeled `byte-small`, `byte-medium`, `byte-utf16`, `byte-over-1gib`, `byte-3.5gib` and `byte-near-5gb`. Cover 768 KiB, 64 MiB in two encodings, 1.25 GiB, 3.5 GiB and 4.9 GB with mixed lengths including roughly 10,000 characters. Measure first content, jump, scroll p95, search, sparse and inverse filters, filtered copy, append-to-render and dashboard contention. Use private disposable copies for mutations. The pairing script's `-Appends` scenario is local-only. Record any missing UNC append coverage explicitly.
- [x] **Evidence.** Follow the [original measurement guidance](byte-offset-navigation.md#performance-matrix). Use alternating paired runs, verify fixture and rendered-row hashes, report file sizes, bytes actually scanned, read counts, elapsed times, absolute differences and percentages. Distinguish single diagnostics from repeated measurements and application reads from wire traffic. Compare this follow-up against its own starting build. Only claim the earlier cleanup's outstanding UNC comparison if the original frozen pair is independently identified and measured.

Keep original fixtures read-only. Keep private paths, manifests, raw logs and reports outside Git. If access is unavailable, record the precise gap and continue independent work. Update [developer guidance](../DeveloperGuide.md) only where verified behavior changes.

## Execution record

Update checkboxes and append a short entry after each coherent change. Record the step, commit subject or revision, observed behavior, test counts, measurements, remaining risks and next action. Keep missing evidence open. Start at the first unfinished item on resume.

### Starting revision and fixture verification

- Started on `codex/byte-offset-navigation` at `b5da34823052120674fc6ecae1f11db5b7a50ab6`. Left the existing edits to `AGENTS.md` and the untracked P1/P2 plan alone.
- Built the Release UI harness and its app dependency, then copied both complete outputs to ignored `artifacts/byte-follow-up-start` before runtime changes. The app hashes agree between the two outputs. App SHA-256 `B7757E02AB95624B7F01BEA564D97AA7F171C3CD89FD6A3E5D5ED7818C12A29F`. Harness SHA-256 `C17FC1EABCA94F5940B54894BB9D124281B80825CE0FC9D76000D36FBEAC58C8`. All 500 output files have a private hash inventory. Build had three NU1900 vulnerability-feed warnings and zero errors.
- The restricted shell could see the six local files. The Windows desktop session could also see the mapping and the direct UNC paths. All six UNC files are in the manifest subdirectory under `S:\Test`. Verified sizes, write times and SHA-256 for the direct UNC, mapped and local copies. No fixtures were modified.

- Step 1, Verify complete oversized filtered search hits. The baseline command left the normal match visible because verification required a complete window row. Shared verification reads the entire hit when the viewport returns a fragment. The command selects the fragment, copies the full row, advances, and rejects the saved hit after an equal-size replacement. Passed in the 17-test focused lane.

- Step 1, Bound reverse filtered paging by preceding coverage. The baseline jumped from match 3 back to match 1. The backward calculation now starts at the current rank and accounts for sparse row lengths and dense block prefixes within 1 MiB. The include and inverse fixtures pass along with boundary, wheel-size steps, thumb seeks, and resize checks in the 17-test focused lane.

- Step 1, Move byte keyboard selection across disjoint windows. The baseline scrolled but left the old caret selected. The adjacent row is selected in the requested direction after a successful scroll, including with Shift in a one-row viewport and large filtered rows. Indexed lookups avoid copying the visible list. Passed in the 17-test focused lane.

- Step 1, Publish search readiness on byte filter restore transitions. Search getters were correct while notifications were absent on both success and cancellation followed by explicit clear. The tab now publishes actual filter-wait transitions and preserves silent readiness during ordinary scrolling. The selected restore is gated and the sibling remains in filter wait. Passed in the 17-test focused lane.

### Filtered I/O and baseline workflows

- The frozen harness ran 12 single workflow observations across six direct UNC and six local fixtures. The instrumentation build added verified filtered viewport copy and 12 inverse-filter scroll steps. Its harness DLL SHA-256 is 151C946B4E04C2BE4E7CCBA13CFF6275AB2B7F36D5C8859E51E4D7B2D779CC37 over the unchanged frozen app. All 12 instrumented observations, two contention controls and the disposable local append control completed. Raw evidence is ignored.
- Step 2, Stream selected filtered rows and reuse validated scroll coverage. Counting-source copy of 4,096 UTF-8 rows (1,048,576 bytes including LF) went from 35,651,584 bytes / 544 reads to 1,048,576 bytes / 16 reads (-97.1% each). Disjoint ranges went from 2,686,976 bytes / 41 reads to 1,048,576 bytes / 16 reads (-61.0%). Sparse copy used 2,048 bytes / 16 reads in both builds. The 2,097,409-byte oversized fixture went from 5,243,394 bytes / 83 reads to 2,097,409 bytes / 34 reads (-60.0% payload, -59.0% calls). One final extent validation remains in the filtered copy reader in addition to the app selection witnesses and clipboard lifecycle validation.
- Twelve counted dense inverse steps (six each way) went from 786,432 bytes / 12 reads to 65,536 bytes / 1 read (-91.7%). Sparse steps went from 12,288 bytes / 96 reads to 3,840 bytes / 30 reads (-68.8%). The cache shares the existing registry and session budgets. Dense filtered pages are keyed by map and source and dropped on source advance. Sparse reuse requires the same applied map and snapshot. Every result still validates its source.
- The Release counting-source and bounded-reader lane passed 20 tests. The service-safe byte navigation lane passed 26. Four concurrency cases passed in each of three Release repeats after step 1. Alternating disk and UNC timing comparisons follow below.

### Navigation state and supersession

- Step 3, Consolidate deferred byte positions and guarded navigation. Follow takes precedence over one deferred position. A compatible saved row outranks a tail-carried rank or offset. Manual navigation clears pending positions on guarded publication. The pre-filter offset is accepted only for its original source and encoding and cleared on replacement or session rebind. Reading, hit verification and guarded publication are separate. Keyboard selection can no longer override a selection changed while a read was pending.
- The step 3 focused Release lane passed 29 tests, including replacement, encoding rebind and asymmetric reverse windows. Five cancellation and readiness regressions passed in each of three repeats. A held source-admission diagnostic issued 32 thumb destinations, canceled 31, then admitted and published one with one payload read. This establishes queued cancellation. The issued-read case was verified separately in the final diagnostic below.

### Indexed compatibility

- Step 4, Group indexed compatibility behind the existing services. Desktop composition passes byte mode to WorkspaceServicesFactory. The workspace creates TabWorkspaceService and a registry with one shared byte-page budget. Tab creation passes that registry into LogTabViewModel, and leases select a FileSession by path and requested encoding. Byte readiness, navigation and polling remain on the byte partials.
- Indexed loading, read leases and previews remain for public MainViewModel and LogTabViewModel constructors, fallback workspace composition, injected readers and registry tests. The indexed viewport, line-set filtering and tail notifications stay reachable through those callers and the historical timing harness. Shared scheduling, version tokens, recovery, shutdown and generated command names remain in place. MCP still constructs HeadlessLogQueryBackend in its own host and calls its existing readers and query services.
- Moved indexed operations into companion partials and kept the shared orchestration in the original service files. No branches or public APIs were removed. The Release focused load, filter, viewport, tail, recovery and registry lane passed 153 tests. Final byte and indexed counts and separate desktop verification follow below.

### Release verification and paired desktop timings

- The Release solution and UI timing harness built successfully. The service-safe solution lane passed 2,964 tests with InteractiveDesktop excluded (1,733 WPF project and 1,231 Core project). Standalone focused lanes passed 32 byte tests, 123 indexed tests, and 518 MCP and headless query tests. The real local polling regression verified three stable polls with zero payload reads, preserved a manual viewport across append, and drained the session registry. Build warnings were limited to NU1900 because NuGet vulnerability data was unavailable.
- The first real desktop lane executed 21 tests with 12 passed and nine failed. The desktop stopped receiving input. The native drag window was obstructed, a launch-window foreground check timed out and subsequent availability checks rejected the desktop. The retry after Windows reported an active input desktop had the same 12/21 result. A third run requested that Windows keep the display awake and also passed 12 of 21. Each run executed 21 tests with none skipped. These attempts left the full interactive lane open until the unlocked rerun below. Standalone render-only workflows ran in a separate session below.
- The paired matrix compared the frozen starting app at b5da348 with the filtered I/O implementation at a6e0dfb. App SHA-256 values were B7757E02AB95624B7F01BEA564D97AA7F171C3CD89FD6A3E5D5ED7818C12A29F and 239071502CF8B00044A2EBD58566908CE512C500B81D2C25075C033DDC3E3E09. Each row below has two sessions of seven alternating pairs in fresh processes. The script checked fixture hashes before and after each session and verified the rendered witness and adjacent rows for every pair. No application warmup was used. OS and SMB caches were uncontrolled. The matrix overlapped some Release validation work.
- Cells show baseline and candidate medians in milliseconds and the median per-pair absolute and relative change in parentheses. Jump is elapsed time from navigation readiness to the rendered destination. The paired reports also retain cumulative open-to-jump times, sample ranges, rendered hashes and process diagnostics. Managed payload I/O excludes metadata and continuity traffic and does not establish SMB wire bytes.

| Storage | Fixture | File bytes | Pairs | First content (ms) | Jump after readiness (ms) |
|---|---|---:|---:|---:|---:|
| unc | byte-small | 786432 | 14 | 227.4 → 229.8 (-1.6, -0.7%) | 56.7 → 56.7 (-0.1, -0.2%) |
| unc | byte-medium | 67108864 | 14 | 199.0 → 198.0 (-4.1, -2.0%) | 51.1 → 50.2 (+0.1, +0.2%) |
| unc | byte-utf16 | 67108864 | 14 | 197.8 → 198.4 (-2.1, -1.1%) | 50.4 → 50.7 (+0.9, +1.7%) |
| unc | byte-over-1gib | 1342177280 | 14 | 221.7 → 222.1 (+2.3, +1.2%) | 110.8 → 108.2 (0.0, 0.0%) |
| unc | byte-3.5gib | 3758096384 | 14 | 207.7 → 207.7 (-0.7, -0.4%) | 49.7 → 49.3 (0.0, 0.0%) |
| unc | byte-near-5gb | 4900000000 | 14 | 208.7 → 210.7 (+1.8, +0.9%) | 49.6 → 49.2 (+0.1, +0.1%) |
| local | byte-small | 786432 | 14 | 225.3 → 222.2 (-0.5, -0.2%) | 58.0 → 56.5 (-0.6, -1.0%) |
| local | byte-medium | 67108864 | 14 | 194.2 → 196.0 (+1.0, +0.5%) | 49.8 → 49.7 (-0.5, -1.0%) |
| local | byte-utf16 | 67108864 | 14 | 196.2 → 195.6 (-0.7, -0.3%) | 50.0 → 49.2 (-1.1, -2.2%) |
| local | byte-over-1gib | 1342177280 | 14 | 209.1 → 207.4 (+0.5, +0.3%) | 105.1 → 104.9 (+2.6, +2.5%) |
| local | byte-3.5gib | 3758096384 | 14 | 221.3 → 219.8 (-2.1, -1.0%) | 60.3 → 59.6 (+2.6, +4.2%) |
| local | byte-near-5gb | 4900000000 | 14 | 193.7 → 189.1 (-4.9, -2.5%) | 48.7 → 49.0 (+1.1, +2.2%) |

| Storage | Fixture | Scroll p95 (ms) | Full search (ms) | Sparse filter (ms) | Inverse filter (ms) | 12 filtered steps (ms) | Viewport copy (ms) |
|---|---|---:|---:|---:|---:|---:|---:|
| unc | byte-small | 15.1 → 14.0 (-1.2, -8.1%) | 50.0 → 50.0 (0.0, -0.1%) | 47.9 → 47.8 (-0.9, -1.7%) | 53.5 → 52.7 (-0.4, -0.7%) | 107.5 → 107.5 (-0.8, -0.7%) | 18.0 → 18.2 (+0.3, +1.5%) |
| unc | byte-medium | 12.3 → 12.5 (-0.5, -4.3%) | 93.5 → 93.3 (-0.1, -0.2%) | 97.2 → 95.4 (-1.1, -1.1%) | 101.4 → 98.8 (-2.8, -2.8%) | 97.9 → 96.6 (-2.0, -2.0%) | 16.9 → 17.5 (+0.7, +4.4%) |
| unc | byte-utf16 | 11.6 → 12.0 (+0.6, +5.7%) | 117.6 → 118.5 (+1.5, +1.3%) | 116.1 → 119.6 (+0.8, +0.7%) | 124.0 → 122.6 (-2.5, -2.0%) | 85.2 → 96.5 (+9.2, +12.8%) | 16.2 → 17.0 (+1.3, +7.9%) |
| local | byte-small | 9.1 → 9.1 (-0.5, -5.3%) | 42.2 → 42.0 (-0.2, -0.5%) | 33.2 → 34.3 (0.0, -0.1%) | 44.0 → 42.6 (-1.6, -2.6%) | 63.8 → 63.2 (+1.1, +1.7%) | 10.2 → 10.3 (+0.2, +2.0%) |
| local | byte-medium | 8.2 → 8.0 (-0.2, -1.9%) | 85.0 → 84.4 (-0.7, -0.8%) | 80.7 → 83.0 (+2.4, +3.0%) | 57.6 → 59.6 (+1.4, +2.0%) | 52.7 → 28.4 (-0.9, -2.5%) | 8.2 → 8.3 (0.0, -0.3%) |
| local | byte-utf16 | 7.6 → 7.9 (+0.3, +3.3%) | 109.6 → 108.7 (-1.0, -0.9%) | 104.3 → 104.8 (-0.8, -0.8%) | 101.1 → 90.8 (-3.7, -3.7%) | 52.1 → 51.4 (+0.5, +1.0%) | 8.4 → 8.3 (-0.1, -1.6%) |

- The repeated workflow runs verified full no-hit search coverage of 786,432 bytes in five reads, 67,108,864 bytes in 68 reads for UTF-8, and 67,108,862 bytes in 68 reads for UTF-16 after its preamble. Sparse filter added two payload calls for the single matching row. Inverse filter added one 65,536-byte viewport read. Each 12-step dense-scroll run went from 786,432 payload bytes in 12 reads to 65,536 bytes in one read. The viewport copy stayed in one 64-row batch on these three fixture pairs and used five payload reads, including the two selection witnesses. Copy I/O savings are visible in the larger counted selection above. Read savings did not consistently lower rendered workflow time.
- The opening-and-jump partial reads were 131,072 bytes in two calls for the small fixture, 196,608 bytes in three calls for medium UTF-8, and 196,606 bytes in three calls for UTF-16. On the three larger frozen diagnostics the opening-and-jump read sizes were 458,752 bytes in seven calls at 1.25 GiB, and 196,608 bytes in three calls at 3.5 GiB and 4.9 GB. The frozen large no-hit searches covered exactly 1,342,177,280, 3,758,096,384 and 4,900,000,000 distinct bytes in 1,284, 3,588 and 4,677 calls respectively. Sparse filtering added 10,005 payload bytes and two calls per UTF-8 fixture. Inverse filtering added a 65,536-byte read.

### Scheduler experiment on the final runtime

- The six direct paths reached the dashboard scheduler as one UNC host and share, four admissions and two queued. The same files through S: reached a single drive-letter group, two admissions and four queued. The local disk control also admitted two. An unrelated foreground local preview admitted immediately with either network spelling. A background local preview could admit beside direct UNC work and queued behind mapped-drive work in the shared local background lane.
- Each of six alternating rounds read 42,729,472 managed prefix bytes in 652 calls across the six contenders. The unrelated 786,432-byte local probe used 12 calls. Median contended batch times were 31.58 ms direct UNC (29.74–514.22 ms), 41.80 ms mapped (+10.22 ms, +32.4%), and 24.43 ms on matched local disk. Local probe medians were 15.36 ms during UNC contention and 14.79 ms during mapped contention (-0.56 ms, -3.7%). The matched local-disk contention probe was 16.46 ms. These describe capped prefix reads, not full scans or rendered-window latency. No global classification change was warranted by this run.

### Final runtime workflow and append diagnostics

- Release runtime revision 55569d0 had app SHA-256 3550F982AED7AC680C516356D6012309E7D5D2F842A1BD69F07D6ECEEB544D8B. The supplement used harness SHA-256 463F9EDE3E9B8048476B0A7322D09920FB366A3BF4DE95AFBFD1B4E82CC3E515 with both byte app builds. Direct UNC and local dashboard diagnostics opened the verified 4.9 GB primary with a 1.25 GiB sibling, paged and copied the long witness, restored the byte anchor, and observed three idle polls with zero payload reads on each. Both observed zero automatic index attempts and drained each tracked operation and cache on shutdown.
- The large workflows below compare one frozen and one final desktop observation at each size. The two app builds rendered matching row hashes and scanned matching extents and read counts. The cold and warm cache states varied, especially for UNC full scans. For example, the 1.25 GiB UNC search observed 13.59 s and 0.56 s for the same 1,342,177,280 bytes. Treat those timings as diagnostics. The repeated paired first-content and jump table above carries the large navigation comparison.

| Storage | Fixture | Scroll p95 (ms) | Full search (ms) | Sparse filter (ms) | Inverse filter (ms) | 12 filtered steps (ms) | Viewport copy (ms) |
|---|---|---:|---:|---:|---:|---:|---:|
| unc | byte-over-1gib | 14.6 → 13.2 (-1.4, -9.3%) | 13587.3 → 562.5 (-13024.7, -95.9%) | 687.3 → 576.6 (-110.7, -16.1%) | 610.9 → 603.6 (-7.3, -1.2%) | 137.7 → 104.6 (-33.1, -24.0%) | 17.9 → 18.4 (+0.4, +2.5%) |
| unc | byte-3.5gib | 12.6 → 10.7 (-1.9, -15.1%) | 34402.6 → 34103.8 (-298.8, -0.9%) | 1808.3 → 1195.3 (-613.0, -33.9%) | 1839.2 → 1339.5 (-499.7, -27.2%) | 113.9 → 78.2 (-35.7, -31.4%) | 16.9 → 18.3 (+1.4, +8.3%) |
| unc | byte-near-5gb | 11.3 → 9.9 (-1.4, -12.2%) | 46413.5 → 44544.7 (-1868.8, -4.0%) | 2279.2 → 1529.0 (-750.3, -32.9%) | 2292.2 → 1576.4 (-715.8, -31.2%) | 97.8 → 68.7 (-29.1, -29.7%) | 19.9 → 16.7 (-3.2, -16.0%) |
| local | byte-over-1gib | 10.5 → 11.4 (+1.0, +9.2%) | 759.9 → 620.7 (-139.2, -18.3%) | 805.5 → 634.3 (-171.2, -21.3%) | 686.7 → 433.7 (-253.0, -36.8%) | 79.0 → 68.7 (-10.4, -13.1%) | 11.7 → 10.3 (-1.4, -12.1%) |
| local | byte-3.5gib | 8.6 → 6.6 (-2.0, -23.1%) | 1806.0 → 1577.0 (-229.0, -12.7%) | 1743.9 → 1275.6 (-468.3, -26.9%) | 1767.6 → 1217.4 (-550.2, -31.1%) | 77.2 → 68.6 (-8.6, -11.1%) | 10.3 → 10.9 (+0.6, +5.7%) |
| local | byte-near-5gb | 7.9 → 6.9 (-0.9, -11.6%) | 2353.9 → 1683.4 (-670.5, -28.5%) | 2214.3 → 1630.2 (-584.1, -26.4%) | 2212.8 → 1605.7 (-607.1, -27.4%) | 35.0 → 80.2 (+45.1, +128.9%) | 9.8 → 10.7 (+0.9, +8.9%) |

- Four alternating append runs per app and storage used fresh 768 KiB private copies and three appends per copy (26, 25 and 25 bytes). Median append-to-render was 503.4 → 515.8 ms direct UNC (+12.4 ms, +2.5%) and 495.5 → 493.1 ms local (-2.4 ms, -0.5%). The candidate median payload per copy across the follow transition and three appends was 196,761 bytes in six calls on both storage types. The disposable UNC directory was empty and removed after the last run, and both original fixture hashes were verified again.
- Four alternating final-runtime contention samples per path opened the 768 KiB target while four peer searches were outstanding. Median first content and cumulative rendered jump were 254.0 and 357.8 ms for direct UNC, and 260.9 and 371.2 ms for mapped (+6.9 ms / +2.7% and +13.3 ms / +3.7%). Each measured target used 131,072 payload bytes in two reads. With the same competing searches and an unrelated local target, first content was 204.3 ms during direct UNC and 208.1 ms during mapped (+3.8 ms / +1.8%). Cumulative jump was 259.3 → 260.5 ms (+1.2 ms / +0.5%). Direct UNC and mapped were both compared to a true local fixture, with the separate matched local contention control shown in the scheduler experiment.
- The follow-up used its own frozen byte baseline. The comparison is independent of the earlier cleanup plan.
- The test-only follow-up commit Strengthen filtered search and restore regression assertions verifies rejection when an in-place edit leaves the clipped prefix and generation intact. It also observes the execution-controls property independently of the wait reason and command. Three focused tests passed in each of three repeats.

### Final confirmation

- The issued-read diagnostic adds an opt-in pause after dispatching the first native payload read. Another local admission held the second slot. Of 33 thumb requests, 32 were canceled and one published the exact final position. Two payload reads were issued, with one to two completions depending on cancellation of the first native read. Queued destinations issued no reads. Both the original held-admission case and the issued-read case passed three repetitions against the frozen app DLL with rebuilt Core and Infrastructure containing only the identical probe. The six final cancellation and readiness cases passed in each of three repeats. The measurements supported keeping the existing cancellation strategy.
- The final solution build and timing harness build passed. The final service-safe lane passed 2,965 tests with InteractiveDesktop excluded (1,734 WPF project and 1,231 Core project). Separate render diagnostics completed the local and UNC observations above. The unlocked rerun below closes the native desktop verification.
- The updated timing harness keeps byte-only workflow calls out of the indexed path. Fourteen local small indexed-to-byte pairs passed with matching assembly versions. The historical 2.1.11 indexed runtime also ran with its matching archived harness. The starting 2.1.12 harness reproduced the assembly binding error when mixed with the 2.1.11 runtime, as did the updated harness.
- A final run with app SHA-256 D7766C34D674FCBEAB3D1F9E32B44BD09089BBC3A23053A5B5E9BC3523B5C443 and identical timing harnesses (SHA-256 32CE16D5544C753E2D0E717331048AF167A4FC5C5EA91F2F5DB8886B0C0FE7AC) completed 14 additional small-fixture byte pairs per storage. Median direct UNC first-content helped by 9.3 ms (4.6% median paired change) and the jump changed by -0.5 ms (-1.0%). Local first-content and jump changed by -1.4 ms (-0.7%) and 0.0 ms (0.0%). Direct UNC filtered scroll again used one payload read instead of twelve, with a median paired elapsed change of -1.1 ms (-1.1%).

### Unlocked desktop rerun

- Rebuilt the Release solution at `49a2df4` and ran `Invoke-InteractiveDesktopTests.ps1 -Configuration Release` after the user unlocked the desktop. The build succeeded with zero errors and nine NU1900 warnings for unavailable NuGet vulnerability data.
- The TRX confirms 21 executed, 21 passed, zero failed and zero skipped in 24 seconds. The previously failing native drag and wheel test, all seven repeat-launch foreground cases, and the launcher deployment-error test passed. Sampled Windows telemetry showed an active input desktop during the run. The result is consistent with the input and foreground failures observed in the earlier attempts. The raw TRX and input trace are under ignored `artifacts/test-results/interactive-desktop`.
