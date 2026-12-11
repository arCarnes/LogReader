# UNC performance improvement plan

Created: 2026-11-02. Status: U0 complete; U1 optimization rejected; U2 four-worker UI policy accepted; U3 admission optimization rejected; U4 optimization rejected; preceding runtime restored and validated; U5 complete.

Evaluate bounded improvements to UNC loading, search and MCP monitoring while preserving file-generation safety, UI responsiveness, monitoring continuity and resource limits. The first-handle trial did not meet the measured acceptance gates; its scheduling change was restored and independently required correctness fixes retained.

## Start here

Completed outcome: see [Results.md](Results.md) for retained changes, all phase decisions, final timing ranges, validation, resource bounds and deployment limitations.

| Document | Authority |
| --- | --- |
| [Design](Design.md) | Behavior, architecture, compatibility decisions and deferred work. |
| [Execution plan](ExecutionPlan.md) | Phase status, next action, work boundaries, commits and completion evidence. |
| [Validation and measurements](ValidationAndMeasurements.md) | Required regression scenarios, commands, benchmark method and historical evidence. |

Current user instructions and the applicable repository `AGENTS.md` take precedence. The execution plan owns progress; the design owns technical decisions; the validation document owns acceptance evidence. Update linked documents together when an implementation finding requires a change. Historical plans and measurements do not authorize additional work.

The planning baseline is commit `9228d9c`; execution reconciled the clean runtime baseline at `415248a`. U0 is **Complete**, U1 is **Complete — optimization rejected**, U2 is **Complete — accepted**, U3 is **Complete — optimization rejected**, U4 is **Complete — optimization rejected**, and U5 is **Complete**. The execution checkpoint records tooling, actual measurements, bounded-resource proofs and disclosed diagnostic limitations.

## Intended outcomes and order

| Phase | Outcome | Dependency |
| --- | --- | --- |
| U0 | Reproducible baselines and characterized correctness contracts. | None |
| U1 | Initial-handle scan assessed and rejected on paired timing/protected gates; ownership/continuity fixes retained. | U0 |
| U2 | Evidence-based four-worker UI host/share policy. | U1 |
| U3 | Admission trial assessed and rejected below 15%; preceding single-UNC admission retained. | U2 |
| U4 | Two-slot monitor preparation assessed and rejected on repeated slowdown; sequential monitor restored. | U3 |
| U5 | Integrated regression, desktop and end-to-end measurement evidence. | U4 |

