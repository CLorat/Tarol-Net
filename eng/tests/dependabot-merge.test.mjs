// Every rule of eng/dependabot-merge.mjs refuses once; one pull request passes. The same file in the three framework repositories.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { held, notGreen, reasonAgainst, run, updates } from '../dependabot-merge.mjs';

const message = (...list) =>
  `Bump things\n\n---\nupdated-dependencies:\n${list
    .map(
      ([name, version, type]) =>
        `- dependency-name: "${name}"\n  dependency-version: ${version}\n  dependency-type: direct:production\n  update-type: version-update:semver-${type}\n`,
    )
    .join('')}...\n\nSigned-off-by: dependabot[bot] <support@github.com>`;

const repo = { full_name: 'o/r' };
const candidate = (change = {}) => ({
  pull: { user: { login: 'dependabot[bot]' }, head: { sha: 'abc', repo }, base: { repo }, mergeable: true },
  commits: [
    {
      author: { login: 'dependabot[bot]' },
      commit: { message: message(['vite', '8.4.5', 'patch']), verification: { verified: true } },
    },
  ],
  files: [{ filename: 'package.json' }, { filename: 'apps/docs/package.json' }, { filename: 'pnpm-lock.yaml' }],
  ...change,
});
const green = (name) => ({ name, status: 'completed', conclusion: 'success', app: { slug: 'github-actions' } });

test('reads the updates of a group', () => {
  assert.deepEqual(updates(message(['@a/b', '1.2.3', 'minor'], ['c', '2.0.0', 'major'])), [
    { name: '@a/b', version: '1.2.3', type: 'version-update:semver-minor' },
    { name: 'c', version: '2.0.0', type: 'version-update:semver-major' },
  ]);
  assert.deepEqual(updates('Bump things'), []);
});

test('takes minor and patch updates, and patches before 1.0', () => {
  for (const [version, type] of [
    ['1.3.0', 'minor'],
    ['1.2.4', 'patch'],
    ['0.28.3', 'patch'],
    ['10.0.1', 'minor'],
  ]) {
    assert.equal(reasonAgainst({ name: 'x', version, type: `version-update:semver-${type}` }), undefined);
  }
});

test('leaves the others to a person', () => {
  const type = 'version-update:semver-patch';
  assert.match(
    reasonAgainst({ name: 'x', version: '2.0.0', type: 'version-update:semver-major' }),
    /not a minor or patch/,
  );
  assert.match(reasonAgainst({ name: 'x', version: '1.0.1', type: '' }), /not a minor or patch/);
  assert.match(reasonAgainst({ name: 'x', version: '0.29.0', type: 'version-update:semver-minor' }), /before 1\.0/);
  assert.match(reasonAgainst({ name: 'x', version: '1.0.1-rc.1', type }), /pre-release/);
  assert.match(reasonAgainst({ name: 'x', version: '1.0.1', type }, ['x']), /by hand/);
  assert.match(reasonAgainst({ name: 'x', version: '', type }), /without a name or version/);
});

test('holds what is not purely a Dependabot update of manifests', () => {
  assert.deepEqual(held(candidate()), []);
  const [commit] = candidate().commits;
  const { pull } = candidate();
  const refused = {
    'another author': { pull: { ...pull, user: { login: 'someone' } } },
    'a fork': { pull: { ...pull, head: { sha: 'abc', repo: { full_name: 'x/r' } } } },
    'a second commit': { commits: [commit, commit] },
    'a commit by a person': { commits: [{ ...commit, author: { login: 'someone' } }] },
    'an unsigned commit': { commits: [{ ...commit, commit: { ...commit.commit, verification: { verified: false } } }] },
    'a workflow': { files: [{ filename: '.github/workflows/ci.yml' }] },
    'source code': { files: [{ filename: 'package.json' }, { filename: 'src/index.ts' }] },
    'no list of updates': { commits: [{ ...commit, commit: { ...commit.commit, message: 'Bump things' } }] },
    'one major in a group': {
      commits: [
        { ...commit, commit: { ...commit.commit, message: message(['a', '1.0.1', 'patch'], ['b', '2.0.0', 'major']) } },
      ],
    },
  };
  for (const [name, change] of Object.entries(refused)) assert.notDeepEqual(held(candidate(change)), [], name);
});

