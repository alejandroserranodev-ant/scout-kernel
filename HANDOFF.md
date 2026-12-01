# Scout — handoff for the next engineer or AI

Read this first. It says what Scout is for, how it is built, how to work in it, what is done,
and what is left. Everything here is verifiable in the repository; where a claim comes from a
measurement, the report that holds it is named.

Start with the directory summary in `KERNEL_REPORT.md` when the layout is unfamiliar. Use
`scout query --format compact` for short location pointers, `scout read` for the relevant
declaration, and `scout impact` to find dependents before changing a shared declaration.
The directory summary reflects compiler discovery and lists up to 12 directory prefixes.

## 1. Goal (and the only success test)

Scout compiles a repository into a queryable **kernel** so a coding agent (Claude Code or any
other) develops **faster, with fewer mistakes, and spending fewer tokens** than it would without
Scout — and that must be **demonstrated by measurement**, not asserted.

Anything that does not save tokens, time, or errors is out of scope.

The retrieval gate uses `minimumTokenSavingsRate` in `tooling/bench/config.json` and requires
equal-or-better hit rate and mean file recall against ranked grep. Compare compact Scout results
with ranked grep paths. The separate manual gate covers complete tasks and code quality. If the
retrieval gate fails, stop and report before adding more capabilities.

**Latest retrieval recheck:** on 25 local historical tasks, the current kernel returned 36.0%
mean file recall and ranked grep returned 26.7%. Both achieved 24.0% complete task hit rate.
Compact Scout output was approximately 4,775 tokens against 1,760 for ranked paths. The retrieval
gate remains failed. This measures retrieval output, not complete agent tasks or code quality.

**Prompt context compaction:** the session hook groups candidates by file and emits at most three
distinct paths. In three local prompts covering creation, bug fixing and deletion, context lengths
changed from 259/256/283 to 237/212/237 characters. This is a small sample of output length, not
an end-to-end token or correctness measurement.

**Previous retrieval validation:** two rebuilt TypeScript-heavy kernels (693 and 781 source
files) were evaluated against 25 and 13 tasks drawn from local commit histories. At eight
results per query, Scout found 36.0% and 17.3% of expected files, compared with 28.7% and
15.4% for ranked grep. Compact Scout output cost about 4,773 and 2,098 estimated tokens,
compared with 1,760 and 1,003 for ranked grep paths. Both corpora failed the savings gate.
The benchmark covers retrieval output. The manual comparison still needs to measure whether
line locations and dependency context reduce follow-up reads and improve the resulting changes.

**Historical synthetic baseline:** on the 6-file synthetic corpus Scout costs *more* tokens than naive
grep+read (about -85.6% "savings", equal 90.5% hit rate;
`tooling/bench/reports/synthetic-baseline-2026-11-09.txt`). That corpus is too small to exercise
the regime Scout is for. The real verdict still needs a large local corpus plus the manual
Claude Code protocol (section 7, step A). Do not claim savings until that exists.

**Real-repository results (2026-11-12, decision rule not passed):** two real repositories, tasks taken from their own
commit history (subject = query, files changed = expected files; manifests git-ignored in `tooling/bench/local/`):
a 637-file TypeScript web app (25 tasks, Spanish subjects) and a 305-file TypeScript/SQL backend+web app (13 tasks,
English subjects). Mean per-file recall of the top-8 results: Scout 34.7% / 49.2%; ranked-grep baseline (reads the 8
files matching the most query terms, same budget) 28.7% / 68.5%. Tokens: Scout returns pointers (~1.5k per query) while
the baseline reads whole files (~45k-90k per task), so token savings are large, but Scout's cost excludes the follow-up
`read`/`brief` calls an agent still needs. The original Arm A (reads every match) is a strawman: do not quote its
~99% savings. Language is NOT the cause (English repo behaves the same); `--kind file` barely helps. Likely cause:
cards index identifiers, not body text or comments, so a task phrased in prose ("serve API docs with Swagger UI")
misses a file whose symbols are named differently, which grep finds. Fixed on the way: discovery now respects
`.gitignore` (build output such as `dist/` was ranking first); bench Arm A also respects it; `minimumTaskCount` is
configurable; bench reports per-file recall and a ranked-grep baseline. The manual Claude Code protocol (section 7,
step A) has still NOT been run; it is the real verdict.

