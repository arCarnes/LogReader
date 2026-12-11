# Large-log UNC evaluation

The large-log profile uses synthetic fixtures on a dedicated test share and byte-identical local copies. The 3.5 GiB fixture contains short entries and 10,000-character property dumps. The desktop workflow validated the generated offsets, full indexed dump text, and preview truncation, including when four same-share scan workers were ready and the fifth log was selected.

## Diagnostic baseline

One real WPF run on the dedicated share and the same Windows client. These samples characterize the fixture and identify time spent in the reader. The paired timing sessions use diagnostics disabled.

| Workflow | UNC | Local copy |
| --- | ---: | ---: |
| 3.5 GiB full index | 96.96 s | 9.44 s |
| Four-file batch, 1,472 MiB | 16.11 s | 2.38 s |
| Single-file first preview | 26.42 ms | 15.21 ms |
| Contended UNC preview | 23.41 ms | |
| Single-file indexed scrolling through full dumps | 122.98 ms | 125.39 ms |

The UNC single-file scan issued 57,344 managed data reads and spent 86.44 s awaiting them. It opened 897 scan handles across 896 turns. Opening and closing took 0.14 s in aggregate, and resume validation took 2.04 s, including reopen time. Newline scanning took 7.99 s, including 5.35 s across 1,613 index writes/remaps. Managed operation counts describe application work. Cache state was warm and uncontrolled.

## Read-size screening

The component runner measured the same 3.5 GiB scan once per read size, keeping the 4 MiB turn and reopen behavior. All three runs read 3,758,096,384 source bytes, opened 897 scan handles, and produced the same offset digest and full property dumps. Scan handles drained in every run.

| Requested read size | Full component scan | Time awaiting data reads | Managed data reads |
| --- | ---: | ---: | ---: |
| 64 KiB | 96.72 s | 86.75 s | 57,344 |
| 256 KiB | 57.65 s | 48.06 s | 14,336 |
| 1 MiB | 47.10 s | 37.26 s | 3,584 |

The 1 MiB result advances to the desktop comparison using a buffer rented for each active scan turn. The component runs establish a throughput lead. Desktop timings also cover preview priority, batch load, and scrolling.

The first desktop comparison stopped when the contention setup could race target index completion against preview publication. The revised recipe starts the target after the other workers enter the scan and verifies actual publication. A subsequent preliminary pair used a stale baseline DLL that matched the candidate reader and was discarded. The driver now verifies identical harness binaries and distinct runtime binaries before opening any fixtures for a comparison.

## Desktop comparison

The pooled 1 MiB candidate was rejected after five valid pairs in the first session. The observed median single-file index time fell from 96.92 s to 47.42 s. The observed median contended preview rose from 49.69 ms to 306.24 ms. Even if the remaining two pairs had favored the candidate, the seven-pair baseline preview median could be at most 178.11 ms and the candidate median could be at least 299.50 ms. This exceeds both the 10% and 16 ms protection limits, so the unneeded pairs were stopped. All five complete pairs agreed on exact outputs.

The pooled 256 KiB candidate was also rejected after five valid pairs. Median single-file indexing fell from 97.23 s to 58.28 s. Median scrolling through indexed dumps rose from 116.99 ms to 146.06 ms. The seven-pair baseline scroll median could be at most 120.95 ms, and the candidate median could be at least 139.96 ms. This exceeds both the 10% and 5 ms protection limits. All five complete pairs agreed on exact outputs.

The adaptive candidate used 1 MiB reads when an index scan had the UNC host to itself and 64 KiB reads during contention. Median single-file indexing fell from 97.09 s to 47.34 s, and median dense-dump scrolling rose from 118.02 ms to 148.26 ms. The run was interrupted after four pairs. A new fifth pair used the same preserved bundles and independently reverified fixtures. Artifact fingerprints and exact outputs matched. This rejection screen spans two time windows. Even the most favorable two additional pairs would leave the scroll median at or above 146.11 ms for the candidate and at or below 121.80 ms for the baseline. The adaptive prototype was held back on that guardrail. The focused reader, scheduler, and desktop smoke tests passed three times.

