# Desktop byte navigation cleanup

**Status** — Implementation, native desktop validation and local measurements complete. Representative UNC measurements remain open.

Use the [execution prompt](byte-navigation-cleanup-prompt.md) to start or resume. This follows [B7 of the byte-offset migration](byte-offset-navigation.md#b7--cut-over-and-retire-mandatory-indexing). The review covered `5da8c0f` on `codex/byte-offset-navigation`. Recheck the current tree before relying on any finding.

## Scope and baseline

The shipped desktop selects byte windows in [AppCompositionBuilder](../../LogReader.App/Services/AppCompositionBuilder.cs). The default [workspace factory](../../LogReader.App/Services/WorkspaceServices.cs), public view-model constructors and many tests still exercise indexed navigation. The goal is one desktop navigation path with explicit compatibility boundaries for supported callers.

- Read [AGENTS.md](../../../AGENTS.md), inspect Git status and record the starting revision. Preserve unrelated work. Keep each change independently buildable and commit it locally after validation.
- Before changing runtime behavior, retain a separate Release build of the current **byte-enabled** app and matching timing harness for step 5. Record the revision, fixture identities and measurement conditions. Keep private inputs and binaries outside tracked files. If measurement access is unavailable, record the gap and continue independent work.
- Preserve public APIs and their behavior, explicit physical-line lookup, unknown ordinals, append and replacement checks, cancellation, bounded I/O and filter memory limits. Retain supported indexed library APIs and tests, sparse MCP exact reads, cache ownership, protocol contracts and historical comparison tools. A byte-read failure must never trigger a dense index build.

## 1. Confirm and fix filtered navigation

Both findings are hypotheses from static inspection. Write focused failing tests before changing behavior. If a case already works, record the evidence and avoid speculative fixes.

- [x] **Reach every match within the read budget.** [LastDisplayRank](../../LogReader.App/Services/LogViewportService.ByteNavigation.cs) assumes a full viewport fits. [ByteFilteredWindowReader](../../LogReader.Infrastructure/Services/ByteFilteredWindowReader.cs) can stop after one block. Use a 50-row capacity and two distinct matching UTF-8 rows of roughly 600 KiB each. Verify the second row is reachable by forward movement, Bottom and search-hit navigation, then return to the first row. Exercise a match larger than the window followed by a normal match, inverse filtering, resize and follow at EOF. Base progress and end detection on actual coverage. Preserve the 1 MiB window budget and avoid skipping rows or looping on fragments.
- [x] **Restore manual filtered positions.** With follow off, scroll well beyond the first page of matches, close and reopen the tab, and verify the same first visible row. [Recent-state restoration](../../LogReader.App/ViewModels/LogTabViewModel.cs) supplies an anchor, but filtered reads use a display rank. Resolve a compatible anchor against the restored [filter map](../../LogReader.Core/Models/ByteFilterMap.cs), using `FindRank` where applicable. Verify source, encoding, membership and row evidence before reuse. Cover compatible append, replacement, a missing match and follow-on reopen. Keep unfiltered rows hidden during restoration.

Start with [SearchServiceTests](../../LogReader.Core.Tests/SearchServiceTests.cs) for bounded reads and [ByteFileSessionTests](../../LogReader.Tests/ByteFileSessionTests.cs) for desktop behavior. Commit each confirmed fix with its tests.

## 2. Move desktop behavior tests onto byte navigation

- [x] Inventory construction paths from `MainViewModel`, `LogTabViewModel`, `WorkspaceServicesFactory` and `FileSessionRegistry`. Identify tests that require the indexed API separately from tests that describe user behavior. Make desktop fixtures explicitly exercise production byte navigation and assert that they do.
- [x] Port keyboard and mouse selection, scrolling, resizing, clipboard, search jumps, filters, tail recovery, dashboard restore, encoding changes and shutdown. Start with `LogViewportViewTests`, `PersistentSelectionTests`, `AutomaticViewportTests`, `LogTabViewModelFilterTests`, `ByteTailTests` and `DashboardLoadingResponsivenessTests`. Assert visible content, source bounds and selection even when line numbers are unknown.
- [x] Retain tests that fail on automatic index builds, updates or indexed reads. Verify selected-tab readiness with a stalled sibling, shared sessions with independent tab state, and stale work after switching or closing tabs. Replace tests of test-only helpers such as `GetSelectionMoveTargetLineNumber` with coverage of the actual input path before removing helpers.

## 3. Simplify shared state and notifications

- [x] Separate [viewport publication](../../LogReader.App/ViewModels/LogTabViewModel.ByteNavigation.cs) from readiness changes. Avoid raising unchanged `IsOpenReady`, gutter width and command state on every scroll. Verify ordinary scrolling does not repeatedly refresh query readiness or signal tail workers. Preserve notifications on open, failure, recovery, filter restoration, append and rebind.
- [x] Make `ByteFilterMap` authoritative for byte filters in [LogFilterSession](../../LogReader.App/Services/LogFilterSession.cs). Remove reliance on empty line-number lists as an active flag and redundant normalization. Preserve active zero-match filters, include/exclude counts, paused state, snapshot rollback and memory accounting.
- [x] Reuse the injected search service for filter rebuilds, append evaluation and tail search. Eliminate per-tab service construction and concrete downcasts where practical without widening public contracts. Keep matcher ownership and concurrency behavior explicit.
- [x] Rename misleading private index and preview identifiers as their roles change. Update the [README](../../../README.md) and [developer guide](../DeveloperGuide.md) to distinguish desktop byte windows from supported indexed APIs. Preserve historical reports.

## 4. Retire redundant desktop paths

Use step 2's caller inventory and tests before each removal. Keep a narrow compatibility path wherever a supported caller still depends on indexed behavior. Document remaining callers and dependencies. Avoid a wholesale rewrite.

- [x] Remove the redundant preview list, template, copy handlers, preview-to-index handoff and index progress from the production viewer. Preserve opening, restore, retry and encoding feedback.
- [x] Consolidate viewport loading, pending navigation, row stepping, selection, copy and recent state. Keep offset, filtered rank and physical ordinal distinct. Preserve cancellation, scroll coalescing, layout reconciliation and follow guards.
- [x] Consolidate desktop tail and search monitoring around validated byte boundaries, including mutable final rows, split CRLF, incomplete characters, rotation, retry, warning decisions and hit caps.
- [x] Remove unreferenced desktop index construction, update, lease and disposal code last. Preserve the synchronization required for source swaps and shutdown. Collapse redundant mode switches and constructor plumbing. Check XAML bindings, generated commands, test doubles and separately built harnesses before deleting symbols.

## 5. Verify and record results

For each runtime or test change build the affected project, then run its focused tests. Repeat focused concurrency tests at least three times. Run async WPF setup, assertions and cleanup in `WpfTestHost` with thread-safe doubles, explicit readiness signals, bounded waits and guaranteed cleanup. Then run the following from the repository root, awaiting each command and checking the result.

```powershell
dotnet build LogReader/LogReader.sln -c Release -m:1
dotnet test LogReader/LogReader.sln -c Release --no-build --no-restore -m:1 --filter "Category!=InteractiveDesktop"
& ./.github/scripts/Invoke-InteractiveDesktopTests.ps1 -Configuration Release
```

- [x] Report service-safe results and the explicit desktop exclusion separately. Require a real desktop and nonzero passing execution for the interactive lane. Confirm indexed compatibility, sparse reads and MCP protocol tests remain green.
- [x] Compare the frozen pre-cleanup and final builds on identical inputs using the [UI performance harness](../../LogReader.Tests/UncPerformanceHarness/UiByteJumpTiming.cs). The original [pairing script](../../LogReader.Tests/UncPerformanceHarness/Measure-ByteJumpPairs.ps1) selects indexed behavior for its baseline. Run **byte mode on both builds** with their matching harnesses, alternate order and verify rendered row hashes. Preserve the historical indexed comparison.
- [ ] Prioritize representative UNC storage and report local results separately. Include sub-1 MB, 50–100 MB, over 1 GB and near-5 GB fixtures with mixed line lengths including roughly 10,000 characters. Measure first content, jumps, scroll p95, search/filter, append-to-render and dashboard contention. Check idle historical I/O, zero automatic indexing and resource release. Record file size, bytes actually scanned, paired timings, absolute and percentage deltas, and any regressions using the [original measurement guidance](byte-offset-navigation.md#performance-matrix). The local matrix is complete. The representative UNC comparison remains open.
- [x] Record evidence below. Missing desktop or UNC evidence remains open. Keep raw paths, log contents, cursors and private reports out of Git.

## Execution record

Update the checkboxes and append concise entries as work progresses. Include the step, revision or commit subject, findings, tests and counts, performance evidence, unresolved risks and next action. A later session should be able to resume at the first unfinished item.

- Started on `codex/byte-offset-navigation` at `95ee7e77130ea9b4b0aae9115912ec6d0762f701`. The execution record was empty. Left the existing `AGENTS.md` changes and unrelated untracked follow-up plan alone.
- Baseline frozen before runtime edits with SDK 10.0.404, Release app SHA-256 `04DA9D8B364940BE7DCAF702003491709D348C460D218EC9F10278356703AAA8`, matching harness SHA-256 `DCB2456E8166794748D8756B29384A79A1CBE921D81E0535E1D3FF2EE605BE3D`. Generated the numbered mixed-row matrix and ran fresh byte-mode processes with uncontrolled OS caches. Local first content/jump in ms was 184.59/220.83 (768 KiB), 185.66/221.65 (64 MiB), 175.84/256.26 (1.25 GiB), and 186.76/220.76 (4.9 GB). Local workflow, append and contention reports also captured. No representative UNC path was available. Fixture manifest, binaries and raw timing reports are outside Git.
- Step 1, `Reach filtered matches across bounded byte windows`. Before the fix, all six focused reachability cases failed, including search-hit validation, and manual close/reopen reset to match 001. The reachability fix uses a byte-budgeted suffix for Bottom and follow, actual covered ranks for forward stepping, and exact ranks for search hits. Release solution build passed, focused Core byte-filter coverage 8/8 and WPF navigation/dashboard coverage 8/8, including include/exclude, oversized fragments, resize, follow, and no automatic indexed reads. Next is manual filtered position restoration.
- Step 1, `Restore filtered byte anchors on reopen`. Resolve the saved physical ordinal against the restored map, confirm generation, encoding, membership, bounds and row text, and fall back to the first filtered page if the witness fails. Filter and anchor publish together so a selected placeholder stays filtered. Release WPF build passed and `ByteFileSessionTests` passed 15/15, including unchanged, appended, replaced, edited final row, removed match and follow-on reopen. Next is production byte behavior coverage.
- Step 2, `Cover desktop input and shared sessions in byte mode`. Production assembly uses `AppCompositionBuilder` → `WorkspaceServicesFactory` → `TabWorkspaceService` → `FileSessionRegistry` with byte windows. Public `MainViewModel` and `LogTabViewModel` constructors accept injected `ILogReaderService` implementations and still expose indexed behavior. Legacy stub-based ordinal, lease, preview and scheduler cases and the historical indexed harness remain compatibility coverage. Byte coverage includes routed input, source bounds and unknown ordinals, resize, copy, encoding rebind, search, filters, restore, tail recovery, stalled dashboard siblings, independent tab state in one shared session, stale navigation during scope switching, and shutdown. Removed assertions against the test-only selection target helper in favor of real selection and scroll effects. Release WPF build passed, focused WPF/navigation/tail selection passed 30/30 on each of three runs, and related service-safe suites passed 265/265. Next is notification and filter state cleanup.
- Step 3, `Separate byte readiness and reuse the search provider`. Publish viewport availability and lifecycle readiness on their own transitions. Scrolling no longer notifies readiness, gutter or jump commands. Real load transitions still wake tail search. The byte map represents active state for zero matches and rollback without normalizing an ordinal list. Saved-filter rebuilds and live filter/search evaluation use the injected search provider through an internal byte capability. Its existing token-keyed matcher cache keeps matcher ownership scoped to each operation. Release solution build passed, Core search/filter coverage passed 143/143, and focused WPF filter/recovery/concurrency coverage passed 47/47 on three runs. Next is retiring unused desktop paths.
- Step 4, `Isolate indexed preview presentation`. The production viewport has one content list and an opening/filter-restore message. The preview list, copy bindings, scroll restoration and index progress are instantiated only in the indexed compatibility control. Public preview properties and the legacy handoff remain for the indexed constructors and historical comparisons. Selection helpers now use the active viewport, and the unreferenced test-only target helper was removed. Release WPF build passed and focused preview, dashboard, byte input, restore and tail coverage passed 165/165.
- Step 4, `Consolidate byte viewport and source lifecycle`. Resize and explicit refresh consume the same pending byte position as opening and restoration. Navigation captures capacity, and automatic Bottom checks its follow guard again when the read publishes. Clipboard publication shares cancellation and selection checks while each reader retains its own evidence. Tail search startup, continuation and monitoring handoff use the same cursor validity check. The viewport continuation and tail boundary readers share code-unit decoding. The desktop workspace passes one registry into each tab and can open byte sources with a plain reader. Source shutdown and progress no longer visit indexed teardown or progress on the byte path. Index construction, updates and leases remain for the indexed public constructors and historical harness, whose callers still use them. Focused Core byte/sparse/search 214/214, WPF lifecycle/navigation/tail 224/224 on three runs, and final post-copy focused WPF coverage 45/45 after a Release solution build.
- Step 5, preliminary Release solution build and separate matching timing-harness build passed at runtime revision `e96a400`. NuGet advisory lookups reported NU1900 because the endpoint was unavailable. The sandboxed service-safe run failed Windows named-pipe, shell-link and junction operations. The same unmodified Release test binaries passed under normal Windows access with `Category!=InteractiveDesktop`, Core 1,225/1,225 and WPF/integration 1,722/1,722. The reports include 25 sparse, 88 indexed/interactive-reader and 15 MCP stdio protocol cases. The sandboxed interactive run executed 21, with 13 passing and 8 denied native input/foreground operations. Retried that lane separately with normal access.
- The separate native interactive lane passed 21/21, none skipped, on the logged-in Windows desktop. The preliminary Release app SHA-256 is `47B578838F2860A77B3431B2F312A81749DB09DFA31EB1B9432D66DC19FF5FCA` and the matching harness SHA-256 is `922A8068ED3FBE1823223B48D28B26C0A920A027EC78BA86FC29E9C7F43A0BD4`.

- The preliminary local matrix exposed a selected-tab rendered-jump timeout on a 100-member dashboard, once in each of two attempts. A focused WPF regression deterministically reproduced a lost manual jump when a peer visibility update raced with an outstanding capacity refresh. The fix makes byte and indexed deferred refreshes share the manual-navigation wait and visibility revision guard. The WPF regression now passes after a Release solution build, with 225/225 focused cases passing on each of three runs. The 100-member byte comparison then completed all 14 alternating pairs and verified every rendered destination.

- Final runtime revision `19dd8f6` passed the Release solution and timing-harness builds. The final app SHA-256 is `C2BDAA9E590522364397BC514AB1510DEAD66BD60E565CE3672209EFB1124EA1` and the matching harness SHA-256 is `F26D4D8D86EC0B34117391F4DF7E5FC3FEE7952D36500A79E3985B74E0EC7869`. The complete service-safe rerun passed Core 1,225/1,225 and WPF/integration 1,723/1,723 with `InteractiveDesktop` explicitly excluded. The separate native desktop retry passed 21/21, none skipped. Earlier attempts on these binaries had one shell-link save error and one indexed smoke attempt that received nine of ten spaced native wheel inputs. The shortcut suite passed 37/37 in isolation. Test inputs, assertions and timeouts stayed the same across retries.

### Local byte-mode comparisons

The pairing script accepts `-ByteBaselineHarness` for a frozen app and its matching harness. `-FrozenRuntime` still selects the historical indexed baseline. A separate 14-pair 768 KiB smoke run through that entry point also verified every rendered row hash. The final matrix completed 140 pairs across ten scenarios, followed by a 14-pair investigation of the 1.25 GiB workflow. Each scenario ran two rounds of seven alternating pairs in fresh processes, verified the frozen input hashes before and after each round, and matched the hashes of the target and two neighboring rendered rows. The same local fixture manifest identifies the six numbered inputs. The fixtures include short, medium, long and roughly 10,000-character rows, dense delimiters and an unterminated final row. The harness used 900 × 650 WPF windows on the logged-in Windows session. OS caches were uncontrolled and input verification could warm them. Builds and tests ran outside the timing runs.

Elapsed times are build medians in milliseconds. Changes are the median within-pair final-minus-baseline difference and percentage. Negative changes are faster. Per-round ranges and individual observations are in the private reports.

| Fixture | File bytes | First content | Paired change | Rendered jump | Paired change |
| --- | ---: | ---: | ---: | ---: | ---: |
| 768 KiB UTF-8 | 786,432 | 195.59 → 190.32 | −7.95 ms (−4.1%) | 233.78 → 226.23 | −9.13 ms (−4.0%) |
| 64 MiB UTF-8 | 67,108,864 | 186.43 → 197.54 | +10.79 ms (+5.7%) | 223.30 → 235.70 | +9.08 ms (+4.1%) |
| 64 MiB UTF-16 BE | 67,108,864 | 186.76 → 185.79 | −1.97 ms (−1.0%) | 221.73 → 223.37 | +0.86 ms (+0.4%) |
| 1.25 GiB UTF-8 | 1,342,177,280 | 191.75 → 185.64 | −5.61 ms (−2.9%) | 275.50 → 267.90 | −7.44 ms (−2.7%) |
| 3.5 GiB UTF-8 | 3,758,096,384 | 181.73 → 184.17 | +3.38 ms (+1.9%) | 216.71 → 220.15 | +0.76 ms (+0.4%) |
| 4.9 GB UTF-8 | 4,900,000,000 | 190.89 → 192.26 | −1.64 ms (−0.9%) | 229.80 → 229.72 | −1.95 ms (−0.9%) |

| Workflow | 768 KiB baseline → final | Paired change | 64 MiB baseline → final | Paired change |
| --- | ---: | ---: | ---: | ---: |
| Scroll p95 | 7.03 → 7.09 | +0.01 ms (+0.1%) | 6.84 → 6.97 | +0.46 ms (+7.4%) |
| Full no-hit search | 39.94 → 39.42 | −0.09 ms (−0.2%) | 92.61 → 91.79 | −0.75 ms (−0.8%) |
| Sparse filter | 35.30 → 31.91 | −3.57 ms (−10.1%) | 91.78 → 87.56 | −3.09 ms (−3.5%) |
| Dense inverse filter | 24.97 → 23.07 | −0.36 ms (−6.2%) | 75.99 → 77.66 | +1.91 ms (+3.1%) |

| Scenario | First content | Paired change | Rendered jump | Paired change | Dashboard ready | Paired change |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Four competing searches | 207.34 → 205.41 | +0.28 ms (+0.1%) | 254.73 → 252.14 | −2.68 ms (−1.0%) | 223.78 → 220.51 | −0.69 ms (−0.3%) |
| 10 dashboard files | 199.17 → 187.84 | −16.00 ms (−7.9%) | 234.53 → 223.93 | −12.03 ms (−5.0%) | 204.68 → 195.71 | −0.33 ms (−0.2%) |
| 100 dashboard files | 207.48 → 210.45 | +3.40 ms (+1.7%) | 245.01 → 257.62 | +6.63 ms (+2.8%) | 338.20 → 319.07 | −24.71 ms (−7.3%) |

The 64 MiB append-to-render median was 495.51 → 493.36 ms, with a paired change of −1.20 ms (−0.2%). Each process made three writes to its own copy.

The following input/output counts come from one matched pair per fixture. Full search and both filters each evaluated every distinct fixture byte. The filter totals include the bounded display window, and capture and continuity probes are counted separately in the raw reports.

| Fixture | Open + jump payload B before → after | Full search payload B | Sparse filter payload B | Inverse filter payload B |
| --- | ---: | ---: | ---: | ---: |
| 768 KiB UTF-8 | 131,072 → 131,072 | 786,432 | 796,437 | 851,968 |
| 64 MiB UTF-8 | 196,608 → 196,608 | 67,108,864 | 67,118,869 | 67,174,400 |
| 1.25 GiB UTF-8 | 458,752 → 458,752 | 1,342,177,280 | 1,342,187,285 | 1,342,242,816 |
| 3.5 GiB UTF-8 | 196,608 → 196,608 | 3,758,096,384 | 3,758,106,389 | 3,758,161,920 |
| 4.9 GB UTF-8 | 196,608 → 196,608 | 4,900,000,000 | 4,900,010,005 | 4,900,065,536 |

These large workflow timings come from one diagnostic pair per fixture. Times are in milliseconds.

| Large diagnostic fixture | Scroll p95 | Full no-hit search | Sparse filter | Dense inverse filter |
| --- | ---: | ---: | ---: | ---: |
| 1.25 GiB UTF-8 | 7.71 → 7.38 · −0.33 ms (−4.3%) | 662.34 → 816.82 · +154.48 ms (+23.3%) | 669.62 → 725.09 · +55.47 ms (+8.3%) | 647.10 → 649.77 · +2.68 ms (+0.4%) |
| 3.5 GiB UTF-8 | 7.75 → 7.39 · −0.36 ms (−4.6%) | 1712.87 → 1558.06 · −154.80 ms (−9.0%) | 1425.22 → 1369.71 · −55.52 ms (−3.9%) | 1570.66 → 1544.61 · −26.05 ms (−1.7%) |
| 4.9 GB UTF-8 | 7.12 → 7.94 · +0.83 ms (+11.6%) | 1870.38 → 1943.56 · +73.19 ms (+3.9%) | 1690.65 → 1699.30 · +8.65 ms (+0.5%) | 2001.84 → 1834.00 · −167.83 ms (−8.4%) |

The initial 1.25 GiB full-search diagnostic was 154.48 ms slower (+23.3%) despite identical byte counts. The 14 additional alternating pairs opened and rendered the same rows and scanned all 1,342,177,280 bytes per search. Full-search medians were 691.25 → 707.90 ms, with a paired change of +3.36 ms (+0.5%). The round-by-round paired medians were −3.05 ms (−0.4%) and +9.77 ms (+1.4%). The diagnostic slowdown did not reproduce at that magnitude.

Near-5 GB dashboard diagnostics recorded 196,608 → 65,536 payload bytes for the first frame and 131,072 → 131,072 for the isolated jump.
A separate near-5 GB append read 4,385 → 4,385 payload bytes near EOF. Its render time was 520.06 → 514.75 · −5.31 ms (−1.0%).

All four peer searches were active before the contention runs opened the selected file, and three were still active when its first content rendered. The 10- and 100-file dashboards read zero payload bytes for nonselected members. Their members were separate 768 KiB files. The 100-file dashboard median peak working set was 197.7 → 192.5 MiB. The near-5 GB diagnostics captured zero payload bytes across three stable idle polls, no automatic dense index attempts and no active owned work, mapped indexes or persisted index cache at shutdown. The focused tests independently enforce the 1 MiB filtered window budget and zero automatic indexed reads.

The largest paired jump increases were 9.08 ms (+4.1%) on 64 MiB UTF-8 and 6.63 ms (+2.8%) on the 100-file dashboard. Both were below the proposed percentage investigation threshold. The 100-file dashboard settled 24.71 ms (7.3%) sooner by paired median. In the large diagnostic pairs the 4.9 GB scroll p95 increase was 0.83 ms in absolute terms.

### UNC evidence still open

No approved representative UNC path was available. These are local controls, with SMB latency, contention and wire traffic still unverified. The baseline and final binaries, fixture manifest, test results, row hashes and raw timing reports are retained outside Git.
