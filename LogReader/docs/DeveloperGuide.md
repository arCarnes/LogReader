# WeezTail Developer Guide

Last updated: 2026-11-19

This guide is for contributors working on the main WeezTail product in `LogReader/`. If you want end-user workflows inside the app, use the [User Guide](./UserGuide.md).

> Naming note: the product is branded **WeezTail** (window title, executable, installer, and user data folder), but the source tree keeps its original `LogReader` identity — the `LogReader/` folder, `LogReader.sln`, the `LogReader.*` projects, and the `LogReader.*` C# namespaces are intentionally unchanged.

## Working Directories

- Repo root: the folder that contains both `LogReader/` and `LogGenerator/`
- Product root: `LogReader/`
- Commands below assume you are in the product root unless noted otherwise

From the repo root, enter the product root with:

```powershell
Set-Location .\LogReader
```

The peer `..\LogGenerator` folder is an internal developer utility and is documented separately in [LogGenerator README](../../LogGenerator/README.md).

## Solution Layout

```text
LogReader.sln
|- LogReader.Core            (net10.0, models + interfaces)
|- LogReader.Infrastructure  (net10.0, services + repositories)
|- LogReader.Mcp             (net10.0, WeezTail.Mcp.exe + MCP stdio composition)
|- LogReader.App             (net10.0-windows, WPF UI)
|- LogReader.Testing         (net10.0, shared test fakes + utilities)
|- LogReader.Core.Tests      (net10.0, core + infrastructure xUnit)
`- LogReader.Tests           (net10.0-windows, app shell + WPF xUnit)
```

Dependency graph:

```text
LogReader.Infrastructure -> LogReader.Core
LogReader.Mcp -> LogReader.Infrastructure + LogReader.Core
LogReader.App -> LogReader.Infrastructure + LogReader.Core
LogReader.Testing -> LogReader.Infrastructure + LogReader.Core
LogReader.Core.Tests -> LogReader.Mcp + LogReader.Infrastructure + LogReader.Core + LogReader.Testing
LogReader.Tests -> LogReader.App + LogReader.Mcp + LogReader.Infrastructure + LogReader.Core + LogReader.Testing
```

## Prerequisites

- Windows, because the app and UI tests target WPF
- .NET 10 SDK selected by the repository-root `global.json`, which specifies the minimum patch in its feature band and disables previews
- Visual Studio 2026 (18.0 or later) for .NET 10 IDE development; the SDK CLI is sufficient for managed builds
- WiX Toolset SDK packages restore through the `LogReader.Setup` project when building the MSI package
- Visual Studio 2022 C++ x64 build tools and the Windows SDK for the statically linked native MSI custom actions

## Build, Test, Run

Confirm `dotnet --version` resolves the SDK selected by `global.json`. If using a user-local SDK installation, prepend its directory to the current shell PATH and set `DOTNET_ROOT` to that directory before running builds or packaging.

From the repo root:

```powershell
Set-Location .\LogReader
```

From the product root, use this repo's normal validation flow:

```powershell
dotnet clean LogReader.sln -m:1
dotnet build LogReader.sln -m:1
dotnet test LogReader.sln --filter "Category!=InteractiveDesktop"
```

Run those as separate blocking steps and in that exact order.

For focused test loops, you can still target individual suites:

```powershell
dotnet test LogReader.Tests\LogReader.Tests.csproj --framework net10.0-windows
dotnet test LogReader.Core.Tests\LogReader.Core.Tests.csproj
```

Launch the app from source with:

```powershell
dotnet run --project LogReader.App\LogReader.App.csproj
```

Notes:

- The standard validation flow is `clean`, then `build`, then `test` as three separate blocking steps in that order.
- Builds and tests restore as needed. The packaging scripts also perform their own explicit restore steps.
- If the app process is running, builds can fail because output files are locked.
- Use `-m:1` for solution clean and build. The current WPF and test project graph is more reliable with serial MSBuild nodes.
- Run `dotnet restore LogReader.sln` before the first build on a machine, after package changes, or before packaging if restore state is missing.
- `LogReader.Tests` targets `net10.0-windows` only.
- `LogReader.Core.Tests` and `LogReader.Testing` target `net10.0`.
- Debug builds of `LogReader.App` run `StopRunningDebugAppInstance.ps1` before build to stop a currently running debug copy of the app.
- Debug builds write a `WeezTail.install.json` beside the built app that points storage at `LogReader/.dev-storage/WeezTail`.

### Service-safe and interactive desktop test lanes

Normal CI and service-hosted test runners must explicitly exclude `Category=InteractiveDesktop`:

```powershell
# From the product root, after building:
dotnet test LogReader.sln -c Release --no-build --no-restore -m:1 --filter "Category!=InteractiveDesktop"
```

This excludes the real launcher message-box smoke test, `LauncherTests.Desktop_ShowsDeploymentErrorAndReturnsFailure`. It is excluded coverage, not a passing or skipped UI verification. The normal CI job records this exclusion in its logs and job summary, and uploads its TRX results. Deployment error messages, failure exit codes, and process-start failures remain covered through the launcher's internal error-reporting seam, without opening a dialog. Process-launch success and MCP stdio/lifetime tests also remain in the normal lane.

Run actual dialog verification separately, from the repository root:

```powershell
dotnet build LogReader/LogReader.sln -c Release -m:1
./.github/scripts/Invoke-InteractiveDesktopTests.ps1
```

The script selects only `Category=InteractiveDesktop`, writes results under ignored `artifacts/test-results/interactive-desktop/`, and rejects zero executed tests, failures, or skips. The test requires an interactive user session outside session 0 and verifies that its thread's desktop is receiving input before launching the dialog. An unavailable desktop fails with instructions; the test never silently returns or skips. Direct unfiltered test runs include the smoke test and therefore also require a desktop.

For GitHub Actions, manually dispatch **Interactive desktop smoke tests** on a trusted ref. Configure a Windows x64 self-hosted runner with PowerShell 7 and the `interactive-desktop` label, start `run.cmd` from a logged-in, unlocked user session, and keep that session available for the job. Do not run this runner as a Windows service. The workflow serializes desktop jobs, uses read-only repository permissions, and uploads TRX evidence. It intentionally has no pull-request trigger: only execute trusted code on this runner. Runner registration and session setup are operator tasks; the repository workflow does not provision a machine or bypass Windows desktop isolation.

References: [Windows interactive services](https://learn.microsoft.com/en-us/windows/win32/services/interactive-services), [desktop input-state check](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getuserobjectinformationw), [GitHub runner service configuration](https://docs.github.com/en/actions/how-tos/manage-runners/self-hosted-runners/configure-the-application?platform=windows).

## Test Layout

- `LogReader.Core.Tests/` physically owns the non-WPF tests for `LogReader.Core` and `LogReader.Infrastructure`. If a test can run on plain `net10.0`, put it here.
- `LogReader.Tests/` physically owns the WPF- and shell-facing tests for `LogReader.App`, including UI-only doubles such as `UiTestDoubles.cs`.
- `LogReader.Testing/` is the shared support library for reusable non-WPF fakes and test utilities. Shared stubs now live in `LogReader.Testing/Stubs.cs`, and repository JSON assertions live in `LogReader.Testing/JsonRepositoryAssertions.cs`.
- MCP server cancellation tests send `notifications/cancelled` for an explicit request ID after backend readiness, then assert both caller and backend cancellation. The SDK client's local token path can complete without emitting that notification on .NET 10; these tests exercise the server wire contract directly.
- Prefer `LogReader.Testing/` for reusable helpers that stay free of `System.Windows` and other app-shell-only dependencies. Keep a helper local to one suite when it is tightly coupled to that suite or needs WPF types.
- Do not reintroduce linked source files between the test projects. Each suite should own its tests in its own directory tree.

Parallel test execution note:

- No custom output-path isolation is configured today because each project already writes to its own project-scoped `bin/` and `obj/` folders.
- If the team revisits parallel test execution later, validate test-host and WPF behavior first before adding custom `BaseOutputPath` or `BaseIntermediateOutputPath` overrides.

## Versioning

- Version metadata is centralized in `Directory.Build.props`; the UI, MCP server, application libraries, launcher executables, shared launcher library and MSI all use it. Annotated release tags use `v<version>`.
- Build launchers from the same source/version as the application. Preserve source SHA provenance in informational versions. Their maintenance ZIP ships with the application release.
- MSI release versions must use exactly three version fields and advance one of those fields for each released MSI artifact. Rebuilding a released version can create a different MSI `ProductCode`, so the installer detects same-version related products and blocks them instead of allowing duplicate installed products.

## Dashboard loading

Dashboard loads publish stable tab placeholders while dashboard-scoped file sessions open and verify a captured extent. The selected tab reads a viewport of at most 1 MiB plus encoding and continuity probes. Each session retains at most 1 MiB of raw pages, with an 8 MiB cache ceiling across the registry. Selected tabs can navigate as soon as the source is readable. The scrollbar maps to byte positions and wheel input steps across row boundaries. An explicit physical-line lookup may count forward on demand.

The shared session scheduler prioritizes visible window requests and foreground opens. Dashboard admission allows at most 24 operations globally, four per UNC host and share, two per local root and one for unknown paths. Background work can admit one item at a time. Each multi-file search/filter batch uses the same topology bounds with a global cap of 32. Mapped drives use their reported path topology. Work holds admission until the underlying file operation completes, including when its caller cancels a blocked OS operation.

Disk search and filter evaluate their captured extent in one pass. Search results carry both the verified source byte range and the physical ordinal when known. A filter builds an immutable membership map during its scan and uses display ranks to resolve visible rows. Maps have an 8 MiB per-map ceiling and a 128 MiB aggregate ceiling across active and retained scopes. A compatible append re-evaluates the last mutable membership block and any new blocks. Stored filters keep raw rows hidden during restore, and dashboard unload clears filter and recent-tab state.

Filtered paging limits each window to 1 MiB. Reverse paging measures coverage before the current display rank. Neighboring scroll requests can reuse dense pages within the existing cache budget and sparse rows from the same validated window. Explicit search navigation verifies an oversized hit against the whole source row and reveals its match in a bounded fragment using the effective encoding. Resize preserves the fragment's visible interval. Arrow movement can page through fragments while the caret and clipboard selection retain the owning row. A verified terminator-only append keeps the hit navigable and selects the current row extent. Filtered selection projection uses the applied window's display ranks. Explicit ordinal targets still consult the filter map. Filtered copy streams each touched dense block once and validates the source before clipboard publication.

MCP disk admission is independent of the UI: eight operations globally per process, four per UNC host/share, two per local root and one for unknown paths. Two heavy requests and two-file search/count lookahead remain separate bounds; a single search can overlap two UNC files. Multiple shares on the same host share its four slots, and a blocked group does not reserve global capacity. Detached OS probes keep their slot until actual completion. These limits are process-local and do not coordinate separate MCP clients or the UI. Validation, UNC timings and the measured local-count tradeoff are recorded in [MCP admission measurements](McpAdmissionMeasurements.md).

Dashboard progress reports ready, settled and failed file counts with immediate initial and terminal updates. A loading dashboard has a spinner beside its name. Background completion fades its row once when at least one file is usable and all files have settled. Scope, selection, and row order survive completion. Windows animation preferences govern the cue. Shutdown cancels scope subscribers, drains owned work, and releases file handles and page caches.

### Reviewing captured byte extents

The desktop workspace created by `AppCompositionBuilder` shares byte sources and a bounded window cache across tabs. Each tab keeps its own viewport, filter map and selection. Filters navigate by display rank. Physical ordinals are supplied when established by an explicit lookup, scan or a known boundary. MCP exact reads use separate sparse checkpoints.

Byte snapshots bind file identity, encoding and a captured extent. Validation checks bounded prefix and suffix evidence. A compatible append advances from the last stable boundary, including split delimiters and partial characters. Replacement and truncation discard old byte positions. A same-size in-place rewrite outside the bounded samples is unsupported. Timestamps alone never schedule a historical scan.

### Reviewing append-only indexing

The supported indexed APIs assume append-only writes on both local and UNC paths. The public view-model constructors also retain indexed behavior for callers supplying `ILogReaderService`. The historical UI harness exercises that compatibility path. A same-size rewrite that preserves file identity and both byte samples can leave stale line offsets if it moves a newline.

UNC metadata can report a different last-write time even when the bytes are unchanged. The previous implementation hashed every block and reread the entire scanned prefix on a same-size timestamp change. Repeated changes could restart verification before the index advanced. Do not reintroduce per-block hashing to detect unsampled edits. A timestamp change alone must never trigger a rescan of previously indexed data or restart the build.

When reviewing [`InteractiveIndexBuild.ResumeAsync`](../LogReader.Infrastructure/Services/ChunkedLogReaderService.Interactive.cs), check these behaviors against [`InteractiveLogReaderTests`](../LogReader.Core.Tests/InteractiveLogReaderTests.cs).

- On resume, verify file identity, the original scan extent, and up to 64 bytes at the start. If length or write time changes, also compare up to 64 bytes at the last scan boundary.
- Preserve progress through repeated timestamp changes when the checks pass. Appends leave the original scan extent unchanged.
- Restart within the retry limit on replacement, truncation below the captured extent, or a mismatch in a checked sample.

The recent-line preview validates the current path once after decoding. It checks file identity, the captured length, and the prefix and end samples. The empty or BOM-only case checks the same evidence available for its extent. A change in last-write time alone does not suppress the preview.

## MCP consistency validation

`read_recent_logs` uses a bounded backward window for recent lines. `read_log_lines` with `anchor: "end"` returns recent physical lines and an exact total. A cold request counts the captured file in one forward pass and keeps bounded sparse checkpoints for warm reads. For observation over time, `start_log_monitor` captures the current ends of up to 100 deduplicated physical files. Use the latest returned cursor to poll with `poll_log_monitor` or release the observation with `stop_log_monitor`. `start_log_monitor_from_snapshot` can begin an explicitly requested observation from a verified handoff cursor. See the [MCP server guide](McpLogServerGuide.md) for predicates, replay and selected-date binding.

Run the harness under PowerShell 7 against a fresh local publish. For the larger fixtures, repeat with `-FileCount 10` and `-FileCount 100`.

```powershell
.\packaging\scripts\Measure-McpLogServer.ps1 -ExecutablePath .\artifacts\publish\Portable\WeezTail.Mcp.exe -FileCount 1 -LinesPerFile 250 -IncludeStatistics -IncludeMonitorConsistency
```

`-IncludeMonitorConsistency` checks deduplication of configured paths, idle and matching polls, replay, fairness under sustained appends, completion of the original search extent after an append, explicit handoff, and release. Report schema version 10 records per-poll coverage and backlog, scan and response bytes, latency, memory, artifact hashes and schema checks. For an authorized existing network test directory, add `-LogDirectoryRoot <absolute test root>`. The harness creates and retains dedicated synthetic run directories inside that root. It accepts both framework-dependent builds and packaged single-file executables. The cancellation probe checks that the transport remains responsive. Gated tests cover cancellation, rollback and drain, and the smoke test checks clean process exit after stdin closes.

Build before tests with `-p:UseSharedCompilation=false` when compiler-server startup is unavailable. Run focused monitor/lifecycle/handoff suites three times, then the full solution with `Category!=InteractiveDesktop`. Run `.github/scripts/Invoke-InteractiveDesktopTests.ps1` separately; unavailable access or zero tests must fail that lane. [Consistency performance evidence](McpToolConsistencyMeasurements.md) records actual local and real UNC runs at 1/10/100 files, separately from controlled UNC contention tests.

## Dashboard tailing

- Loaded dashboards outside the current scope poll every 30 seconds, including when the window is unfocused or minimized. Their committed byte snapshots and active tail filters continue updating. The selected viewport refreshes on activation.
- Current-scope selected tabs poll every 250 ms when restored and every 5 seconds when minimized. Other visible tabs poll every 2 seconds in the foreground and every 15 seconds when unfocused or minimized.
- Shared files use the fastest interval requested by their remaining clients. Hidden Ad Hoc tabs and excluded tabs in the current scope remain suspended. Closing or unloading a dashboard releases its tail requests.

## Release Publish

WeezTail now has one primary release packaging flow from the product root:

Publish all release artifacts:

```powershell
.\packaging\Publish-All.ps1
```

Supporting per-artifact scripts are available under `packaging\scripts`:

Portable package:

```powershell
.\packaging\scripts\Publish-Portable.ps1
```

AppData ZIP package (also suitable for shared drives):

```powershell
.\packaging\scripts\Publish-Portable.ps1 -StorageMode LocalAppData
```

MSI package:

```powershell
.\packaging\scripts\Build-Msi.ps1
```

Packaging notes:

- All official packages target `win-x64`
- All official packages are self-contained
- Portable output is written to `artifacts\publish\Portable`
- Portable release zip is written to `artifacts\publish\WeezTail-<version>-portable-win-x64.zip`
- AppData output is written to `artifacts\publish\AppData`; its ZIP is `artifacts\publish\WeezTail-<version>-appdata-win-x64.zip`
- Shared deployment output is written to `artifacts\publish\Shared`; its ZIP is `WeezTail-<version>-shared-win-x64.zip`, containing both stable launchers, `current.json`, and the validated AppData payload beneath `releases/<version>`.
- Launcher maintenance output is written to `artifacts\publish\Launchers`; its ZIP is `WeezTail-<version>-launchers-win-x64.zip`, containing both launchers and `current.example.json`. Build only launchers with `packaging/scripts/Publish-Launchers.ps1`. The example pointer contains the same application version.
- `Publish-All.ps1` builds the application and launchers locally and produces five downloads: portable, AppData, shared and launcher maintenance ZIPs, plus MSI. All use the version in `Directory.Build.props`; packaging does not resolve a prerequisite GitHub release.
- The shared ZIP copies the locally built launcher executables unchanged and generates `current.json` from the application version.
- Generated `artifacts\publish\application-release-evidence.json` records the application version/tag, source commit, asset hashes and launcher executable hashes. `launcher-build-evidence.json` records that same version/tag/source and the maintenance ZIP hash. Dirty local builds are marked in evidence and must not be published.
- `LogReader.Launcher` owns release resolution; `LogReader.Launcher.Desktop` is the GUI entrypoint and `LogReader.Launcher.Mcp` supervises MCP stdio and child lifetime. `LogReader.Launcher.TestHost` is a process-test fixture and is never packaged.
- Shared packaging runs `Test-SharedArtifactValidation.ps1` and validates directory and ZIP layouts with `Validate-SharedArtifact.ps1`.
- `Test-LauncherReleaseValidation.ps1` checks unified build and executable metadata, source provenance, shared pointer generation, byte identity and unsafe archive rejection. It runs in CI after the solution build.
- Follow the Installation Guide's shared-release promotion procedure. Upload complete version directories before replacing the pointer; the complete shared ZIP is for initial setup, not extraction over a live deployment.
- MSI payload publish output is written to `artifacts\publish\WeezTail.MsiPayload`
- MSI build output is written to `artifacts\installer`
- Native MSI action outputs and dependency inspection are written to `artifacts\installer-actions`
- The WiX installer project lives in `LogReader.Setup/` and is not included in `LogReader.sln`
- ZIP packaging publishes `WeezTail.exe` and `WeezTail.Mcp.exe`, then copies the matching `Portable.WeezTail.install.json` or `AppData.WeezTail.install.json` template beside them
- `packaging/scripts/Test-ZipArtifactValidation.ps1` checks both valid layouts and rejection of mismatched modes or AppData cache entries; `Publish-All.ps1` runs these fixtures.
- ZIP packaging validates both directories and ZIPs against the selected storage mode. Portable requires `Data` and `Cache`; AppData allows only the two executables and install config. Both reject debug symbols. Validate AppData with `Validate-PortableArtifact.ps1 -StorageMode LocalAppData`.
- Portable packaging runs `packaging/scripts/Test-McpStdioArtifact.ps1` against the published `WeezTail.Mcp.exe`. The smoke verifies the twelve-tool surface, checks readiness with `server_status`, exercises argument and tool errors, and requires protocol-only stdout and a clean exit after stdin closes. AppData, shared, and MSI packaging use artifact checks because running those payloads would consult the Windows user's saved storage.
- MSI packaging publishes both executables and copies `packaging/Msi.WeezTail.install.json` beside them
- MSI packaging builds an x64 native action DLL with a statically linked CRT, validates its imports/exports, and runs JSON, migration, consent, cleanup, rollback, interruption-recovery, locked-file, and path-safety fixtures without a script host
- MSI packaging runs `packaging/scripts/Validate-MsiIdentity.ps1` after build to confirm identity/version guards plus compiled action types, hidden action data, upgrade rollback boundaries, and transactional cleanup ordering in the MSI tables.
- MSI packaging runs `packaging/scripts/Validate-MsiShortcuts.ps1` after build to confirm per-user non-advertised shortcut rows and HKCU shortcut component key paths.

Troubleshooting MSI install failures:

```powershell
msiexec /i .\artifacts\installer\WeezTail.Setup.msi /l*v! .\artifacts\installer\WeezTail.Setup.install.log
```

Search the resulting log for `Return value 3`. Storage-folder selection now happens in the app on first launch rather than in the installer.

## Architecture Summary

WeezTail uses a layered architecture with MVVM in the app project:

- `LogReader.Core`: models, enums, and interfaces
- `LogReader.Infrastructure`: service and repository implementations
- `LogReader.Mcp`: dedicated `WeezTail.Mcp.exe`, WPF-free stdio transport, fixed tool registration, and headless query composition
- `LogReader.App`: views, viewmodels, converters, and startup wiring
- `LogReader.Testing`: shared test fakes and utilities for the test projects

Desktop startup remains code-wired rather than container-driven and uses the generated WPF entry point. Its composition is split across:

- `LogReader.App/App.xaml.cs`: WPF entry point, exception handling, and cleanup
- `LogReader.App/Services/AppStartupRunner.cs`: single-instance gating, storage readiness, persisted-state recovery, and startup error flow
- `LogReader.App/Services/AppBootstrapper.cs`: composition initialization
- `LogReader.App/Services/AppCompositionBuilder.cs`: concrete repository and service graph construction

## Startup Flow

- `SingleInstanceCoordinator` prevents a second app instance for the same Windows user. A second launch shows an informational dialog and exits early.
- `StartupStorageCoordinator` resolves the storage root and opens the first-launch storage picker for MSI installs when needed.
- `AppStartupRunner` retries startup after persisted-state recovery when saved JSON is invalid, then surfaces a recovery summary dialog.
- `AppBootstrapper` builds and initializes `MainViewModel` before the main window is shown.
- The WPF project does not reference the MCP project or SDK and does not host an MCP listener or share its private sessions with MCP clients.

## MCP Log Server

The accepted design and invariants are recorded in [MCP Log Server Architecture](./McpLogServerArchitecture.md). User setup and tool behavior are in the [MCP Log Server Guide](./McpLogServerGuide.md), the reviewed threat boundaries and residual risks are in [MCP Security and Resilience Model](./McpSecurityModel.md), normal-product effects are tracked in [MCP Mainline Impact Analysis](./McpMainlineImpact.md), and the repeatable timing/memory evidence is in [MCP Performance and Mainline Measurements](./McpPerformanceMeasurements.md).

Project boundaries:

- `LogReader.Core` owns SDK-independent configured-target, tree, request, result, error, status, limit, and cursor contracts.
- `LogReader.Infrastructure` owns non-interactive storage resolution, immutable persisted snapshot reading, target authorization, bounded headless queries, and owner-scoped index caches.
- `LogReader.Mcp` produces `WeezTail.Mcp.exe` and owns the `ModelContextProtocol.Core` adapter, twelve-tool registration, stdio lifecycle, and headless backend composition. It must remain free of App and WPF references.
- `LogReader.App` uses the generated WPF entry point and has no MCP project or SDK dependency.

Cache ownership is process-scoped. Every MCP process has a unique owner directory and lifetime lock; cleanup can remove a stale owner only after acquiring its lock. UI sessions remain independent and keep their existing behavior. Never map, delete, or infer ownership of another process's `idx_*.bin` files.

Contract evolution rules:

- Keep Core request and result types independent of the MCP SDK. `McpRequestContracts.cs` defines the public wire DTOs and closed input schemas. `McpV2Tools.cs` registers those schemas and uses them to validate arguments before binding and backend invocation. Initial search and count require `targets`, with a `kind` and `id` for each selector.
- `McpV2Response.cs` projects backend results into the version 6 envelope. Put `nextAction` before `data`. Use `notices` for evidence qualifications, `issues` for actionable details and `continuation` for the next call. Set MCP `isError` only when `status` is `error`. Return identical JSON in text and structured content.
- Preserve captured file extents across search and count continuations. Growth outside the captured extent requires an integrity notice and `countExact: false`. Follow the returned continuation until the query ends, then report the observed evidence.
- Keep tool names, structured schemas, annotations, bounds, documentation, and tests synchronized.
- Accept typed configured IDs only; re-resolve current persisted membership before every file operation or retry.
- Preserve protocol-only stdout. Diagnostics must be sanitized and use stderr or the existing diagnostic path.
- Do not add arbitrary-path inputs, whole-log resources, mutation tools, remote transport, interactive storage/migration/recovery, or UI activation without a new reviewed architecture decision.

Focused MCP validation:

```powershell
dotnet test LogReader.Core.Tests\LogReader.Core.Tests.csproj --filter "FullyQualifiedName~Mcp|FullyQualifiedName~ConfiguredLog|FullyQualifiedName~HeadlessLog"
dotnet test LogReader.Tests\LogReader.Tests.csproj --filter "FullyQualifiedName~McpStdioProtocolTests"
pwsh -NoProfile -File .\packaging\scripts\Publish-Portable.ps1
pwsh -NoProfile -File .\packaging\scripts\Test-McpStdioArtifact.ps1 -ExecutablePath .\artifacts\publish\Portable\WeezTail.Mcp.exe
```

Before release, also run the full solution build/tests and `packaging\Publish-All.ps1`. Record executable, portable zip, MSI, default-UI startup/idle, and representative headless request measurements. Active MCP client processes must be stopped before installer replacement testing.

For an MCP contract cutover, test the packaged server in fresh Codex and Claude Code sessions after restarting the MCP connection and refreshing tool discovery. Verify that each client discovers a configured file ID, supplies `targets` to `count_disk_logs`, and finishes a search on a continuously appending fixture using the returned continuation without starting a second search. Record this separately from the direct stdio smoke, which checks the server's published schema and responses.

## Application and launcher release workflow

1. Update the version in `Directory.Build.props` for the release. All production projects, including the launchers, inherit it.
2. Validate with Release build/tests, packaging fixtures and `packaging/Publish-All.ps1`. Commit the source/version changes and create the annotated `v<version>` tag at that validated commit.
3. Push and publish only when authorized. Build the final assets from the clean tagged source and publish all five assets listed in `application-release-evidence.json` under the application tag.

The launcher maintenance ZIP belongs to the same application release. Existing
shared deployments can keep their installed launchers when promoting an application
release. Replace launchers when a release includes launcher fixes, following the
Installation Guide's maintenance procedure. Normal .NET restore may require a
package cache or network access; packaging has no separate launcher release input.

## Shell Edit Map

- `LogReader.App/App.xaml.cs`: WPF entry point, startup exception handling, and cleanup.
- `LogReader.App/Services/AppCompositionBuilder.cs`, `LogReader.App/Services/AppBootstrapper.cs`, and `LogReader.App/Services/AppStartupRunner.cs`: composition, initialization, single-instance/storage gating, and startup recovery flow.
- `LogReader.App/ViewModels/MainViewModel.cs`: shell-wide properties, lifecycle settings, and shared command entry points.
- `LogReader.App/ViewModels/MainViewModel.Scope.cs`: scope switching, filtered tab snapshots, auto-scroll sync, and visibility refresh behavior.
- `LogReader.App/ViewModels/MainViewModel.Dashboard.cs`: dashboard CRUD, import/export, file membership commands, modifier actions, and dashboard reload behavior.
- `LogReader.App/ViewModels/MainViewModel.NavigationSettings.cs`: settings dialog flow, search-result navigation, and modifier label formatting.
- `LogReader.App/ViewModels/MainViewModel.Recovery.cs`: persisted-state recovery refresh and recovered-store reload behavior.
- `LogReader.App/ViewModels/SearchPanelViewModel.cs` and `LogReader.App/ViewModels/FilterPanelViewModel.cs`: shared target/source state, search result caching, tail search/filter lifecycle, and stale-output handling.
- `LogReader.App/ViewModels/SettingsViewModel.cs` and `LogReader.App/Views/SettingsWindow.xaml(.cs)`: settings dialog state, validation, and persistence of general, highlight, and date-pattern options.
- `LogReader.App/ViewModels/StorageSetupViewModel.cs` and `LogReader.App/Views/StorageSetupWindow.xaml(.cs)`: first-launch MSI storage folder selection and validation.
- `LogReader.App/Services/DashboardWorkspaceService.cs`: facade over dashboard tree, membership, import/export, and activation services.
- `LogReader.App/Services/DashboardActivationService.cs` and `LogReader.App/Services/DashboardOpenCoordinator.cs`: dashboard open/load behavior, while `MainViewModel` owns shell-local scope filtering and dashboard selection rules.
- `LogReader.App/Services/DashboardModifierService.cs`: date-shift modifier expansion and effective-path remapping for dashboards and Ad Hoc scope.
- `LogReader.App/Services/DashboardMembershipService.cs` and `LogReader.App/Views/BulkOpenDashboardPathsWindow.xaml(.cs)`: bulk path parsing, wildcard expansion, preview, and dashboard membership registration.
- `LogReader.App/Services/ImportedViewPathTrustAnalyzer.cs`: trust assessment for imported dashboard paths, including the UNC-path exception.
- `LogReader.App/Services/TabWorkspaceService.cs`: tab lifecycle, activation, reopen-state caching, visibility-based tailing, ordering, and disposal.
- `LogReader.App/Services/FileSession.cs` and `LogReader.App/Services/FileSessionRegistry.cs`: shared file-backed state, encoding/session ownership, and warm-session retention.
- `LogReader.App/Services/LogViewportService.cs`: asynchronous viewport reads, filtered viewport projection, line highlighting, and stale viewport request suppression.
- `LogReader.App/Services/LogTailCoordinator.cs`: tab-local tail event coordination between file sessions and viewport/filter/search refresh behavior.
- `LogReader.App/Services/WorkspaceHosts.cs`: shell host wiring between workspace services and shell-facing view models.
- `LogReader.App/Views/MainWindow.xaml` and `LogReader.App/Views/MainWindow.xaml.cs`: top-level shell composition and window-only event wiring.
- Focused views under `LogReader.App/Views/` such as `DashboardTreeView`, `TabStripView`, `LogViewportView`, and `SearchWorkspaceView`: region-specific layout, context menus, and shell-region behavior.

## Core Models and Interfaces

Key models in `LogReader.Core/Models` include:

- `LogFileEntry`
- `LogGroup` and `LogGroupKind`
- `ViewExport` and `ViewExportGroup`
- `FileEncoding`
- `AppSettings`
- `ReplacementPattern`
- `LineHighlightRule`
- `LineIndex` and `MappedLineOffsets`
- `SearchRequest`, `SearchResult`, and `SearchHit`
- `TimestampNavigationResult`

Important interfaces in `LogReader.Core/Interfaces` include:

- `IEncodingDetectionService`
- `ILogReaderService`
- `ISearchService`
- `IFileTailService`
- `ILogFileRepository`
- `ILogGroupRepository`
- `ISettingsRepository`

Encoding notes:

- `EncodingHelper` maps `FileEncoding` to .NET encodings.
- ANSI uses Windows-1252 via `CodePagesEncodingProvider`.
- `LogTabViewModel` currently exposes `Auto`, `UTF-8`, `UTF-16`, `UTF-16 BE`, and `ANSI` in the toolbar, while auto-detection can still resolve BOM-backed UTF-8.
- `FileSessionKey` combines the dashboard ID, normalized path and requested encoding. Ad hoc tabs use an empty dashboard ID.
- Changing a tab's encoding rebinds that tab to a different `FileSession` when the session key changes.

Search and filter notes:

- `SearchRequest` carries source mode, usage, timestamp bounds, optional line ranges, and per-file line scopes.
- Filter inversion is represented with `SearchLineScopeMode.Exclude` when search runs against an active inverted filter.
- Timestamp filtering uses `TimestampParser`, which accepts ISO-8601, `yyyy-MM-dd HH:mm:ss`, fractional-second variants, and time-only values.
- `SearchResult.HasParseableTimestamps` distinguishes a valid zero-hit time range from a file with no parseable timestamps.

Settings notes:

- `AppSettings` currently persists the default open directory, log font family, log font size, dashboard font size, dark mode, dashboard full-path labels, search result match highlighting, line highlight rules, recent custom highlight colors, and date rolling patterns.
- `LogFileEntry` is a known-file catalog record with a stable ID, file path, and `LastOpenedAt` timestamp. It is not a saved open-tab session record.

## Infrastructure Services

### ByteLogFile and byte readers

- `ByteLogFile` owns the captured read handle, encoding and continuity evidence.
- `ByteWindowReader` frames bounded windows and validates their source before publication.
- `ByteSequentialScan` counts rows and retains bounded ordinal checkpoints. `ByteSequentialTextScan` frames decoded rows for explicit search and filter passes.

### Legacy ChunkedLogReaderService

- Uses 64 KB buffered scanning
- Detects BOM markers for UTF-8 and UTF-16 variants
- Stores newline offsets for random access reads
- Treats empty and BOM-only files as `LineCount == 0`
- Extends indexes for appended data and rebuilds on truncation or rotation
- Follows the [append-only indexing rules](#reviewing-append-only-indexing) when resuming interactive builds

### SearchService

- Streams rows from the captured extent and evaluates predicates in one pass
- Supports plain text and regex matching
- Returns one hit per matching line with match spans for highlighting and verified byte bounds for navigation and copy
- Supports timestamp-bounded searches and filters through `SearchRequest.FromTimestamp` and `SearchRequest.ToTimestamp`
- Applies include-only or exclude line scopes so search can run against the current filtered view
- Can cap retained line text and per-file hit counts for UI-facing result sets
- Uses a 250 ms regex timeout
- Uses adaptive bounded parallelism for multi-file search and filter application

### FileTailService

- Polls each tailed file at its current requested interval
- Raises append events when file size grows
- Raises rotation events when identity changes, the file shrinks, or it disappears and reappears
- Tracks active tails in a `ConcurrentDictionary<string, TailState>`

### FileSession / FileSessionRegistry

- `TabWorkspaceService` owns the workspace-wide `FileSessionRegistry`.
- `FileSessionRegistry` hands tabs `FileSessionLease` instances. Each dashboard has its own sessions, even for files open in another dashboard. The tail service shares polling by path.
- `FileSession` owns the readable snapshot, encoding, byte pages, load state, generation changes and tail coordination.
- `LogTabViewModel` keeps tab-local state: viewport, filter session, navigation, pinning, visibility timestamps, and local status text.
- Closing a tab keeps its session warm for up to two minutes. Unloading a dashboard retires all its sessions, including warm ones, and waits for disposal. Reload prepares the new membership before unloading and opens fresh sessions after disposal.
- `TabWorkspaceService` also keeps a short-lived in-memory reopen cache per `scope + filePath` so recent same-scope closes can restore requested encoding, pin state, viewport, and filter state without touching durable storage.

## Persistence and Storage

Repositories in `LogReader.Infrastructure/Repositories`:

- `JsonLogFileRepository` for `logfiles.json`
- `JsonLogGroupRepository` for `loggroups.json`
- `JsonSettingsRepository` for `settings.json`
- `JsonSavedQueryRepository` for `saved-queries.json`
- `JsonStore` for shared JSON load and save helpers

**Accepted tradeoff for saved queries.** Each save replaces the whole library. A process-wide semaphore serializes saves within one app instance. Separate processes share `saved-queries.json.tmp`, so overlapping saves can overwrite edits, report a failure, or publish changes from another process. We accept this risk for simultaneous edits to the same library.

Storage behavior:

- Packaged builds resolve storage from the shared `WeezTail.install.json` beside `WeezTail.exe` and `WeezTail.Mcp.exe`
- Portable ZIPs use `installMode = Portable`, `storageMode = ExeDirectory`; both data and cache follow the executable directory
- AppData ZIPs use `installMode = Portable`, `storageMode = LocalAppData`; both data and cache use the executing user's `%LOCALAPPDATA%\WeezTail` without prompting or resolving MSI selections
- New MSI installs use `storageMode = PerUserChoice` and prompt on first launch for the current user's storage root
- Existing MSI installs with `storageMode = Absolute` keep using the configured absolute storage root
- `Data` lives under the resolved storage root. Portable/ExeDirectory cache is beside the executable; AppData/MSI/Debug cache uses `%LOCALAPPDATA%\WeezTail\Cache`. Existing AppData caches are neither migrated nor deleted when portable cache routing changes.
- MSI per-user selections are stored at `%LOCALAPPDATA%\WeezTailSetup\WeezTail.msi-user.json`
- Before removing a related LogReader MSI, setup records any legacy per-user selection or absolute `LogReader.install.json` root under the WeezTail selection path
- At runtime, a missing WeezTail selection also falls back to `%LOCALAPPDATA%\LogReaderSetup\LogReader.msi-user.json` or an existing `%LOCALAPPDATA%\LogReader` root
- Debug runs from source normally use `LogReader/.dev-storage/WeezTail` because the app project writes a debug install config after build
- Debug builds can still fall back to `%LOCALAPPDATA%\WeezTail` when no install config is present and no source solution root can be found
- Writes go to `*.tmp` first and then move into place
- Repository JSON is written as a versioned envelope with `schemaVersion` and `data`
- Legacy repository payloads are rewritten to the current versioned envelope on successful load
- JSON uses camelCase, indented formatting, and string enums
- `ImportViewAsync` returns `null` when the import file is missing
- Malformed import JSON throws `InvalidDataException` with context
- `settings.json` stores UI and pattern settings
- `loggroups.json` stores the dashboard tree, memberships, and sort order
- `logfiles.json` stores the known-file catalog that backs dashboard memberships and import remapping; startup does not reopen tabs from it

## Sensitive Workflows

- Startup is intentionally guarded. `AppStartupRunner` coordinates single-instance enforcement, storage readiness, and persisted-state recovery before the main window is shown.
- Persisted-state recovery is explicit. Invalid `settings.json`, `logfiles.json`, or `loggroups.json` content is moved aside as a timestamped `.corrupt-*` backup, a sibling `.note.txt` is written, and the app surfaces the recovery details to the user.
- Dashboard orchestration is intentionally split. `DashboardImportService` owns import/export materialization, `DashboardWorkspaceService` is the facade used by the shell, `DashboardTreeService` owns tree CRUD/filtering, and `DashboardActivationService` coordinates member refresh plus open/load behavior.
- Modifier and dashboard-open behavior are sensitive to scope state. If you touch dashboard selection, modifier labels, effective paths, or the member refresh flow, re-check both `FilteredTabs` behavior and dashboard loading cancellation.
- Imported dashboard views can carry non-standard paths. UNC paths are allowed without an extra warning, but relative, drive-relative, and device-prefixed paths trigger a trust confirmation before the import is applied.
- Storage safety rules should stay aligned between runtime and uninstall cleanup. Runtime validation rejects protected roots through `StoragePathValidator`; installer cleanup validates the resolved `Data` target and independent current-user cache, rejects redirected or ambiguous targets and property overrides, and retains historical cache folders with uncertain ownership. Cleanup planning is mutation-free. Deferred actions rename approved targets by validated handles to unique same-volume siblings; rollback restores them and commit removes only manifest-bound staging. Conflicts and uncertain interruption residue are preserved. Run `packaging/scripts/Test-InstallerCleanup.ps1 -RequireSafeguards` for the disposable cleanup matrix.

## Runtime Data Flow

### Open a File

1. `MainViewModel.OpenFilePathAsync`
2. Resolve or create `LogFileEntry`
3. `TabWorkspaceService` acquires a `FileSessionLease` and creates `LogTabViewModel`
4. `LogTabViewModel.LoadAsync` delegates file-backed loading to `FileSession`, then loads the initial viewport

### Append or Rotation

1. `FileTailService` raises an event
2. `FileSession` advances the captured byte boundary or replaces the snapshot after a generation change
3. The selected live viewport refreshes when needed, and a stable manual window keeps its position

### Search

1. `SearchPanelViewModel.ExecuteSearch`
2. Resolve scope to the selected tab when `Current tab` is selected, or to the currently visible `FilteredTabs` set when `All open tabs` is selected
3. Choose `DiskSnapshot` or `Tail`; disk results can then opt into `Monitor New Matches`
4. Navigate from a result using its verified byte range and current source generation

### Filter

1. `FilterPanelViewModel.ApplyFilter`
2. `SearchService.FilterFileAsync` builds the membership map during the scan
3. `LogTabViewModel` validates and publishes the map together with its evaluated extent
4. Tail updates re-evaluate the final mutable block and extend the map with new rows

## UI Notes

Primary viewmodels in `LogReader.App/ViewModels`:

- `MainViewModel`
- `LogTabViewModel`
- `SearchPanelViewModel`
- `FilterPanelViewModel`
- `LogGroupViewModel`
- `SettingsViewModel`
- `HighlightRuleViewModel`
- `FileSearchResultViewModel`
- `SearchHitViewModel`
- `LogLineViewModel`

Current converters in `LogReader.App/Converters`:

- `BoolToVisibilityConverter`
- `HexColorToBrushConverter`
- `LessThanConverter`

Threading and safety notes:

- JSON repositories serialize mutations with `SemaphoreSlim(1,1)`
- `FileSession` guards byte-source swaps, legacy index swaps, and disposal with `_sourceGate`
- `LogTabViewModel` projects session-backed state and ignores stale property notifications from detached sessions
- `MainViewModel` uses cycle-safe traversal for dashboard tree building and file ID resolution
