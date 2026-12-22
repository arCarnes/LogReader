# Byte-offset migration baseline

## Execution checkpoint

The navigation branch uses the `4e71f2d` runtime behavior as its baseline. B0.1 is recorded in `5b926ed`, B0.2 in `22ca200`, and the B0.3 oracle and protocol checkpoint in `173a5e3`. All twelve desktop baseline cases ran on the frozen WPF binary. The frozen diagnostics exercise the legacy reader. B1 implementation has begun independently of the frozen run.

## Framing oracle

`byte-framing-baseline` generates 34 synthetic fixtures by writing known text and delimiter bytes as separate segments. It records the start, content end, next start and text hash for each row. It checks both legacy builders, including suspension at 64 KiB, against the generated row starts, next starts, physical counts, decoded text and decodable extent. The indexed API exposes the next start and decoded text used in the comparison. It has no separate content-end field.

The first comparison found zero disagreements. The fixtures include UTF-8, Windows-1252, UTF-16 LE and BE, empty and BOM-only content, explicit overrides, odd UTF-16 EOF, adjacent empty rows, mixed delimiters, split CRLF, a 10,000-character row and a row larger than 1 MiB. `InteractiveLogReaderTests.LegacyBuildersAgreeWithGeneratedRowBoundariesAndText` reuses the same oracle.

The `prepare-byte-matrix` recipe generates paired copies at 768 KiB, 64 MiB, 1,280 MiB, 3.5 GiB and 4.9 GB, with a second 64 MiB UTF-16 BE fixture. It preserves short, medium, long and 10,000-character rows, dense long rows near EOF and an unfinished final row. Generated offset digests and long-row witnesses include rows crossing 2 and 4 GiB where the extent permits. The baseline harnesses check those digests and full witness text separately from the open and search intervals.

The private matrix manifest is `artifacts/byte-baseline-b03/matrix/manifest.private.json`, SHA-256 `7bd16b80f33305abc165d286e08bdeeb0c3f4f25368a5f3b7c06949c32096991`. Generation verified that each UNC file matched its local control by size and content hash. Desktop reports use the name `wpf-<storage>-<fixture>.json` in the evidence root.

## MCP protocol capture

`mcp-contract-baseline` runs the published MCP executable in a fresh portable directory with two synthetic configured files. It records all eleven advertised schemas, representative envelopes, SHA-256 identities for the binaries and input fixtures, and process measurements. It exercises cold and warm physical reads, both anchors, an out-of-range read, discovery, search with context, count, both continuation tools, ordinary monitor start and poll, an appended match, snapshot handoff, and release. The larger fixture crosses the existing per-call scan budget to exercise both continuation tools.

The protocol client checks structured/text parity on each call and a clean exit when stdin closes. The capture normalizes volatile identifiers and hashes line text. The frozen run captured 19 responses for all eleven tools. Keep the synthetic fixture data and normalized reports in the local evidence directory. Record individual contract differences in B6 after excluding timestamps, performance counters and other fields that describe the execution rather than the result.

## Frozen build and protocol evidence

The local evidence root is `artifacts/byte-baseline-b03`. The frozen Core and WPF harness copies are under `frozen/core` and `frozen/wpf`. The published MCP executable is under `mcp-publish`. The path-free reports reside in `frozen` alongside the harness copies. Build SDK was .NET 10.0.404. The focused framing, index-encoding and MCP contract lane passed 100 tests. The separate published-executable stdio smoke test passed against the isolated portable deployment.

| Relative evidence path | SHA-256 |
| --- | --- |
| `frozen/core/LogReader.Core.Tests.dll` | `0a7aa0d70979602c99e35ba983837673b36d3a51cc69f4fcbef71921f47b7c0c` |
| `frozen/core/LogReader.Core.dll` | `83ad78abb9b7dfaaceb527017fa709a50dccc3523d0b3f2af328b97f20be0c16` |
| `frozen/core/LogReader.Infrastructure.dll` | `d80de193cc609c2849e6cc38e0910b7139b31bb3ba2ba7e9b1a40cd789fbecee` |
| `frozen/wpf/LogReader.Tests.dll` | `7efd1f76697cb8fbcbedb6f4426d0f02b592edff0130d2296edfa564ac999d1f` |
| `frozen/wpf/WeezTail.dll` | `1b218452213d064f35a7a3c1516458d48753458bb4da5930c65fb948d197c7ba` |
| `mcp-publish/WeezTail.Mcp.dll` | `d39379c3d5ad2f4e9bb20550e75ec8fc1e99f1df426fd5504ce1d29663ff05c3` |
| `frozen/framing.json` | `458f147b78be4f68783463c0f6bdece498fb5fe987070f074aea60be6f3d2168` |
| `frozen/mcp-contract.json` | `bd096ea987ebaddadd58110f9d988caa69dbf6205b1e02d742aad33e9960558d` |
| `frozen/matrix-evidence.json` | `aa45bfb4bacc691c448465362c7d2807934a06b1f5f3a8a63254308d56f99153` |