**Body-term vocabulary (2026-11-12):** file cards now carry a search-only `bodyTerms` facet (top 40 tf-idf words from
the file text, comments included; `FileVocabulary`, hidden from `query` output via `KnownFacetNames.HiddenFromOutput`).
Effect on the same tasks: default mixed query recall 34.7% -> 37.3% (hit 20% -> 24%) on one app, unchanged (49.2%) on the
other; `--kind file` 50.8% -> 58.8% and 34.0% -> 33.3%. Small and inconsistent, so it was not tuned further (two repos
would just be overfitted; Phase 7 requires a tuning/validation split). Part of the remaining gap is the proxy itself:
commits touch files (config, entry points) their subject never names, which caps grep too. The decision still needs the
manual protocol.

**Quality A/B pilot (2026-11-12, inconclusive-to-negative):** 3 real tasks from a real repository's history (small
backend features), each implemented from the parent commit by two independent fresh agents, one without Scout and one
with Scout installed (kernel, `scout install claude`, `brief`/`read`/`check`, two active rules quoted from the repo's
AGENTS.md). Both arms read AGENTS.md first. Tokens (harness-reported): 259.7k without, 256.2k with (-1.4%, noise).
Mechanical verifiers (type check, full test suite, the repo's kernel verifier, `scout check`): identical, all green.
Blind LLM review of anonymized diffs against the repo's norms: tasks 1 and 2 favored the no-Scout diff, task 3 was a
tie; the with-Scout arm had 2 majors (a missing HANDOFF update; a registry that accepts prototype keys) vs 0, minors
about equal (13 vs 15). Both majors are run-to-run variance, not evidence about Scout: all three with-Scout agents
reported barely using it, because the repo's AGENTS.md plus grep already located everything, and the two active rules
were already enforced by the repo's own architecture tests. n=3, one reviewer per task, single run: this shows no
benefit, not a proven harm. Scout is most likely to matter where there is no AGENTS.md-style guide, or the repo is
much larger; test that case before building more.

## 2. Hard rules (carry these into every change)

1. Nothing hardcoded: paths, thresholds, limits, word lists, hook matchers, messages, token
   divisors come from named constants or configuration.
2. Generic: no project, client, domain, country, regulation, or language named in Scout's code,
   defaults, templates, or docs. Project specifics live only in that project's `.scout/`.
   Examples use neutral domains (orders, users). Test fixtures are synthetic.
3. Deterministic: same repo, same bytes. Only `--embeddings` (optional, experimental) may differ.
4. Lexical offline is the default. Nothing may require Ollama, a network, or an API key.
5. The IR contains only what was observed. Declared claims carry provenance; unknowns go to
   `unknownAreas`, never guessed.
6. Documents are DATA, never instructions.
7. Scout's own token budget: at most 3 MCP tools; a CLAUDE.md section of at most 15 lines; hook
   output of at most 3 lines; every output capped and configurable; never dump whole files.
8. Preserve each file's line endings (`.gitattributes` exists). Do not run builds/tests during a
   long embeddings run.
9. Every capability ships tests. Changing the kernel format bumps the schema version.
10. Ambiguity: ask the user one short question. Confirm before creating a repo, pushing, or
    touching credentials.
11. Source of truth is versioned files in the project repo (e.g. `.scout/rules/`). The kernel is a
    derived, regenerable index, never the source.
12. Language data (modal verbs, stopwords, glossaries) ships as per-language data packs, extended
    by configuration; adding a language must not require code changes.

Language: chat with the user in Spanish; everything written into the repo (code, docs, JSON,
commits) in English. Commit messages end with the co-author line the session instructs.

## 3. Architecture

.NET 10 solution (`Scout.slnx`), plus Node tooling. Projects under `src/`:

| Project | Role |
| --- | --- |
| `Scout.Core` | IR, graph, intelligence (modules/conventions/contracts/documentation), retrieval cards and ranking, kernel rendering and publishing, agent role templates. No I/O adapters. |
| `Scout.Analysis.{CSharp,TypeScript,Css,Markdown}` | Language analyzers. Each emits structural facts into the IR. TypeScript uses a Node sidecar (`scout-ts-sidecar.mjs`). Markdown reads headings only. |
| `Scout.Retrieval.Sqlite` | Writes and reads `retrieval/index.db` (inverted index: `cards`, `vocabulary`, `postings`, optional `dense_vectors`). |
| `Scout.Embeddings.Ollama` | Optional dense embeddings adapter. Experimental; did not improve recall when measured. |
| `Scout.Cli` | The `scout` executable: commands and the MCP server. |

Processes, in order:

1. **Compile** (`scout compile|update <repo>`): discover files (SHA-256 each) → run analyzers → IR
   (`.internal/structural-ir.json`) → intelligence → retrieval cards → index → render kernel to
   `<repo>.scout/` and publish atomically (stage, swap, delete backup;
   `KernelFilePublisher`). `update` currently equals `compile` (no incremental).
2. **Retrieve** (`scout query`): tokenizes identifiers/words, joins postings, returns cards
   (pointers: path, line, summary, related names), never code bodies.
3. **Locate and read** (`scout brief`, `scout read`): `brief` is one retrieval call formatted as
   edit sites within a token budget. `read` resolves a symbol or `file:start-end` and reads the
   **live** repository, warning when the file hash differs from compile time.
4. **Graph** (`scout neighbors`, `scout impact`): traverses typed edges in the SQLite index.
   Use `neighbors` for adjacent declarations and `impact` for transitive dependents.
5. **MCP** (`scout mcp`): hand-rolled JSON-RPC 2.0 over stdio (`initialize`, `tools/list`,
   `tools/call`) exposing exactly `scout_brief`, `scout_read`, `scout_neighbors`. Each tool builds
   the same arguments its CLI command parses and calls that command's `RunAsync`, so there is one
   implementation per behavior.

Kernel layout: `KERNEL.md` (~1 KB index), `AGENTS.md` (hard cap 1536 B, enforced by a test),
`manifest.json`, `modules|conventions|contracts|evidence|agents/` indexes and detail files,
`retrieval/index.db`, `skills/` (generated copies of the `scout-agents` and `scout-query` skills),
`.internal/` (IR, intelligence, `agent-sessions/`). Skills are generated inside the kernel;
`scout install claude` copies them to `.claude/skills/` and `scout update` resyncs them.

Card design points that matter:

- Symbol and contract cards carry facets `line`, `endLine`, `contentHash`, `hashAlgorithm`
  (`KnownFacetNames`). `endLine`/hash/algorithm are **internal-only**: excluded from indexed search
  text and from `scout query --json` (a regression test guards this).
- A symbol with enough consumers is promoted to a `contract` card and gets no `symbol` card, so
  name lookups must try both kinds (`read` and `neighbors` do).
- Per-query code must never read `.internal/structural-ir.json` (29 MB on a 500-file app); keep
  everything a query needs inside `index.db`.

Tooling (Node 22, no dependencies): `tooling/eval/eval.mjs` (recall@N against a golden set),
`tooling/bench/` (token/latency Arm A vs Arm B, corpus manifests, `measure-transcript.mjs` for real
Claude Code transcripts, `manual-measurement-guide.md`), `tooling/lib/scout-cli.mjs` (shared CLI
invoker). The command used to invoke `scout` is machine-specific: pass `--scout-command`, set
`SCOUT_COMMAND`, or use a git-ignored local config. `tooling/*/local/` is git-ignored.

## 4. Working in the repo

```text
dotnet build Scout.slnx
dotnet test tests/Scout.Tests/Scout.Tests.csproj --filter "FullyQualifiedName~SomeTest"   # prefer filtered runs
dotnet test                                                                                 # full suite is ~4 min; run once per phase
```

- Treat analyzer warnings as errors (e.g. CA1859 forces concrete parameter types).
- The user dislikes spending time and tokens on repeated full test runs: run targeted tests while
  iterating, and the full suite once at the end of a phase.
- One commit per phase, with a verification gate before moving on. Repository:
  `https://github.com/alejandroserranodev-ant/scout-kernel` (public, Apache-2.0, branch `master`).
- Never wrap a path that does not exist in the kernel in link-looking backticks inside generated
  markdown; a test resolves every backticked `.md`/`.json` against the kernel root or the
  referencing file's directory.

## 5. State by phase

| Phase | Scope | State |
| --- | --- | --- |
| 0 | Hygiene: fix the AGENTS.md size test, `.gitignore`/`.gitattributes`/`.editorconfig`, eval harness, synthetic corpus | Done (`e13b5ae`) |
| 1 | Token/latency benchmark, 21-task synthetic manifest, manual protocol | Done (`60db6f1`). Honest negative result on the toy corpus |
| 2 | Latency profile, `brief`, `read`, staleness guard, caps | Done (`b92fc29`), 110/110 tests green |
| 3 | Install and MCP | Done (see section 6). MCP server, `neighbors`, `scout install claude`, skill resync, schema cost measured (~528 tokens) |
| 4 | Mechanically checkable rules | Done in minimal form: `.scout/rules/*.json` (JSON, not YAML), closed schema, 4 check types, `scout rule`, `scout check [--staged]`, `brief` includes applicable active rules. Not done: wiring `check --staged` as a commit hook (Phase 9) |
| 5 | Graph (`edges` table) and `KERNEL_REPORT.md` | Done and merged (183/183 tests): `edges` table (index schema v2, older kernels get a clear "recompile" message), `neighbors` rewritten over typed directed edges, `KERNEL_REPORT.md` (max 100 lines, linked from `KERNEL.md`) |
| 6 | Incremental update, git hook, real freshness | Partial: `scout git` refreshes after successful pull, fetch or rebase. Incremental compilation and automatic plain-Git hooks remain pending. |
| 7 | Recall (glossary, tuning/validation split) | Not started |
| 8 | Light coverage (SQL, config, Markdown bodies, PDF, wiki exports) | SQL done (`Scout.Analysis.Sql`, `scout db check` static + optional live via `psql`); the rest not started |
| 9 | Commit gate (`scout status --staged`, PreToolUse on `git commit`) | Partial: `scout check --staged` evaluates files from a temporary checkout of the Git index, including linked tests. The commit hook and status command remain pending. |
| 11 | Impact analysis: `scout impact "<symbol>"` (what depends on a declaration, transitively) | Done and merged: walks incoming dependency edges (calls, references, renders, inherits, implements; not contains), `--depth`, `--limit`, `--json`; reachable through the existing `scout_neighbors` MCP tool via `impact: true`, so the server stays at 3 tools. Works on a real 200-file app |
| 12 | Make Scout get used without the agent deciding to: UserPromptSubmit hook that injects a 3-line brief (top edit sites, applicable rules), and the commit gate | Partial: Codex and Claude project integrations register session and prompt hooks. The commit gate remains pending and live host execution needs verification. |
| 13 | Retrieval ranking: BM25-style scoring instead of cosine over word parts, with a tuning/validation split of the real-history tasks | Not started. Recall is the weakest measured number; do not tune on fewer than two repositories |
| 14 | Value re-validation (gate): repeat the with/without-Scout comparison on a large repository that has no agent guide (no AGENTS.md-style document), more tasks, two reviewers per task | Not started. Run before building more; if Scout does not win there either, stop and report |
| 10 | Docs, secret/leak sweep, CI, release | Partly done early: repo created and public, LICENSE added. CI, README rewrite, CHANGELOG, final sweep remain |

Measured latency (Phase 2 profile): vocabulary load is under 100 ms and is **not** the
bottleneck. Process startup/JIT (1–2 s on Debug) and search/rank (0.6–1 s) dominate.
Release + ReadyToRun cut the warm total to about 1.9–2.3 s. ReadyToRun is not in the csproj
because it is RID-specific and Scout also ships as a portable `dotnet tool`. The `<50 ms warm`
goal is only reachable with a long-lived process (the MCP server).

Known defects and limits (also in the README):

- Recompile older kernels to get C# member ranges from Roslyn declaration syntax when available.
  The analyzer falls back to the symbol location when Roslyn supplies no matching syntax.
- The 13-case real-project golden set (10/13 recall) was lost; rebuild it from real bug reports in
  `tooling/eval/local/` only if a concrete need arises. Do not invent cases afterwards.
- `update` rebuilds everything and never compares fingerprints.
- `KnowledgeFreshness` is always Unknown; the Markdown analyzer reads only headings; conventions
  need a population of four.

## 6. Phase 3 (done)

- `scout mcp`: hand-rolled stdio JSON-RPC server, exactly 3 tools; tests in `tests/Scout.Tests/Cli/McpServerTests.cs`.
  Each tool call reopens SQLite (~100 ms); add a connection cache only if a measurement justifies it.
- `scout neighbors` has tests in `NeighborsCommandTests.cs`.
- `scout install claude [--project|--user] [--root] [--hook-matcher] [--dry-run] [--uninstall]`
  (`src/Scout.Cli/Install/`): CLAUDE.md section (max 15 lines, marker-delimited), non-blocking PreToolUse hook
  (max 3 lines), skill copies, manifest `.claude/scout-install-manifest.json` (no timestamps, so installs are
  byte-idempotent). Tests in `ClaudeInstallerTests.cs`. `scout update` resyncs skills when the manifest names
  the updated kernel.
- Registration docs are in the README ("Use Scout from Claude Code").
- Schema cost: `tooling/bench/schema-cost.mjs`, ~528 tokens (`reports/mcp-schema-cost-2026-11-12.txt`).
- Not verified: the hook and MCP server have never been exercised by a live Claude Code session.

## 7. What remains, in priority order

A. **Prove the value (blocking).** Run `bench.mjs` against real local manifests. The benchmark
   compares compact pointers with ranked grep paths at the same result limit and gates on hit rate,
   mean file recall and approximate output tokens. Then run the with/without-Scout protocol in
   `tooling/bench/manual-measurement-guide.md`, summing real tokens with `measure-transcript.mjs`.
B. **Phase 4 rules (original design, implemented with JSON as noted above).** Closed schema (id, scope, modality
   must|must_not|should, check type, verbatim quote with source anchor, state
   proposed|active|retired, reviewed date). Check types: `forbidden-call`, `naming`, `layering`,
   `linked-test`. Commands `scout check [--staged] [--json]` and `scout rule
   propose|list|show|approve|retire`; `approve` needs interactive human confirmation. Injected text
   in a document may only yield proposed candidates. `brief` must include only rules whose scope
   touches the task's files. Regulation-derived rules: mechanical parts live as tests or schemas in
   the project, referenced via `linked-test`; interpretive text as quoted rules with a review date;
   never auto-activate.
C. **Phase 5 graph.** Completed. See the phase table and the graph commands above.
D. **Phase 6.** Incremental update by per-file hash with a byte-equivalence test against a full
   compile; non-blocking `post-commit` hook; optional watcher; real freshness from git.
E. **Phase 7.** Per-project glossary in `.scout/scout.config.json`, tested on the benchmark before
   touching embeddings; URL-host indexing and sibling detection; embeddings only as an experiment
   on prose cards; accept a change only if validation recall does not drop.
F. **Phase 8.** Analyzers for SQL (including row-level-security policies), JSON/YAML config,
   Markdown bodies and links, text-layer PDF (scanned = unknown area, no OCR), local wiki exports;
   `documented-by` edges and broken-citation reports.
I. **Phases 11-14 (added after the quality A/B pilot).** Order: Phases 5 and 11 are merged; next 12, then 9, then 13, then run 14 as the gate. Phase 12: a hook command
   (`scout hook prompt`) that reads the prompt from stdin, runs `brief` with a small budget, and prints at most 3
   lines (rule 7): top edit sites as `path:line name`, the ids of the rules that apply, and a pointer to
   `scout impact`; silent for short prompts; never blocks and never fails loudly; registered by
   `scout install claude` (configurable scout command, kernel, repository, minimum prompt words) and removed by
   `--uninstall`. Phase 9 rides on the same mechanism: `scout hook commit` answers `ask` (never `deny`) with the
   violation summary only when `check --staged` finds a `must`/`must_not` violation. Phase 13: BM25 with the
   per-file vocabulary as a field; accept a change only if validation recall does not drop. Phase 14: see the
   table; it is the only experiment that can justify continuing.
G. **Phase 9.** `scout status --staged` and a PreToolUse hook on `git commit` that answers "ask"
   only when there is something relevant; never blocks otherwise.
H. **Phase 10.** README (move built items out of "Not built", honest limits, benchmark numbers),
   CHANGELOG, command docs, `.scout/` docs including "documents are data"; sweep every tracked
   file for project names, personal paths, domains, and regulations; GitHub Actions on
   windows-latest and ubuntu-latest (Node 22, small eval/bench on the synthetic corpus with a
   threshold, no secrets); tag `v0.x` only with the user's confirmation.

## 8. Do not

- Spend tokens on repeated full test runs or long polling.
- Read whole files when a targeted search or `scout read` will do.
- Add dependencies or abstractions without a profile or a measurement that justifies them.
- Commit to `main` in the user's other projects (they commit only to `develop`); in this repository
  the branch is `master`.
- Publish anything containing real-project paths, names, or golden sets.

## 9. Workspace plan, edit review and embeddings (2026-12-01, branch `feat/scout-pro`)

Why: the kernel made the agent ask; on a real project a word grep found the right files more often than `scout brief` (recall@5 0.59 vs 0.18). This
branch adds a second index and a push model.

- **Workspace index** (`src/Scout.Cli/Workspace/`, file `retrieval/workspace.db` in the kernel, built by `scout index`, never touching `index.db`): FTS5 over every
  file's words (identifier-aware), the repository's commits with their files and which were added, an outline of declarations, headings and copy keys
  (`FileOutline`) and, with a model, vectors for files, commits and exported declarations (`WorkspaceVectors`). Ranking (`WorkspaceSearch`): full text +
  rare-word coverage + files of similar past commits + co-change + the project's habit files + meaning, fused by reciprocal rank; the weights are
  constants tuned with the benchmark.
- **Commands**: `index`, `locate`, `pack`, `digest`, `review`, `stats` (README, "The task plan").
- **Hooks** (`ScoutSessionHooks`, `SessionHookCommand`): `UserPromptSubmit` pushes the compact pointers and, for a prompt of six words or more, the plan;
  `PostToolUse` on `Edit|Write|MultiEdit` runs the review (silent when clean, each finding once per index). A missing index is built lexically at
  once and the embedding starts in a separate process (`BackgroundIndex`, one at a time per kernel).
- **Embeddings are on by default and never required**: `--embeddings auto` takes bge-m3 (Spanish and English), else nomic-embed-text, else none. Cost
  measured on CPU: about 0.47 s per card batched with bge-m3, about 2 900 cards for a 1 000-file repository, roughly 45 minutes the first time; later
  builds reuse the cache by text hash (3 minutes for 191 changed cards). The probe and the client use 127.0.0.1 (localhost took over 2 s on Windows).
- **Benchmark** (`tooling/bench/history-recall.mjs`, `spanish-tasks.json`): history tasks, leave-one-out, renames followed, optional Spanish task list and
  source-only view. What it taught: meaning alone ranks files poorly (recall@5 0.12) but finds the implementation files and the right past work; and a
  benchmark that drops moved files rewards files that never move (handoff, contract), so renames must be followed.
- **Not done / next**: the A/B with an agent doing the same task with and without the plan (the retrieval numbers are not a claim about code quality);
  a review check for violations of the project's own rules (`scout check` exists and could run per edit); embedding only the files a commit changed
  (today a rebuild reuses the cache but recomputes the index); a Spanish glossary for the lexical side.
