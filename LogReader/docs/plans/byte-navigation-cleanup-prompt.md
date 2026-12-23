# Execution prompt for desktop byte navigation cleanup

Paste the following into a new Codex session in the LogReader repository.

```text
Implement all five steps in LogReader/docs/plans/byte-navigation-cleanup.md. This is an implementation request. Read AGENTS.md and the entire plan first. Check Git status, the current revision and the execution record. Resume at the first unfinished item and continue through verification. Preserve unrelated work and stay on the current branch.

Capture the current byte-enabled performance baseline before runtime changes. Reproduce the two suspected filtered-navigation issues with focused tests, fix confirmed defects, migrate desktop behavior coverage, simplify shared state, and retire redundant desktop paths in small reversible changes. Preserve supported public behavior, indexed library APIs, sparse MCP reads and the existing I/O and memory bounds.

Build before testing, run focused tests before broader suites, and repeat concurrency coverage. Verify the service-safe and interactive lanes separately. Compare pre-cleanup and final byte navigation on representative UNC and local fixtures. Record unavailable evidence explicitly and continue all independent work.

Update the plan's checkboxes and execution record as you go. Stage only relevant files and create a local commit for each coherent validated change. Do not push, change versions, tag, publish or open a PR. Finish with the commits, test results, measurements, remaining compatibility paths and any unfinished items or blockers.
```
