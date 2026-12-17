# MCP performance evaluation results

The original Release server was frozen at `8986cef`. All paired comparisons ran the same client against both server bundles in fresh processes. The full local A/A run completed 2,016 measurements across 28 processes, with exact fixture results and no control regressions flagged by the plan's guardrails. Paired medians for sparse search and count both rounded to 1.00 in both sessions.

| Trial | Primary workflow | Session 1 ratio | Session 2 ratio | Decision |
| --- | --- | ---: | ---: | --- |
| Queue and per-line bookkeeping | 128 MiB local sparse count | 0.93 | 0.93 | Rejected |
| Group count misses | 128 MiB local sparse count | 0.82 | 0.82 | Retained |
| Use a file handle during path verification | 16 MiB UNC absent count | 0.99 | 0.94 | Rejected |
| Match short decoded lines before allocating a string | 128 MiB local sparse search | 0.95 | 0.97 | Rejected |
| Parse common log timestamps directly | 128 MiB local dated count | 0.78 | 0.78 | Retained |
| Remove intermediate JSON projection copies | 32 MiB local search with context | 0.95 | 0.99 | Rejected |
| Copy only the used bytes of each partial-line checkpoint | 32 MiB local search with context | 1.05 | 1.02 | Rejected |
| Group misses in searches without excerpt context | 128 MiB local sparse search | 0.79 | 0.79 | Retained |

## Combined result

The original and final builds completed 2,268 measurements across 28 processes. Each process verified the expected results, protocol parity, schema, effective limits, clean exit and zero active indexed sessions at shutdown. Every available timing control passed in both sessions. The local search and count targets improved, and both ratios remained above the 0.50 goal.

| Workflow | Session 1 median, original → final | Session 2 median, original → final | Paired change |
| --- | ---: | ---: | ---: |
| 128 MiB sparse search | 645.14 → 412.20 ms | 653.70 → 403.12 ms | 36–38% lower |
| 128 MiB sparse count | 594.80 → 410.88 ms | 606.12 → 400.34 ms | 31–33% lower |
| 128 MiB dated count | 1,156.12 → 729.13 ms | 1,193.06 → 704.92 ms | 38–40% lower |
| 32 MiB search with context | 515.46 → 509.71 ms | 512.81 → 513.33 ms | 0–2% lower |
| 16 MiB UNC absent count | 380.05 → 390.40 ms | 373.13 → 404.89 ms | 6–8% higher |

The UNC count remained within the guardrail and verified 16,777,214 scanned bytes per run. It still performs both the file metadata check and the path identity check. The UNC controls covered one and two files. The prepared share fixtures could not support ten- and hundred-file scopes. Indexed reads of the selected UNC files exceeded the harness's line-length guard and were reported unavailable.

In a separate diagnostic, a temporary local copy matched the UNC fixture hash and verified the same count and byte total. The original build's local median was 86 ms. On the 128 MiB sparse count, server CPU fell from 766 to 516 ms in three warm observations per build. Process read counters stayed at 516 operations and 134,222,078 bytes. These counters include protocol and setup reads. The fill size and line totals imply 101 and 4,096 file checks on the 16 MiB and 128 MiB workloads respectively.

A separate in-process probe called the headless backend against a fixed catalog. Over five warm 128 MiB counts per build, median allocation dropped from 819 to 516 bytes per line and generation 0 collections fell from 17 to 11. The probe verified the same counts and byte coverage. Its scope ends at the backend response. The isolated trials provide attribution by proposed change, with individual phase timings still unmeasured.

The 100-file bucketed smoke separately verified two populated minute buckets, 200 matching lines, 300 occurrences, 100 missing timestamps and 6,900 scanned bytes on each build.

## Validation

The Release solution build completed with zero warnings and errors. All 73 focused tests passed, including a forced mid-fill deadline and continuation with exact byte totals. The host service-safe lane passed 2,811 tests, with interactive cases excluded by category. The separate interactive desktop lane passed 18 tests, with zero skips.

Raw reports, the private fixture manifests and Release bundle hashes are under ignored local `artifacts/measurements/unc-performance/mcp-eval-*` and `artifacts/measurements/mcp-evaluation/`. The results describe this Windows machine and authorized UNC share with warmed, uncontrolled filesystem caches.

## UNC literal repeat