test('green means: every required check succeeded and none failed', () => {
  assert.deepEqual(notGreen([green('build'), { ...green('deploy'), conclusion: 'skipped' }], ['build']), []);
  assert.deepEqual(notGreen([], ['build']), ['build: has not succeeded']);
  assert.deepEqual(notGreen([{ ...green('build'), conclusion: 'skipped' }], ['build']), ['build: has not succeeded']);
  assert.deepEqual(notGreen([{ ...green('build'), app: { slug: 'other' } }], ['build']), ['build: has not succeeded']);
  assert.deepEqual(notGreen([green('build'), { ...green('visual'), conclusion: 'failure' }], ['build']), [
    'visual: failure',
  ]);
  assert.deepEqual(notGreen([{ ...green('build'), status: 'in_progress', conclusion: null }], ['build']), [
    'build: in_progress',
  ]);
});

/** A repository with two pull requests that may be merged. */
function play({ ci = [{ conclusion: 'success' }], checks = [green('build')], mergeable = true, ...options } = {}) {
  const writes = [];
  const said = [];
  const { pull, commits, files } = candidate();
  const api = (method, path, body) => {
    if (method !== 'GET') return void writes.push([method, path.replace('repos/o/r/', ''), body]);
    if (path.endsWith('/commits/main')) return { sha: 'main-sha' };
    if (path.includes('/workflows/ci.yml/runs?')) {
      assert.match(path, /head_sha=main-sha/);
      return { workflow_runs: ci };
    }
    if (path.includes('/check-runs')) return { check_runs: checks, total_count: checks.length };
    if (path.includes('/pulls?')) return [1, 2].map((number) => ({ number, title: 'Bump', user: pull.user }));
    if (path.includes('/commits?')) return commits;
    if (path.includes('/files?')) return files;
    return { ...pull, mergeable };
  };
  const settings = {
    repository: 'o/r',
    required: ['build'],
    byHand: [],
    after: ['ci.yml', 'codeql.yml'],
    dryRun: false,
  };
  const merged = run({ api, say: (line) => said.push(line), ...settings, ...options });
  return { merged, writes, said: said.join('\n') };
}

test('merges one, at the commit it read, and starts the workflows on main', () => {
  const { merged, writes } = play();
  assert.equal(merged, 1);
  assert.deepEqual(writes, [
    ['PUT', 'pulls/1/merge', { merge_method: 'merge', sha: 'abc' }],
    ['POST', 'actions/workflows/ci.yml/dispatches', { ref: 'main' }],
    ['POST', 'actions/workflows/codeql.yml/dispatches', { ref: 'main' }],
  ]);
});

test('merges nothing while main is red or running', () => {
  assert.deepEqual(play({ ci: [{ conclusion: 'failure' }] }).writes, []);
  assert.deepEqual(play({ ci: [{ conclusion: null, status: 'in_progress' }] }).writes, []);
});

test("starts the CI that main's head never had, and merges nothing", () => {
  assert.deepEqual(play({ ci: [] }).writes, [['POST', 'actions/workflows/ci.yml/dispatches', { ref: 'main' }]]);
});

test('merges nothing with a red check, a conflict, or a package kept for a person', () => {
  assert.deepEqual(play({ checks: [{ ...green('build'), conclusion: 'failure' }] }).writes, []);
  assert.deepEqual(play({ mergeable: false }).writes, []);
  assert.deepEqual(play({ mergeable: null }).writes, []);
  assert.deepEqual(play({ byHand: ['vite'] }).writes, []);
});

test('a dry run changes nothing', () => {
  const { writes, said } = play({ dryRun: true });
  assert.deepEqual(writes, []);
  assert.match(said, /would be merged/);
});

test('refuses to run without required checks', () => {
  assert.throws(() => play({ required: [] }), /must not be empty/);
});