The viewport prototype read adjacent indexed lines in blocks of up to 256 KiB, with the existing full-line path for larger individual lines. The UTF-8 and UTF-16 tests covered dense dumps, an oversized line, and exact decoded text. A smaller staged UNC fixture provided fourteen indexed-scroll samples per variant across A/B and B/A orders with identical result digests. Dense scrolling had paired ratios of **1.100** and **1.050**. The direct 100-line fetch ratios were **0.768** and **0.996**. The viewport prototype was held back at screening.

Index writes and remapping accounted for 5.5% of the 3.5 GiB UNC diagnostic time, below the 15% threshold for trialing larger offset batches.

## Handle reuse

One paired WPF diagnostic of the 3.5 GiB fixture compared the existing reader with a scheduler that kept its lease and handle across uncontended turns. Both runs produced the same offsets, preview, and indexed text. Source bytes and data read counts matched, and all scan handles drained. The prototype reduced opens from 897 to 433. Full indexing moved from **97.36 s to 90.11 s**, a 7.4% improvement in this pair, below the 15% primary target. Short-row scrolling moved from 27.37 ms to 36.39 ms. The prototype was held back at screening.

The evaluation accepted no runtime optimization. The largest repeatable full-index gain came from larger reads, and subsequent trials showed why first preview and dense-dump scrolling need their own acceptance gates.

## Adaptive reads with handle reuse

A follow-up on December 10 compared the preserved adaptive build with adaptive reads plus scan handle reuse on the same UNC fixtures. The candidate kept its handle across 4 MiB scan turns while its priority stayed the same, no live work was queued, and the next progress update could wait. Each turn retained the existing file continuity checks and per-block yield checks. The two variants used identical reader and WPF harness binaries. One session used seven alternating-order pairs with fresh WPF processes and diagnostics disabled. The cache was warm and uncontrolled.

| UNC workflow | Adaptive median | Adaptive + reuse median | Median paired change | Faster pairs |
| --- | ---: | ---: | ---: | ---: |
| 3.5 GiB full index | 49.80 s | 49.73 s | −0.25 s (−0.5%) | 5/7 |
| Four-file batch full index | 14.80 s | 14.84 s | +0.03 s (+0.2%) | 2/7 |
| Indexed scrolling through 10,000-character lines, single file | 160.34 ms | 122.02 ms | −30.82 ms (−21.5%) | 6/7 |
| Indexed scrolling through 10,000-character lines, batch | 128.38 ms | 125.45 ms | −9.37 ms (−7.0%) | 5/7 |
| Preview while four scans were active | 78.86 ms | 120.12 ms | +66.06 ms | 3/7 |

Paired changes compare the two variants within each pair. Percentages use the median of the paired ratios. Contended preview slowed in four pairs, each by more than 30 ms. Its paired changes ranged from 98.07 ms faster to 136.99 ms slower. Exact offsets, preview publication, and indexed viewport text agreed in every pair, and every WPF process drained its owned work.

A separate diagnostic pair confirmed that the 3.5 GiB scan opened 298 handles with reuse versus 897 with adaptive reads alone. Both scans issued 3,584 data reads, ran 896 continuity checks, and closed every scan handle.

Time to a completed index was the primary measure for this follow-up. Handle reuse changed it by about half a percent on the large file and two-tenths of a percent on the batch. The earlier stock-to-adaptive comparison established the larger indexing gain. The largest median improvement within the direct comparison was in indexed scrolling. The combined code stayed in the prototype. The trial's Release build, 224 focused tests, two repeats of the three scheduling and reader regression tests, and four dedicated desktop smoke tests passed. Raw reports are in the local `large-unc-adaptive-handle-comparison-01` run.

## Completed-file thumb and wheel scrolling

The December 11 comparison ran all six variant orders in one batch with 18 fresh desktop processes. It used the same synthetic UNC files with warm, uncontrolled caches. The fixture hashes passed before and after the batch. Every process verified the exact index offsets and the expected indexed text. There were no native gesture retries or flagged thumb reversals in the 180 drags. The earlier pilot rounds are separate from these results.