Run the standard MCP comparison with `-McpCase unc/literal` and a prepared MCP evaluation manifest containing the bounded large-log fixtures on the authorized share. The repeat uses the same original and final Release bundles. Each scope runs literal search and count with an independently verified absent term and one hit per file. Search compares hit positions and both operations verify occurrences, scanned bytes, completion, and protocol parity. Reference reads and fixture hash checks fall outside the timed requests.

The repeat completed 336 measurements across 28 processes on the 2 MiB UTF-8 file and two 16 MiB UTF-16 files. Each session used seven alternating pairs. Positive cases matched the final record in each file. The table shows lower paired latency in each session, with a negative value indicating higher latency.

| UNC scope | Search, absent | Search, sparse hits | Count, absent | Count, sparse hits |
| --- | ---: | ---: | ---: | ---: |
| 1 file, 2 MiB | 0.3% / 8.4% | 11.8% / 16.2% | 12.2% / 5.8% | 6.1% / 7.1% |
| 2 files, 18 MiB | 3.9% / 7.4% | 1.9% / 5.3% | 11.0% / 16.0% | -0.1% / 2.2% |
| 3 files, 34 MiB | 3.4% / 1.3% | 2.9% / 2.1% | 1.0% / 1.4% | 0.1% / 0.9% |

For the three-file scope, median searches with hits went from 675 to 655 ms and from 669 to 653 ms. The larger scope showed only small gains in both sessions. Coverage is limited to one share, warmed and uncontrolled caching, up to three files, and sparse hits at the end of each file. Production logs and dense-hit searches remain unmeasured. The paired summary and raw reports are in `artifacts/measurements/unc-performance/mcp-unc-literal-repeat/`.

## Rejected candidates on larger UNC files

The larger-file rerun uses the five rejected Release bundles and each trial's original paired control. The authorized test directory offered 256 MiB and 3.5 GiB synthetic UTF-8 files. It had no 50–100 MB fixture. The count trials scan each complete file for an independently verified absent term. The search trials scan approximately 80 MiB on each file, returning 4,610 independently verified dump markers. The projection and checkpoint cases request two lines of context and cap each page at 32 hits.

Each cell uses three alternating pairs in fresh server processes with warm, uncontrolled caching. The test checks the fixture identity before and after each process, validates the full file hashes before and after the run, and compares paired scanned bytes, hits, retained hit text, protocol schema and effective limits. The 80 MiB searches are measurements on prefixes of the existing fixtures. They do not represent complete searches of either file.

All 30 pairs (60 measurements) passed the result checks and both fixture hashes matched after the run. Ratios below 1.00 indicate lower candidate latency.

| Candidate and workload | 256 MiB file, median paired ratio | 3.5 GiB file, median paired ratio |
| --- | ---: | ---: |
| Queue and per-line bookkeeping, complete count | 0.9711 | 0.9915 |
| File handle for verification, complete count | 0.9958 | 1.0015 |
| Decoded short-line literal matching, 80 MiB search | 0.9915 | 1.0062 |
| Reduced JSON projection, 80 MiB search with context | 1.0047 | 0.9958 |
| Reduced checkpoint copying, 80 MiB search with context | 0.9967 | 0.9896 |

The full 3.5 GiB counts generally took about 143 seconds and 29 calls. The first bookkeeping baseline took 194 seconds and 39 calls, while its two later baseline runs took about 144 seconds each. Its candidate remained near 143 seconds throughout. The large first-pair difference did not recur. The exact 83,875,212-byte searches took about 13–14 seconds on each file, with 24 calls for the plain search and 145 for the context workloads. None of the five candidates reached the original 15% threshold in this three-pair screen.

The machine-readable summary and samples are under `artifacts/measurements/mcp-evaluation/large-unc-rejected-v2/`. The standalone stdio driver is `artifacts/measurements/mcp-evaluation/large-unc-rejected.py`.

## Full count and search on mixed-length UNC logs

Two generated, timestamped UTF-8 logs on the UNC test share use LF line endings and mix roughly 65% short lines (96–160 characters), 24% medium lines (320–960), 9% long lines (1,600–4,400), and 2% lines of exactly 10,000 characters. The generator repeats deterministic blocks and inserts one literal match about every 33.5 MB. An independent read checked the line lengths, match positions and SHA-256 hashes.

| Fixture | File bytes | Bytes scanned per count | Bytes scanned per search | Lines | 10,000-character lines | Matches |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 80 MB | 80,000,000 | 80,000,000 | 80,000,000 | 112,143 | 2,307 | 3 |
| 4.95 GB | 4,950,000,000 | 4,950,000,000 | 4,950,000,000 | 6,936,905 | 142,876 | 148 |

