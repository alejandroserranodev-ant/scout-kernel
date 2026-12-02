# Changelog

Versions follow SemVer. `master` is the trunk and is always releasable; a release is an annotated tag on it (`vX.Y.Z`), and `backup/vX.Y.Z` keeps
that exact commit as a branch. Work happens on short-lived `feat/…` and `fix/…` branches that are merged into `master` and then deleted.

## 0.4.3 — 2026-12-01

The task plan, the edit review and embeddings by default.

- **Added** the workspace index (`scout index`): ranked full text of every file, the repository's commits with the files they created and changed,
  an outline of each file, and (with a local Ollama) vectors for files, commits and declarations.
- **Added** `scout locate`, `scout pack` (the plan of a task: where to edit, the layout to mirror, precedent from history, what to reuse, rules,
  contracts, how to verify, a digest), `scout digest`, `scout review` and `scout stats`.
- **Added** hooks: the plan on each task prompt, and a silent-unless-it-matters review after each edit (changed signature with dependents, a new
  declaration that resembles an existing one, an import that resolves to nothing).
- **Changed** embeddings are on by default and never required (`--embeddings auto`: bge-m3, else nomic-embed-text, else none); a missing index is
  built lexically at once and embedded in a separate process.
- **Changed** the Ollama probe and client use `127.0.0.1` (resolving `localhost` took over 2 s on Windows).
- **Added** `tooling/bench/history-recall.mjs`, a benchmark that uses a repository's own history as tasks (leave-one-out, renames followed), with an
  English set, a Spanish set and a source-only view.
- Measured on a 981-file repository: recall@5 0.58 against 0.49 for a word grep (English, 95 tasks); on 15 tasks asked in Spanish about English
  code, 0.15 against 0.07.

## 0.3.x and earlier

See `HANDOFF.md` section 5 (state by phase).
