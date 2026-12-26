#!/usr/bin/env node
// Merges a Dependabot pull request that is safe to take without a person (.github/workflows/dependabot-merge.yml).
// The same file in Tarol-Net, Tarol-Svelte and Tarol-Language; what differs is in each workflow's `env`.
//
//   REQUIRED  the checks that must have succeeded, one per line; every other check must not have failed either
//   BY_HAND   packages a person always merges, one per line
//   AFTER     the workflows to start on main after a merge, one per line; the first one is the CI that must be green on main
//   DRY_RUN   "true": say what would happen, change nothing
//
// At most one merge per run, and none while main is not green: every merge is proved on main before the next one.
import { execFileSync } from 'node:child_process';
import { appendFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

const bot = 'dependabot[bot]';

/** Manifests and lockfiles. Workflows are not among them: they hold the rights to publish, and GITHUB_TOKEN may not change them. */
const manifest = /^(.+\/)?(Directory\.Packages\.props|package\.json|pnpm-lock\.yaml|package-lock\.json)$/;

/** The updates that Dependabot lists at the end of its commit message. */
export function updates(message) {
  const block = /^---\nupdated-dependencies:\n([\s\S]*?)^\.\.\.$/m.exec(message)?.[1] ?? '';
  return block
    .split(/^- /m)
    .slice(1)
    .map((entry) => {
      const field = (name) => new RegExp(`^ *${name}: *["']?([^"'\\n]+)`, 'm').exec(entry)?.[1].trim() ?? '';
      return { name: field('dependency-name'), version: field('dependency-version'), type: field('update-type') };
    });
}

/** Why one update needs a person, or undefined. */
export function reasonAgainst({ name, version, type }, byHand = []) {
  if (!name || !version) return 'an update without a name or version';
  if (byHand.includes(name)) return `${name} is always merged by hand`;
  if (version.includes('-')) return `${name} ${version} is a pre-release`;
  if (type === 'version-update:semver-patch') return undefined;
  if (type !== 'version-update:semver-minor') return `${name} ${version} is not a minor or patch update`;
  // before 1.0 a minor version may break
  return /^v?0\./.test(version) ? `${name} ${version} is a minor update before 1.0` : undefined;
}

/** Why a pull request needs a person whatever its checks say; empty when it does not. */
export function held({ pull, commits, files }, byHand = []) {
  const reasons = [];
  if (pull.user.login !== bot || pull.head.repo?.full_name !== pull.base.repo.full_name)
    reasons.push('not from Dependabot');
  if (commits.length !== 1 || commits[0].author?.login !== bot || !commits[0].commit.verification?.verified) {
    reasons.push("not exactly one commit, signed as Dependabot's");
  }
  const other = files.map((file) => file.filename).filter((name) => !manifest.test(name));
  if (files.length === 0 || other.length > 0)
    reasons.push(`changes more than manifests: ${other.join(', ') || 'unknown'}`);
  const list = updates(commits[0]?.commit.message ?? '');
  if (list.length === 0) reasons.push('no list of updates in the commit message');
  return [...reasons, ...list.map((update) => reasonAgainst(update, byHand)).filter(Boolean)];
}

/** Why the checks are not green; empty when they are. */
export function notGreen(checks, required) {
  const reasons = checks
    .filter((check) => check.status !== 'completed' || !['success', 'skipped'].includes(check.conclusion))
    .map((check) => `${check.name}: ${check.status === 'completed' ? check.conclusion : check.status}`);
  for (const name of required) {
    const found = checks.some((c) => c.name === name && c.app?.slug === 'github-actions' && c.conclusion === 'success');
    if (!found && !reasons.some((reason) => reason.startsWith(`${name}: `))) reasons.push(`${name}: has not succeeded`);
  }
  return reasons;
}

/** Runs once. `api(method, path, body?)` answers the parsed JSON; `say` writes one line of the report. */
export function run({ api, say, repository, required, byHand, after, dryRun }) {
  if (required.length === 0 || after.length === 0) throw new Error('REQUIRED and AFTER must not be empty');
  const repo = `repos/${repository}`;
  const start = (workflow) => {
    if (!dryRun) api('POST', `${repo}/actions/workflows/${workflow}/dispatches`, { ref: 'main' });
  };

  const main = api('GET', `${repo}/commits/main`).sha;
  const ci = api('GET', `${repo}/actions/workflows/${after[0]}/runs?branch=main&head_sha=${main}&per_page=1`)
    .workflow_runs[0];
  if (!ci) {
    start(after[0]);
    say(`Nothing merged: ${after[0]} never ran on main's head, started it`);
    return undefined;
  }
  if (ci.conclusion !== 'success') {
    say(`Nothing merged: ${after[0]} on main is ${ci.conclusion ?? ci.status}`);
    return undefined;
  }

  const open = api('GET', `${repo}/pulls?state=open&base=main&sort=created&direction=asc&per_page=100`);
  for (const { number, title, user } of open) {
    if (user.login !== bot) continue;
    const pull = api('GET', `${repo}/pulls/${number}`);
    const commits = api('GET', `${repo}/pulls/${number}/commits?per_page=100`);
    const files = api('GET', `${repo}/pulls/${number}/files?per_page=100`);
    const byPerson = held({ pull, commits, files }, byHand);
    if (byPerson.length > 0) {
      say(`#${number} ${title}: for a person (${byPerson.join('; ')})`);
      continue;
    }
    const { check_runs: checks, total_count: total } = api(
      'GET',
      `${repo}/commits/${pull.head.sha}/check-runs?per_page=100`,
    );
    const waiting = notGreen(checks, required);
    if (total > checks.length) waiting.push('more than 100 checks');
    if (pull.mergeable !== true)
      waiting.push(
        pull.mergeable === false ? 'conflicts with main, Dependabot rebases it' : 'mergeability not known yet',
      );
    if (waiting.length > 0) {
      say(`#${number} ${title}: not green (${waiting.join('; ')})`);
      continue;
    }
    // `sha`: refused when the branch moved since it was read
    if (!dryRun) api('PUT', `${repo}/pulls/${number}/merge`, { merge_method: 'merge', sha: pull.head.sha });
    say(`#${number} ${title}: ${dryRun ? 'would be merged' : 'merged'}`);
    // a merge with GITHUB_TOKEN starts no workflow by itself
    after.forEach(start);
    return number;
  }
  say('Nothing to merge');
  return undefined;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const lines = (name) =>
    (process.env[name] ?? '')
      .split('\n')
      .map((line) => line.trim())
      .filter(Boolean);
  run({
    api(method, path, body) {
      const args = ['api', '-X', method, path, ...(body ? ['--input', '-'] : [])];
      const answer = execFileSync('gh', args, {
        input: body ? JSON.stringify(body) : '',
        encoding: 'utf8',
        maxBuffer: 1 << 28,
      });
      return answer ? JSON.parse(answer) : undefined;
    },
    say(line) {
      console.log(line);
      if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, `- ${line}\n`);
    },
    repository: process.env.GITHUB_REPOSITORY,
    required: lines('REQUIRED'),
    byHand: lines('BY_HAND'),
    after: lines('AFTER'),
    dryRun: process.env.DRY_RUN === 'true',
  });
}