Each of the five rejected candidates runs against its original Release control using both `count_logs` and `search_logs`. Every timed measurement uses a fresh sidecar over stdio and includes all continuation calls. Count and search use the same sparse literal, and search retains two lines of context on each side for the JSON projection and checkpoint candidates. The harness sums evaluated bytes across pages and verifies EOF, cumulative hits and occurrences, ordered search positions, paired hit text and context, text and structured response parity, schemas and effective limits. Reference reads warm the filesystem cache, which is uncontrolled during the measurements.

The initial matrix completed 100 verified measurements across 50 pairs, with three pairs per 80 MB cell and two per 4.95 GB cell. Pair order alternated and both fixture hashes matched after the run. Each table entry is the median of candidate/baseline latency ratios from the matched pairs. Lower is faster.

| Candidate | 80 MB count | 80 MB search | 4.95 GB count | 4.95 GB search |
| --- | ---: | ---: | ---: | ---: |
| Queue and per-line bookkeeping | 0.9762 | 1.0180 | 0.9949 | 0.9881 |
| File handle for verification | 0.9940 | 1.0060 | 0.9966 | 0.9842 |
| Decoded short-line literal matching | 0.9713 | 0.9531 | 0.9913 | 0.9857 |
| Reduced JSON projection | 1.0190 | 1.0005 | 1.0000 | 1.0039 |
| Reduced checkpoint copying | 0.9705 | 0.9858 | 0.8317 | 0.9986 |

The 80 MB queries each finished in one call. The 4.95 GB queries generally took 19 calls and about 74–82 seconds. Both checkpoint searches in the final pair took about 140 seconds and 28 calls. In that pair's count, the baseline took 135.2 seconds and 28 calls and the candidate took 90.1 seconds and 21 calls. The first checkpoint count pair took 77.2 and 77.0 seconds with 19 calls each.

Two additional 4.95 GB checkpoint count pairs tested that apparent gain. In baseline-first order, the baseline took 75.8 seconds (19 calls) and the candidate took 94.6 seconds (20 calls), a ratio of 1.2480. In candidate-first order, the candidate took 102.5 seconds (23 calls) and the baseline took 143.5 seconds (29 calls), a ratio of 0.7144. The second run was slower in both confirmation pairs. The confirmation median ratio was 0.9812, above the 0.85 threshold, and the two orders gave opposite results. All four confirmation measurements verified the full byte count and all 148 matches, and the fixture hash matched after the repeat.

The five candidates remain rejected for these workloads. Decoded short-line matching had the largest 80 MB search gain at 4.7%, and file-handle verification had the largest 4.95 GB search gain at 1.6%. These measurements cover sparse literal queries on synthetic logs from one share. The context cases also use sparse hits, so response-heavy searches have separate coverage in the earlier rerun.

Raw samples, the fixture manifest, and the machine-readable matrix summaries are under `artifacts/measurements/mcp-evaluation/mixed-unc-599e2a/`. The generator, matrix driver, and checkpoint confirmation driver are in the parent directory.

## Verification and filter snapshot measurements, 17 December 2026

Verification accounted for 94% of the 80 MB UNC medians and the single 4.95 GB UNC search. Both large UNC counts took substantially longer despite similar verification times. The two counts ran in separate positions around a single search, so this does not isolate a difference between operations. The UI comparison found that reusing unchanged membership eliminated nearly all allocation for large repeated snapshots.

### MCP verification

The Release backend at `36cc996` ran one configured synthetic file at a time with a fixed in-memory catalog, default budgets and a verbose in-process listener for `WeezTail-McpScan`. Timing includes all continuations and event delivery. It excludes stdio, client work and catalog disk reads. Each check reports metadata on the open handle, opening the current path, then identity capture, comparison and close. These are elapsed times with instrumentation enabled. The verification share is a diagnostic breakdown, not a predicted speedup.

The 80 MB and 4.95 GB mixed fixtures described above matched their SHA-256 manifests locally and on the share before measurement. The local 512,000-byte fixture used the same generator with 763 rows and no hits. No sub-1 MB synthetic log was available in the staged UNC set. All runs scanned the entire file. The probe checked line totals, matching lines, occurrences, completion, exact bytes and ordered hit positions for searches. Each file retained its length and modification time. The literal was the generator's sparse marker with no context.

Values are medians per column after local warmup. Verification shares are medians of per-run ratios. Times are in milliseconds. Each large run is shown separately. The filesystem cache was uncontrolled.

