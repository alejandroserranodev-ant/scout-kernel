# Token/latency benchmark: Arm A (no Scout) vs Arm B (with Scout)

Answers one question: for a given task, does asking Scout cost fewer tokens, fewer tool calls,
and less time than the naive alternative (grep the repo, then read what matched), at the same
or better accuracy? If not, per the top-level plan, work stops and this is reported rather than
built further on top of.

## Running it

```
node tooling/bench/bench.mjs --manifest tooling/bench/corpora/synthetic/manifest.json \
  --scout-command "dotnet <path-to-scout.dll>"
```

Add `--report out.json` to also write the full per-task data. `--scout-command` (or
`SCOUT_COMMAND`, or a git-ignored local config's `scoutCommand` field) is required and never
versioned, same convention as `tooling/eval/`.

## MCP schema cost

`node tooling/bench/schema-cost.mjs --scout-command "..." [--budget <tokens>]` asks `scout mcp` for its
tool list and prints the approximate tokens the three schemas add to every session that registers
the server (~528 on 2026-11-12; see `reports/mcp-schema-cost-2026-11-12.txt`).

## What each arm measures

- **Arm A** — a deterministic simulation (`engine.mjs`, `simulateArmA`) of the cheapest naive
  strategy: derive search terms from the task's own words, grep every source file in the
  repository for them (one call), then read every file that matched, in full (one call per
  file, split into ranged reads past a configurable size — see `tooling/bench/config.json`).
  This is a stand-in for an agent without Scout, not a recorded trace.
- **Arm B** — one compact `scout query` response. The benchmark makes a separate JSON call to
  score the same ranked hits without parsing display text. It measures the compact call's output
  size and latency.

Both arms report calls, approximate tokens (`chars / charsPerToken`, configurable), and whether
the task's `expectedFiles` were found.

## Corpora

- `corpora/synthetic/` — a made-up "orders" system (2 projects, 6 files), versioned, with 21
  declared tasks across `concrete`/`vague`/`cross-cutting` types. Safe for CI.
- `local/` — git-ignored; point a manifest here at a real, larger project. See `local/README.md`
  for why this matters more than it sounds: **the synthetic corpus is currently too small to
  show Scout's benefit** (see `reports/synthetic-baseline-2026-11-09.txt`) — a 6-file repository
  can't exercise the "reading the whole thing is expensive" regime Scout exists for.
- `manual-measurement-guide.md` + `measure-transcript.mjs` — a protocol and a script for
  measuring 5 real tasks in an actual Claude Code session (with and without Scout), reading the
  real token counts Claude Code itself records. This is the measurement that actually validates
  or refutes what the simulated arms can only estimate.

## Decision rule

`bench.mjs` compares compact Scout pointers with the paths returned by ranked grep at the same
result limit. The gate requires the configured token savings threshold and equal-or-better task
hit rate and mean file recall. Full-file read costs remain in the report for historical comparison.
The retrieval gate excludes follow-up reads, edits, verification and review. The manual protocol
measures those parts of the workflow.
