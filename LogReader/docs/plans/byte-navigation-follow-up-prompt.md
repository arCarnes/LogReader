# Execution prompt for byte navigation follow-up

Paste this into a new Codex session at the LogReader repository root.

```text
Implement all five steps in LogReader/docs/plans/byte-navigation-follow-up.md. Read AGENTS.md, the full plan and its execution record first. Inspect Git status and the current revision. Resume at the first unfinished item, preserve unrelated work and stay on the current branch.

Freeze the current byte-enabled Release app and matching timing harness before changing runtime behavior. Reproduce the four suspected navigation and readiness defects with focused tests and fix confirmed issues. Measure and reduce repeated filtered I/O, simplify navigation state, and isolate indexed compatibility code while preserving public behavior, MCP contracts, cancellation and resource limits.

Use S:\Test for the network benchmarks. Check its mapping and the existing private fixture manifest at artifacts/byte-baseline-b03/matrix/manifest.private.json. Use the underlying UNC paths for primary network results, compare mapped-drive scheduling separately, and report matched local controls. Keep original fixtures read-only. Use disposable copies for writes. Keep private data and raw reports out of Git.

Build before testing, run focused tests before broader validation, repeat concurrency regressions, and run the service-safe and real interactive desktop lanes separately. Complete all independent work if a measurement is blocked. Leave unverified items open with the reason.

Update the plan's checkboxes and execution record as you go. Commit each coherent validated change locally, staging only relevant files. Do not push, switch branches, bump versions, tag, publish or open a PR. Finish with commits, confirmed findings, test counts, measured results, remaining compatibility paths and any open risks.
```
