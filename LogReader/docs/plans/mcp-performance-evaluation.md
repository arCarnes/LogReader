# Evaluating MCP search and count performance

Started 16 December 2026 against `8986cef`. See [execution results](mcp-performance-evaluation-results.md).

Aim to halve end-to-end time for both a sparse literal search and an exact literal count on a large local log. Report each operation separately. Measure network shares separately, since their costs can differ substantially. Keep the current public contracts, budgets, disk concurrency and sequential monitor policy. [Earlier UNC trials](unc-performance/Results.md) found limited benefit from changing MCP admission and slower monitor preparation with two slots.

## Starting evidence

An exploratory Release stdio run used one local server, six warm-up rounds and seven measured rounds. Each synthetic UTF-8 file contained 16 MiB of fixed-width, LF-terminated, timestamped lines. Each call completed with the expected matching lines, occurrences and evaluated bytes.

| Median elapsed time | 128 bytes per line | 2,048 bytes per line |
| --- | ---: | ---: |
| Literal search, absent term | 108.21 ms | 19.71 ms |
| Literal count, absent term | 99.26 ms | 13.29 ms |
| Same count with a dated lower bound | 172.34 ms | 19.15 ms |
| Literal count, one match per line | 104.21 ms | 13.73 ms |

The short file layout has 16 times as many lines. This changes both CPU work and the number of file validations. These observations cannot attribute the difference to either cause. Establish a fresh paired baseline before deciding on any change.

## First milestone — reproduce and attribute the cost

1. Preserve the unmodified Release server, runtime dependencies and hashes. Extend the opt-in [MCP workflow harness](../../LogReader.Core.Tests/UncPerformanceHarness/McpWorkflowMeasurements.cs) with a separate deterministic search/count recipe. Keep the existing snapshot, read, monitor and lifecycle scenarios as controls. The driver's `LargeLogs` profile currently supports UI timings only.
2. Reproduce the table with 16 MiB files. Pad `2026-12-16 10:10:10 INFO normal message ` with ASCII `x` before LF. Use `absent`, `normal` and the lower bound `2026-12-16 00:00:00`. For the two overall targets use a 128 MiB, 128-byte-line version with one `needle` every 16,384 lines (64 matches), no context, default case handling, statistics enabled. Replace padding without changing line width. Compute expected line numbers, offsets, counts and byte totals from the generator independently of either matcher.
3. In separate diagnostic runs measure server CPU, allocated bytes per line, GC collections, actual reads, fills, path reopens and time in identity verification. Break out decoding, matching, timestamp parsing, queue handling, checkpoint cloning and response projection. Prefer aggregate counters or sampling over per-line timers. Trace the first page and continuations separately. Keep instrumentation out of acceptance timings.
4. Run an unchanged-server A/A comparison to check noise and exact-result checks. Resolve unstable fixtures or harness errors before testing candidates. Freeze the recipe, comparison rules and client build. Start with trial 1 unless profiling points elsewhere. Record a reason for deferring any trial with negligible measured cost.

### Measuring file verification

Enable the verbose EventSource provider `WeezTail-McpScan` on the sidecar for a separate diagnostic run. For example, with the .NET tracing tool installed, attach before the first query and stop after the last continuation.

```powershell
dotnet-trace collect --process-id <sidecar-pid> --providers WeezTail-McpScan:0:5
```

Each successful resumable scanner verification emits one `Verified` event (ID 1). Sum `metadataTicks`, `reopenTicks` and `identityAndCloseTicks` separately and divide by the target machine’s `Stopwatch.Frequency` to get seconds. The first phase measures a separate check of the open stream when required. The second opens the current path. The third captures and compares identity and closes the verification handle. The event contains no paths or log text.

For a snapshot with a known Windows file identity, the third phase also validates length and last-write time from the same handle information. The first phase then reports zero. Live monitors and unknown identities retain separate open-stream checks. The scanner still verifies every fill, including fills ending early on a hit.

`ReadCompleted` (ID 2) records requested bytes, returned bytes and elapsed ticks for each successful scanner `FileStream.ReadAsync`, including the initial BOM probe and UTF-16 alignment reads. The interval includes waiting for the read and resuming the task. It excludes encoding detection, seeking and validation. Returned bytes can exceed evaluated bytes because of probing and read-ahead across continuation boundaries. They do not measure network traffic.

`IdentityChecked` (ID 3) splits the last phase of `Verified` into capture and close ticks. Use it to attribute that phase without adding it to total time again.

Isolate one workload per trace, including any continuation calls. Monitor reads also use this scanner. Failed checks emit no timing event, and overlapping files can produce summed times greater than wall time. Check for dropped events and keep tracing disabled for paired latency measurements.

## Isolated trials

Each row is a hypothesis. Change one mechanism per comparison and use the last accepted build as the control. Split independent changes within a row into separate trials so a win can be attributed.

