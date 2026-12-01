// Retrieval quality on a project's own history: each past commit is a task (its subject) whose answer is known (the files it changed).
// Arms: `grep` (what an agent does without Scout: grep the task's words, rank files by how many words match) and one arm per Scout
// command. Reports recall@5/@10, hit@5, MRR and the tokens each answer costs. Nothing here is specific to one project.
//
//   node tooling/bench/history-recall.mjs --repo <git repo> --kernel <kernel> --scout "dotnet <path>/scout.dll" \
//        [--arms grep,brief,pack] [--n 40] [--report out.json]
import { execFileSync, spawnSync } from 'node:child_process';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';

const args = Object.fromEntries(
  process.argv.slice(2).reduce((pairs, value, index, all) => (value.startsWith('--') ? [...pairs, [value.slice(2), all[index + 1]]] : pairs), []),
);
const repo = path.resolve(args.repo ?? '.');
const kernel = args.kernel;
const scout = (args.scout ?? process.env.SCOUT_COMMAND ?? '').split(' ');
const arms = (args.arms ?? 'grep,brief').split(',');
const sample = Number(args.n ?? 40);
const CHARS_PER_TOKEN = 4;
const SOURCE = /\.(ts|tsx|js|jsx|mjs|cjs|cs|py|sql|css|json|ya?ml)$/i;
const DOCUMENTS = /(^|\/)(docs|tasks)\/|\.md$/i;
// With --source-only the question becomes "which code does the task touch": documents, the handoff and the task board are left out of both the answer and the lists.
const keep = (file) => !args['source-only'] || (SOURCE.test(file) && !DOCUMENTS.test(file) && !/(^|\/)(HANDOFF|package-lock)/i.test(file));
const STOP = new Set('with from that this into when then than they them have been were what which while without about after before make makes made using used uses also each only same more most other some such their there these those will would should could'.split(' '));

const git = (...gitArgs) => execFileSync('git', gitArgs, { cwd: repo, encoding: 'utf8', maxBuffer: 1 << 26 }).trim();

/** Where each path the commit touched lives now: renames and moves since the commit are followed, so a file the project later reorganised still counts. */
function currentNames(full, files) {
  const moved = new Map();
  for (const line of git('diff', '-M', '--name-status', full, 'HEAD').split('\n')) {
    const [status, from, to] = line.split('\t');
    if (status?.startsWith('R') && from && to) moved.set(from, to);
  }
  return files.map((file) => moved.get(file) ?? file).filter((file) => existsSync(path.join(repo, file)));
}

function tasks() {
  if (args.tasks) {
    // A fixed list of tasks, written in another language: the answer is still what the named commit changed.
    return JSON.parse(readFileSync(args.tasks, 'utf8')).tasks.map((task) => {
      const full = git('rev-parse', task.hash);
      const files = currentNames(full, git('diff-tree', '--no-commit-id', '--name-only', '-r', '--root', full).split('\n').filter(Boolean));
      return { hash: task.hash, full, subject: task.subject, files };
    });
  }
  const log = git('log', '--no-merges', '--format=%H|%s', '-n', '700').split('\n');
  const found = [];
  for (const line of log) {
    const [hash, ...rest] = line.split('|');
    const subject = rest.join('|').replace(/^\w+(\([^)]*\))?!?:\s*/, '');
    if (subject.split(/\s+/).length < 5 || /^(chore\(tasks\)|rebuild|merge)/i.test(line.slice(41))) continue;
    const files = currentNames(hash, git('diff-tree', '--no-commit-id', '--name-only', '-r', '--root', hash)
      .split('\n').filter((file) => file && !/(package-lock|\.pdf$|\.png$|\/sources\/)/.test(file)));
    if (files.length >= 2 && files.length <= 8) found.push({ hash: hash.slice(0, 8), full: hash, subject, files });
  }
  const step = Math.max(1, Math.floor(found.length / sample));
  return found.filter((_, index) => index % step === 0).slice(0, sample);
}

function grepArm(task) {
  const words = [...new Set(task.subject.toLowerCase().match(/[a-z][a-z0-9_-]{3,}/g) ?? [])].filter((word) => !STOP.has(word));
  const score = new Map();
  for (const word of words) {
    const out = spawnSync('git', ['grep', '-il', '-E', word], { cwd: repo, encoding: 'utf8', maxBuffer: 1 << 26 }).stdout ?? '';
    for (const file of out.split('\n').filter(Boolean)) score.set(file, (score.get(file) ?? 0) + 1);
  }
  const ranked = [...score].sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0])).map(([file]) => file);
  // What the agent would have to read to act on it: the matched file names plus the first matching lines are small, but it still opens the top files.
  return { files: ranked, tokens: Math.ceil(ranked.slice(0, 5).length * 600) };
}

function scoutArm(verb) {
  return (task) => {
    const extra = verb === 'brief' ? ['--json', '--limit', '15', '--max-tokens', '4000'] : ['--json', '--limit', '10', '--exclude-commit', task.full, ...(verb === 'locate' && process.env.BENCH_NO_EMBEDDINGS ? ['--no-embeddings'] : [])];
    const run = spawnSync(scout[0], [...scout.slice(1), verb, task.subject, '--kernel', kernel, '--repository', repo, ...extra], { encoding: 'utf8', maxBuffer: 1 << 26 });
    try {
      const result = JSON.parse(run.stdout);
      const sites = result.Sites ?? result.sites ?? result.files ?? [];
      const files = [...new Set(sites.map((site) => (typeof site === 'string' ? site : site.RelativePath ?? site.path)).filter(Boolean))];
      return { files, tokens: Math.ceil(run.stdout.length / CHARS_PER_TOKEN) };
    } catch {
      return { files: [], tokens: 0 };
    }
  };
}

const adapters = { grep: grepArm, brief: scoutArm('brief'), locate: scoutArm('locate'), pack: scoutArm('pack') };
const set = tasks().map((task) => ({ ...task, files: task.files.filter(keep) })).filter((task) => task.files.length > 0);
const report = {};
const details = [];
for (const arm of arms) {
  let recall5 = 0, recall10 = 0, hit5 = 0, mrr = 0, tokens = 0;
  for (const task of set) {
    const answer = adapters[arm](task);
    const files = answer.files.filter(keep);
    const cost = answer.tokens;
    details.push({ arm, hash: task.hash, subject: task.subject, truth: task.files, top: files.slice(0, 8) });
    const truth = new Set(task.files);
    const rank = (limit) => files.slice(0, limit).filter((file) => truth.has(file)).length / truth.size;
    recall5 += rank(5);
    recall10 += rank(10);
    hit5 += files.slice(0, 5).some((file) => truth.has(file)) ? 1 : 0;
    const first = files.findIndex((file) => truth.has(file));
    mrr += first >= 0 ? 1 / (first + 1) : 0;
    tokens += cost;
  }
  const n = set.length;
  report[arm] = { tasks: n, recall5: +(recall5 / n).toFixed(3), recall10: +(recall10 / n).toFixed(3), hit5: +(hit5 / n).toFixed(3), mrr: +(mrr / n).toFixed(3), avgTokens: Math.round(tokens / n) };
  console.log(arm.padEnd(8), JSON.stringify(report[arm]));
}
if (args.report) writeFileSync(args.report, JSON.stringify({ tasks: set, report, details }, null, 2));