| Workflow | Current reader | Adaptive reads | Adaptive reads + handle reuse |
| --- | ---: | ---: | ---: |
| 3.5 GiB full index, median | 101.60 s | 49.19 s | 49.26 s |
| Four-file batch full index, median | 16.53 s | 14.82 s | 14.82 s |
| Contended preview, median | 47.60 ms | 47.93 ms | 48.05 ms |
| Jump into long lines on the 3.5 GiB file, median | 126.81 ms | 140.46 ms | 119.32 ms |
| Jump into long lines after the four-file batch, median | 113.48 ms | 125.22 ms | 120.54 ms |
| Thumb input to WPF render, p95 | 29.30 ms | 29.54 ms | 28.69 ms |
| Visible text updates during a 100-position drag, median | 38 | 38 | 36 |
| Longest gap between text updates during a drag, median / p95 | 93.05 / 176.86 ms | 89.69 / 173.77 ms | 129.73 / 226.34 ms |
| Release to final rows, median / p95 | 85.30 / 117.82 ms | 90.02 / 147.63 ms | 90.90 / 138.75 ms |

Adaptive reads finished the 3.5 GiB index faster in all six rounds, with a median paired saving of 52.73 seconds. Handle reuse saved another 28 ms at the paired median. Adaptive reads also improved batch completion by a paired median of 1.75 seconds.

Each variant ran 60 drags. In the corresponding-iteration comparisons, neither adaptive variant increased the per-drag thumb input-to-render p95 or the longest thumb-motion gap by more than 30 ms versus stock. Adaptive reads alone extended the longest gap **between text updates** by over 30 ms in 12 of 60 drags and the release-to-final-rows time in 13 of 60. Adding handle reuse extended the longest text gap versus adaptive alone by a paired median of 28.85 ms, with 29 of 60 exceeding 30 ms. The same reuse build improved the isolated long-line jump by 17.38 ms at the paired median versus adaptive alone.

For the spaced wheel sequence, the adaptive build took 0.29 ms less at the median of 60 matched ticks, with zero ticks more than 30 ms slower. In the rapid sequences, WPF routed a median of two wheel events from ten injections in all three variants. The raw traces and paired summaries are in the local `large-unc-native-gesture-full-20261211-002823` run.

## Validation

The retained Release solution built successfully. All **2,737** service-safe tests and all **four** dedicated UNC desktop smoke tests passed. The full desktop lane passed eight tests and failed eight in launcher and input-desktop scenarios. Building and running the original revision, `3a1e2df`, in an isolated directory reproduced the exact same eight failing test cases. The original revision passed six desktop tests.

## Two-session adaptive-read recheck

The comparison ran seven matched pairs in each of two sessions on the staged large-log fixtures. The Release bundles differed only in the WeezTail application DLL. All 28 reports agreed on paired exact results, used the expected binaries, and drained their owned work. The staged fixtures passed hash verification.

| Workflow | Session 1, 64 KiB → adaptive | Session 2, 64 KiB → adaptive |
| --- | ---: | ---: |
| Index the 3.5 GiB UNC log | 102.89 s → 49.59 s | 105.34 s → 50.18 s |
| Jump to long lines in the 3.5 GiB UNC log | 122.37 ms → 144.92 ms | 121.65 ms → 140.83 ms |
| Publish the UNC preview under contention | 51.33 ms → 109.26 ms | 52.23 ms → 51.75 ms |

The paired median indexing ratios were 0.481 and 0.474, below the 0.85 target in both sessions. The single-file UNC scroll exceeded the 5 ms and 10% limits in both sessions. The contended UNC preview exceeded the 16 ms and 10% limits in session 1. The local single-file scroll also exceeded its limits in session 2. The recheck initially kept production indexing at 64 KiB. Adaptive reads are now enabled for interactive UNC indexing. The raw reports and gate results are in the local `large-unc-review-c258f960` run.