#### UNC

| Operation | Runs | File bytes scanned per run | Checks | Total ms | Metadata ms | Reopen ms | Identity and close ms | Verification share |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Count | 3 | 80,000,000 | 439 | 1,233.516 | 539.083 | 77.028 | 546.346 | 94.2% |
| Search | 3 | 80,000,000 | 440 | 1,242.194 | 538.115 | 78.988 | 546.654 | 93.9% |
| Count | 1 | 4,950,000,000 | 27,100 | 133,845.828 | 29,047.022 | 4,835.325 | 30,218.480 | 47.9% |
| Search | 1 | 4,950,000,000 | 27,169 | 66,597.518 | 28,544.079 | 4,854.645 | 29,006.431 | 93.7% |

The first 80 MB UNC count took 9,692 ms across two calls, including 1,221 ms in verification. The other two counts took 1,234 and 1,218 ms. The first 4.95 GB count took 27 calls and the search took 19. A short local UI probe overlapped part of the first large count. The large search spent 62.41 s in verification. The slower count spent 64.10 s there. Most of the elapsed gap was outside those checks. A separate repeat count followed the search and isolated UI comparison.

| Operation | Runs | File bytes scanned per run | Checks | Total ms | Metadata ms | Reopen ms | Identity and close ms | Verification share |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Count | 1 | 4,950,000,000 | 27,108 | 144,204.836 | 27,926.328 | 4,892.390 | 29,131.853 | 43.0% |

The repeat count used 29 calls. Verification took 61.95 s of 144.20 s.

#### Local disk

| Operation | Runs | File bytes scanned per run | Checks | Total ms | Metadata ms | Reopen ms | Identity and close ms | Verification share |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Count | 5 | 512,000 | 3 | 1.162 | 0.042 | 0.085 | 0.036 | 13.5% |
| Search | 5 | 512,000 | 3 | 1.168 | 0.039 | 0.078 | 0.036 | 12.8% |
| Count | 5 | 80,000,000 | 439 | 171.074 | 7.211 | 52.843 | 8.931 | 40.2% |
| Search | 5 | 80,000,000 | 440 | 175.255 | 7.429 | 54.069 | 9.123 | 39.7% |
| Count | 1 | 4,950,000,000 | 27,107 | 7,993.017 | 366.888 | 3,192.341 | 530.722 | 51.2% |
| Search | 1 | 4,950,000,000 | 27,169 | 7,744.934 | 357.347 | 3,137.501 | 521.455 | 51.9% |

Both large local scans took 19 calls. Local path opening dominated verification time. On UNC, metadata and identity plus close were much more expensive than reopening. The next diagnostic should separate data reads from other work outside verification, and identity capture from close. Preserve existing change detection in any comparison.

### Filter snapshot reuse

Two Release probes compiled the filter session and search request sources at `12a0ec3` and `36cc996`. Seven pairs used fresh processes in alternating order after MCP scanning paused. Each case warmed up six times. The table reports median per-operation elapsed time and calling-thread managed bytes allocated, with savings from median paired ratios. The first tail case ran eight operations per process. Repeated cases ran 1,000, 100 and 16 operations respectively as the match count increased.

The viewport case captures a display snapshot and selects the last 33 rows. Tail cases capture and clone twice and construct a scoped search request, checking the evaluated boundary and membership endpoints. The first tail case reapplies the filter before each timed operation, outside timing, to force publication. Repeated cases reuse unchanged membership. These component measurements exclude disk I/O, matching, WPF rendering and application startup.

| Matches | Operation | Before Âµs | After Âµs | Paired time saved | Before bytes | After bytes | Paired allocation saved |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1,000 | Viewport | 1.54 | 0.67 | 59.449% | 4,248 | 224 | 94.727% |
| 1,000 | Repeated tail | 8.83 | 3.04 | 65.640% | 24,376 | 4,096 | 83.197% |
| 1,000 | First tail | 3.04 | 3.49 | -11.111% | 24,376 | 8,144 | 66.590% |
| 100,000 | Viewport | 26.63 | 0.62 | 97.652% | 400,736 | 224 | 99.944% |
| 100,000 | Repeated tail | 124.85 | 3.17 | 97.468% | 2,006,025 | 4,096 | 99.796% |
| 100,000 | First tail | 146.88 | 63.02 | 58.017% | 2,006,267 | 404,850 | 79.827% |
| 1,000,000 | Viewport | 413.59 | 0.87 | 99.791% | 4,000,248 | 224 | 99.994% |
| 1,000,000 | Repeated tail | 1,852.59 | 2.46 | 99.867% | 20,004,376 | 4,096 | 99.980% |
| 1,000,000 | First tail | 1,544.66 | 437.82 | 71.021% | 20,004,376 | 4,004,144 | 79.984% |