| Trial | Experiment and primary timed workflow | Evidence to collect |
| --- | --- | --- |
| 1. Per-line bookkeeping | In [resumable traversal](../../LogReader.Infrastructure/Services/HeadlessLogQueryBackend.Resumable.cs), test consuming pending entries by index instead of shifting the list and creating temporary collections per line. Separately test accumulating counts without retaining individual misses. Primary is the 128 MiB sparse count. | Allocations and CPU per line, pending depth, retained bytes. Hold the fill size and validation schedule fixed. Check all-hit counts, context spanning fills and stops mid-batch. |
| 2. File verification | Measure [path identity and metadata checks](../../LogReader.Infrastructure/Services/ResumableLogScanner.cs) per fill, including early stops on hits. Primary is an absent-term count on one frozen, read-only UNC file with many fills. Record its hash, bytes, lines and baseline check count before the trial. Compare the same bytes locally. | Establish which calls are redundant before removing any. Inject replacement, truncate, same-length edit, append and replace-then-restore between fills, before publishing and at resume. Reject any design that misses a previously detected change or permits an unsafe handoff. If no equivalent check exists, retain current checks. |
| 3. Literal matching | Test span matching on decoded text for unbounded literal misses, first without context or exclusions. Materialize text only when required. Primary is the 128 MiB sparse search. | Strings and matcher allocations per miss, bytes copied and throughput. Preserve logical byte offsets and resumability inside a line. Check Unicode case folding, exclusions, multiple occurrences, context and regex fallback. |
| 4. Timestamps | Test a fast parse for common formats in [TimestampParser](../../LogReader.Core/TimestampParser.cs). Primary is the 128 MiB absent-term count with the dated lower bound. | Parser CPU and allocations. Preserve format precedence, missing and out-of-range counts even on literal misses, inclusive bounds, frozen relative windows, DST buckets and desktop behavior. Include mixed formats, malformed timestamps and multiple timestamps per line. |
| 5. Responses and continuations | Separately test removing redundant [JSON projection](../../LogReader.Mcp/McpV2Response.cs) copies and reducing traversal cloning. Primary is a local 32 MiB search with 1 KiB lines, one hit every eight lines (4,096 hits), two context lines each side and `maxTotalHits=32` per page. Follow every cursor. | First-page and total latency, calls, wire bytes, allocations per page and retained state. Check a 100-file bucketed count too. Preserve text/structured parity, sparse buckets, provenance, error details, replay isolation, rollback and capacity accounting. |

## How to decide

Use the [comparison driver](../../packaging/scripts/Measure-UncPerformance.ps1) with the same preserved client directory for both variants and different Release server bundles. Prepare fixtures once with `-Mode Prepare -Workflow Components -McpEvaluation`. Compare with `-Mode Compare -Workflow Mcp`, the fixture ID, fresh run ID, both directory parameters and both MCP executable paths. Use `-McpCase fixture/operation` to screen a primary workload. The driver reports MCP ratios. Apply the decision rules below separately.

Use only authorized read-only UNC fixtures. Run all mutation tests on disposable local copies. Mark missing network evidence as unavailable and leave trial 2 open if its primary cannot run.

- Run two sessions of seven alternating A/B and B/A pairs, fresh server per variant, identical warm-up and no concurrent builds or other benchmarks. Record SDK, commits, bundle and fixture hashes, machine, storage, cache conditions and all samples in ignored local artifacts. Separate startup from query latency.
- Time from sending the first request to receiving the final response, including every continuation. Also report first-page latency, calls, throughput, memory and min/median/max. Compare equivalent completed work. Verify hits in order with context, cumulative totals, coverage, bucket boundaries, issues, completion state and evaluated bytes. Time slicing can move page boundaries. Check exact pagination separately with deterministic budgets.
- Proposed acceptance follows the earlier UNC study. Require a median paired candidate/baseline elapsed-time ratio of **0.85 or lower in each session** on the declared primary. Flag any control whose candidate median increases by **both more than 10% and more than 5 ms**. Protect the other target, long lines, regex, dense matches, small local and UNC queries, indexed reads, monitor polls and release latency.
- Reject incorrect results or broken resource bounds immediately. For a split timing verdict or a flagged control, repeat the whole comparison once unchanged, retain both reports and require both repeat sessions to pass. Reject consistent misses. Record unavailable, deferred and inconclusive cases separately. Compare all retained changes against the original baseline and report whether **both** overall ratios reach 0.50. A smaller verified gain can still justify an individual change.

## Validation during implementation

Build before testing each affected target in Release. Start with focused Core tests, then run the broader solution checks and real stdio coverage. Use [ResumableLogScannerTests](../../LogReader.Core.Tests/ResumableLogScannerTests.cs), [ResumableQueryTests](../../LogReader.Core.Tests/ResumableQueryTests.cs), file growth, scanner lifetime, continuation store, timestamp, MCP contract and monitor suites. Include [McpStdioProtocolTests](../../LogReader.Tests/McpStdioProtocolTests.cs). Report desktop exclusions separately and run the interactive lane for affected desktop behavior.

Force tiny byte/time slices, split CRLF, partial UTF-8 and UTF-16, oversized lines, cancellation, replay, catalog changes, expiry and snapshot-to-monitor handoff. Use explicit gates for races and repeat focused concurrency tests. Verify scanner disposal, memory reservations and unchanged schemas and effective limits. Record the decision, paired ratios, control regressions, correctness evidence and remaining uncertainty for each trial.