The initial evaluation found a 387.06 -> 270.41 ms interactive component improvement with two workers and a 337.45 -> 138.67 ms per-file search improvement with two -> four workers on one small, warm UNC fixture. These support investigation; they are not application latency guarantees. The [measurement record](ValidationAndMeasurements.md#historical-evaluation) preserves the method, control results and limitations without requiring ignored local artifacts.

## Scope and limits

- Real network tests may access only `\\mint-serv\Plex Media\Test` and its descendants. Never enumerate or list its parent or siblings, or follow reparse points outside that subtree. Remote fixtures remain read-only for this plan.
- Keep setup, synthetic writes, indexes, result files and logs in isolated local ignored artifacts. Use test doubles for additional hosts, slow shares, failures and lifecycle mutation.
- Preserve public APIs, MCP schemas, tool counts, cursor formats, default global disk concurrency and public budget values. Internal implementation and test seams may change where required.
- Do not alter network security, share permissions, SMB settings, signing, encryption, authentication, installed data, dependencies, product versions or releases. No pushes, tags, branch switches or history rewriting are included.
- Defer idle backoff, watcher-assisted polling, metadata consolidation, buffer tuning, content caching, handle pools and portable-cache relocation. Rolling-date expansion and broader discovery remain outside scope.

## Completion

Completion requires passing correctness checks, repeated concurrency coverage, actual performance comparisons, a passing desktop lane, a documented accept/reject decision for each candidate, updated checkpoints and coherent local commits. A candidate rejected on measured regression is a valid documented outcome; a missing required check is not a pass. Do not mark the future implementation goal complete while required evidence or owned-work cleanup remains outstanding.

The maintained opt-in measurement entry point is `LogReader/packaging/scripts/Measure-UncPerformance.ps1`, with component, actual WPF dashboard and real MCP stdio workflows, including local lifecycle/handoff scenarios. See the execution checkpoint before resuming and preserve the frozen fixture and baseline bundles for candidate comparisons.

## Large-log desktop profile

Use `-Profile LargeLogs` to evaluate full indexing, preview publication under same-share contention, and indexed scrolling on production-sized synthetic logs. The recipe includes a 3.5 GiB file, four 256–512 MiB files, and long property dumps. The generated fixture describes the expected line offsets and text independently of the reader.

See [LargeLogResults.md](LargeLogResults.md) for measurements on the dedicated test share.

1. Run `Measure-UncPerformance.ps1 -Profile LargeLogs -Mode Prepare -RunId <fixture-id>`. Supply `-LargeLogUncRoot <approved-UNC-test-directory>` to also stage byte-identical copies in one new subdirectory of that approved location. Allow about 5 GiB on each storage target. The large-log recipe reads only explicit files on the share after preparation.
2. Publish `LogReader/LogReader.Tests/UncPerformanceHarness/UncUiPerformanceHarness.csproj` in Release to separate local baseline and candidate directories. Use an interactive Windows desktop, and keep unrelated builds, tests, and traffic off the share during timings.
3. Run the same script with `-Profile LargeLogs -Workflow Ui -Mode Diagnostic -FixtureId <fixture-id> -RunId <diagnostic-id> -BaselineDirectory <bundle>` for aggregate phase counts and timings. Some phase timings overlap. The diagnostic run is separate from paired timing samples.
4. Use `-Mode Compare` with a fresh run ID and add `-CandidateDirectory <bundle>` for the two seven-pair sessions. Use `-LargeLogPrimary Scroll` for a viewport candidate. The default primary is full-index completion for the single UNC file.

Keep private manifests and raw reports in the ignored measurement directory. Reports label the cache state warm and uncontrolled. Read the timing verdict together with the exact-result checks, deterministic concurrency tests, and the real-desktop validation. A local-only compare cannot pass the UNC timing gate.

The component bundle built during preparation also accepts `large-scan <private-manifest> <new-local-report>` for single-file diagnostics without a desktop. This exercises the interactive reader and verifies offsets and full dumps. Use the desktop comparison to assess scheduler, preview, and viewport behavior.

### Completed-file mouse gestures

Use `packaging/scripts/Measure-UncScrollGestures.py` with Python 3.11 or later on an unlocked Windows desktop. It verifies the existing synthetic fixtures before and after the comparison and opens only the staged logs. Give it the same Release harness in three local bundles. The stock bundle uses a runtime with fixed 64 KiB reads, the adaptive bundle overlays the preserved `WeezTail.dll`, `LogReader.Core.dll`, and `LogReader.Infrastructure.dll`, and the reuse bundle starts with the adaptive bundle and overlays the preserved combined `WeezTail.dll`.

Pass `--manifest` the private fixture manifest, `--verifier` the `baseline-components/LogReader.Core.Tests.exe` from fixture preparation, `--stock`, `--adaptive`, and `--reuse` the respective bundle directories, and `--output` a fresh local directory under the ignored measurement root. Keep the desktop unobstructed and leave the mouse alone during the run. Each fresh process briefly brings up the benchmark window, drives it with Windows mouse input, and restores the cursor afterward.

The driver runs each order of the three variants once. Add `--resume` with the same inputs and output directory to continue an interrupted run. The driver checks the existing reports and retains their original timing windows and logs. The reports retain the native input timestamps, routed wheel events, and WPF render callbacks for ten drags and two ten-tick wheel sequences per process. Compare final row latency and the largest gap between visible updates alongside index speed. The rapid sequence can route fewer events than the driver injects, so use the routed-input count as context for its viewport-update count. The round summaries are the matched comparisons. Percentiles pooled across repeated gestures describe the observed samples on this desktop and share.

The drag summary also compares matching gesture iterations across the three builds. It repeats the comparison after omitting a triplet if any thumb moved upward by more than two screen pixels between recorded frames during the scripted downward drag. Keep both results. The second comparison shows sensitivity to irregular motion, which may come from desktop activity or the application itself.