## Frozen desktop observations

The rows below show elapsed milliseconds from open through the observed frame or readiness notification. They include diagnostics and uncontrolled cache state after fixture verification. Use the reports for I/O evidence. The cutover latency gates require fresh, alternating runs with the diagnostics disabled.

| Storage | Fixture | Bytes | First frame ms | Search ready ms | First jump frame ms |
| --- | --- | ---: | ---: | ---: | ---: |
| Local | Small | 786,432 | 209.4 | 305.1 | 381.6 |
| Local | Medium | 67,108,864 | 260.6 | 347.4 | 431.6 |
| Local | UTF-16 BE | 67,108,864 | 272.0 | 358.9 | 443.8 |
| Local | Over 1 GiB | 1,342,177,280 | 281.9 | 625.4 | 731.8 |
| Local | 3.5 GiB | 3,758,096,384 | 287.4 | 1,382.1 | 1,482.5 |
| Local | Near 5 GB | 4,900,000,000 | 254.5 | 1,583.9 | 1,673.0 |
| UNC | Small | 786,432 | 205.2 | 302.4 | 407.5 |
| UNC | Medium | 67,108,864 | 278.2 | 371.2 | 536.9 |
| UNC | UTF-16 BE | 67,108,864 | 268.5 | 357.9 | 508.6 |
| UNC | Over 1 GiB | 1,342,177,280 | 279.9 | 798.8 | 981.3 |
| UNC | 3.5 GiB | 3,758,096,384 | 258.0 | 1,970.5 | 2,167.4 |
| UNC | Near 5 GB | 4,900,000,000 | 278.9 | 2,614.4 | 2,846.4 |

In every case the index read the full payload and the separately attributed no-hit search read the full file extent. The UTF-16 index payload was two bytes smaller than the file due to the preamble. All twelve cases verified the generated offset digest and long-row witnesses, observed zero payload bytes in three idle polls, and drained indexed cache storage and tracked work. Local append runs read 32 new bytes for UTF-8 or 64 for UTF-16 BE before rendering the new row. The Core intentional-build check in B0.2 independently confirmed that a plain legacy build is recorded.

## Reproduction

Build the Core and WPF harnesses in Release. Use a fresh local evidence directory. For paired UNC fixtures supply an approved test directory below the share root. The command creates a unique child directory there. Keep the private manifest with the fixture paths outside Git.

```powershell
$core = 'LogReader/LogReader.Core.Tests/UncPerformanceHarness'
$wpf = 'LogReader/LogReader.Tests/UncPerformanceHarness'
dotnet run -c Release --project $core -- byte-framing-baseline <new-local-framing-report>
dotnet publish LogReader/LogReader.Mcp/LogReader.Mcp.csproj -c Release -o <new-local-mcp-publish-directory>
dotnet run -c Release --project $core -- mcp-contract-baseline <published-executable> <new-local-contract-report>
dotnet run -c Release --project $core -- prepare-byte-matrix <new-local-fixture-directory> <approved-unc-test-directory>
dotnet run -c Release --project $core -- byte-baseline <private-manifest> local:byte-near-5gb <new-local-report>
dotnet run -c Release --project $wpf -- ui-byte-baseline <private-manifest> unc:byte-near-5gb <new-local-report>
```

The baseline diagnostics include accounting overhead. Use their byte ranges and work counters as I/O evidence and the timing workflows for latency comparisons. The B7 comparison uses two sessions of seven alternating baseline/candidate pairs with identical fixture hashes and separate binaries. The large UNC arbitrary-jump gate remains a minimum 50% median improvement in each session. Investigate a median regression exceeding both 10% and 5 ms, using 16 ms for first content. The I/O and correctness gates remain as written in the plan.
