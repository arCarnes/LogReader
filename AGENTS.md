# WeezTail — Codex Instructions

## Validate
- Run validation only when a change may affect runtime behavior, data flow, configuration, dependencies, or public contracts.
- Validation means:
  1. `dotnet build <target>`
  2. `dotnet test <target>`
- Changes to tests or test infrastructure require relevant build/test validation. For concurrency fixes, add deterministic regression coverage where practical and repeat focused tests.
- Purely cosmetic or content-only changes do not require validation.
- Do not introduce new build or test failures.
- During multi-step work, keep the project buildable between major edits when practical.

## Performance benchmarks
- Prioritize UNC performance because most production logs are on UNC paths. Include a representative UNC share in performance benchmarks and report UNC results separately from local disk results.
- Keep sub-1 MB logs in the benchmark mix to catch small-file regressions. Also test common 50–100 MB logs and files over 1 GB, including a case near the 5 GB upper end. Report the file size and bytes actually scanned so a prefix scan is easy to distinguish from a full-file scan.
- Report both elapsed time and percentage change. Weigh regressions and improvements by their absolute impact on representative workloads. A 20% change on a tiny search can matter less than a 10% change on a full scan of a large file.
- Use fixtures with a realistic mix of short, medium, long, and extra-long lines. Include lines around 10,000 characters in that mix.

## Test reliability
- Run async WPF/view-model tests that observe UI state inside `WpfTestHost`, including setup, assertions, and cleanup. Immediate dispatchers do not serialize background work.
- Make test doubles safe for worker-thread calls; synchronize shared counters and collections.
- Use explicit readiness signals instead of startup sleeps. Bound waits, release gates in `finally`, and drain owned work before disposing fixtures.
- Ensure cleanup runs after failed assertions. Never reuse a shared test host while an earlier action remains active; fail closed if draining times out.
- Separate headless behavior tests from real desktop smoke tests. Mark desktop-dependent tests with `Category=InteractiveDesktop`; explicitly report their exclusion from service-runner jobs.
- Interactive lanes must fail when desktop access is unavailable or no tests execute. Never silently skip required coverage.
- Fix synchronization causes rather than increasing timeouts, weakening assertions, or disabling more parallelism. Await builds before testing their output.

## Git
- Use native `git` commands for Git operations (status, diff, branches, commits, tags, fetch, and push). Use the `gh` CLI for GitHub operations (pull requests, issues, checks, workflows, and releases).
- When GitHub CLI authentication is required, use `gh auth login --web` and share the login URL and one-time device code with the user. Never expose access tokens or other stored credentials.
- After each coherent completed change, stage only relevant files and create a local commit.
- Application, launcher executables and shared libraries use the same version from `LogReader/Directory.Build.props`. For every version bump, create an annotated `v<version>` tag at the version-bump commit after relevant validation passes. Never move or overwrite an existing version tag.
- Build launchers from the same source/version as the application during `Publish-All.ps1`. Include their maintenance ZIP in the application release; no separate launcher version, bundle pin, tag or prerequisite release is used.
- When explicitly asked to push a version bump, push its version tag along with the commit and verify both remote targets. Creating a version tag does not by itself authorize pushing or publishing a GitHub release.
- Do not amend, squash, rebase, or push unless explicitly requested.
- Before pushing many commits, ask whether to squash.

## Environment
- This is a WPF-based application being developed on a windows machine.

## Versions
- Pull requests should be accompanied by a version change. Ask the user before bumping versions.