The smallest first tail case took about 0.45 Âµs longer by median. At one million matches, first publication still allocates about 4 MB for the immutable copy. Repeated reads avoid allocating that copy again. This measures cumulative allocation per operation and does not establish peak memory or frame latency.

Local probes and raw results are under ignored `artifacts/measurements/mcp-evaluation/verify-36cc996/`. The isolated comparison uses `ui.jsonl`. The preliminary overlapping run is in `trial-ui.jsonl`. MCP samples including warmups are in `timings.jsonl`.

## Combining file verification and tracing reads, 17 December 2026

The control includes read tracing at `cedef6f`. The candidate uses the size and write time returned with Windows file identity on the freshly reopened path for a known snapshot. It checks the identity before accepting that metadata. Both variants verify every fill, including an early stop on a hit. Live observations and unknown identities keep the separate open-stream metadata check. The change removes a redundant query while keeping the same opportunities to detect replacement.

### Paired stdio measurements

Each workload ran in two sessions of seven alternating pairs on .NET 10 Release with SDK 10.0.404. Each run used a fresh sidecar, one untimed query of the same kind, then one timed request over stdio with tracing disabled. The primary was an absent-term UNC count. Search used the sparse literal from the mixed fixture. Calls checked EOF, exact evaluated bytes, matching lines and occurrences, ordered hit lines, retained excerpts, schemas, limits, text and structured parity, fixture metadata and clean shutdown. Each query completed in one call. The 80 MB files had 112,143 lines and three search hits. The 512 KB control had 763 lines and no hits. No sub-1 MB UNC log was available in the staged mixed set.

Times are control → candidate medians. Savings use the median of paired ratios, so they can differ from the change between medians. Negative savings mean a slowdown.

| Storage | File and scanned bytes | Operation | Session 1 ms | Saving | Session 2 ms | Saving |
|---|---:|---|---:|---:|---:|---:|
| UNC | 80,000,000 | Count | 1,065.48 → 656.54 | 37.5% | 1,095.23 → 666.52 | 39.7% |
| UNC | 80,000,000 | Search | 1,101.41 → 656.90 | 41.2% | 1,091.55 → 657.51 | 40.1% |
| Local | 80,000,000 | Count | 131.36 → 126.40 | 3.5% | 131.32 → 125.68 | 4.1% |
| Local | 80,000,000 | Search | 133.08 → 126.30 | 5.1% | 133.47 → 126.93 | 4.9% |
| Local | 512,000 | Count | 9.68 → 3.81 | 5.5% | 9.61 → 3.52 | 63.4% |
| Local | 512,000 | Search | 4.30 → 3.56 | 0.7% | 9.76 → 9.52 | -1.9% |

Both 80 MB UNC operations exceeded the 15% savings target in both sessions. The local 512 KB results clustered around 3–4 ms and 9–10 ms on both builds. The count percentage varied sharply between sessions, and the search regression in session two was below the absolute threshold. Treat these small-file results as a check for regressions.

### Full-file diagnostics

The in-process probe used a fixed catalog, the sparse marker for both operations and the verbose event listener. Each row is one complete 4,950,000,000-byte scan of 6,936,905 lines, including every continuation, with 148 matching lines and occurrences. Search also checked the ordered positions. Both storage locations used the same generated bytes. Returned bytes include the BOM probe and data read ahead of continuation boundaries. The read interval measures time awaiting the scanner’s stream reads, including task resumption. Other time includes setup, matching and continuation handling. The control ran count first and the candidate ran search first on each storage type.

| Storage | Build | Operation | Calls | Checks | Read calls | Returned bytes | Total s | Reading s | Separate metadata s | Reopen s | Identity and validation s | Close s | Other s |
|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| UNC | Control | Count | 26 | 27,107 | 18,904 | 4,955,278,286 | 127.88 | 62.82 | 27.81 | 4.82 | 28.56 | 0.54 | 3.33 |
| UNC | Control | Search | 19 | 27,169 | 18,884 | 4,950,000,003 | 66.48 | 0.94 | 28.54 | 4.74 | 28.44 | 0.53 | 3.28 |
| UNC | Candidate | Search | 25 | 27,168 | 18,904 | 4,955,145,637 | 121.63 | 83.65 | 0.00 | 4.79 | 29.30 | 0.54 | 3.35 |
| UNC | Candidate | Count | 19 | 27,107 | 18,884 | 4,950,000,003 | 37.70 | 0.92 | 0.00 | 4.59 | 28.47 | 0.52 | 3.21 |
| Local | Control | Count | 19 | 27,107 | 18,884 | 4,950,000,003 | 7.70 | 0.98 | 0.36 | 3.09 | 0.25 | 0.25 | 2.77 |
| Local | Control | Search | 19 | 27,169 | 18,884 | 4,950,000,003 | 7.82 | 1.00 | 0.36 | 3.13 | 0.25 | 0.25 | 2.83 |
| Local | Candidate | Search | 19 | 27,169 | 18,884 | 4,950,000,003 | 7.48 | 0.98 | 0.00 | 3.20 | 0.27 | 0.26 | 2.78 |
| Local | Candidate | Count | 19 | 27,107 | 18,884 | 4,950,000,003 | 7.58 | 1.01 | 0.00 | 3.23 | 0.26 | 0.26 | 2.82 |

On UNC, the first large scan in each process spent 62.82 s or 83.65 s waiting on reads. The following scan spent 0.94 s or 0.92 s there. The long wait moved from count to search when order reversed. This is consistent with a cache effect but the trace cannot separate server caching, network time, local caching and task scheduling. An extra five megabytes returned during the slow passes accounts for less than 0.11% of the file. The same pattern occurred on the 80 MB UNC diagnostic runs, where the first read phase took 1.04–1.12 s and the next took about 15 ms.

The separate metadata phase previously took about 28 s on the large UNC file. Combining it with the identity call left total verification near 34 s compared with 62 s previously. Closing handles took about half a second in each large UNC run. These individual runs in opposite orders measure where time went. Use the alternating stdio comparisons above to estimate improvements.

### Broader checks

The existing MCP evaluation client checked 81 scenarios on each build. Their result hashes, units, evaluated byte totals, limits and protocol schemas matched. The fixture set lacked 10- and 100-file UNC scopes. The two UNC indexed reads exceeded the harness line-length constraint. Four local scenarios crossed the timing threshold in the single comparison. The table shows two additional sessions of seven alternating pairs per scenario, plus the existing 16 MiB UNC absent-term count. The harness reports evaluated bytes for counts. Indexed reads and monitor initialization have no scan byte metric.

| Workflow | Source bytes | Evaluated bytes | Session 1 ms | Saving | Session 2 ms | Saving |
|---|---:|---:|---:|---:|---:|---:|
| local-100-count | 450,700 | 450,700 | 55.15 → 55.13 | 2.0% | 56.38 → 55.91 | 3.9% |
| local-multi-quantum-count | 9,437,184 | 9,437,184 | 63.42 → 60.76 | 3.4% | 63.42 → 60.25 | 4.9% |
| local-10-read-100 | 45,070 | n/a | 55.86 → 55.19 | 0.8% | 55.28 → 55.14 | 0.6% |
| local-100-monitor-initialize | 450,700 | n/a | 46.56 → 48.63 | -4.0% | 47.32 → 46.77 | 1.4% |
| unc-verification-count | 16,777,216 | 16,777,214 | 293.06 → 178.03 | 39.5% | 290.86 → 179.15 | 38.3% |

The four local timing flags did not recur in either session against the 10% and 5 ms threshold. The UTF-16 verification workload excludes the two-byte BOM. Its paired count savings exceeded the 15% target in both sessions.

### Decision and validation

Retain combined verification for known snapshot generations. Keep the existing verification cadence. The Release solution built with zero warnings and errors. All 46 focused tests and 2,819 non-interactive solution tests passed. Desktop tests were excluded. Mutation tests covered truncation, same-size edits, growth, replacement and a replacement restored immediately after the intermediate check. The last case rejected the file and issued no monitor handoff. The mixed UNC fixture hashes matched before and after the runs. The final Infrastructure DLL matched the candidate (SHA-256 prefix `166F577AB69D`).

The local raw files are in ignored `artifacts/measurements/mcp-evaluation/scan-3fff94a/`. The paired driver is `pairs.py`, with samples in `pairs.jsonl`. The instrumented probe is in `mcp/Program.cs`, with samples in `timings.jsonl`. The local controls were regenerated from the existing mixed fixture recipe. Filesystem cache state was uncontrolled.
