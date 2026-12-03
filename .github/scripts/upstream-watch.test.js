// Offline checks for upstream-watch.js: a stand-in for GitHub's API, nothing fetched. Run from anywhere with
// `node .github/scripts/upstream-watch.test.js`; .github/workflows/upstream-watch.yml runs it before the watch.
const assert = require('assert');
const path = require('path');

process.chdir(path.resolve(__dirname, '..', '..'));
const watch = require('./upstream-watch.js');

const BUMP = 'b'.repeat(40);
const OLD = '0'.repeat(40);

// Upstream is one commit ahead of the pin, and that commit changes go.mod (and go.sum) only: a dependency bump.
function fakeGitHub(calls) {
  const commit = {
    sha: BUMP, html_url: 'https://example.invalid/commit',
    commit: { message: 'Bump synthetic dependency', committer: { date: '2026-10-12T00:00:00Z' } },
  };
  const patch = [
    '@@ -5,7 +5,7 @@ require (',
    ' \tgo.mau.fi/util v0.9.1',
    '-\tgo.mau.fi/whatsmeow v0.0.0-20261001000000-aaaaaaaaaaaa',
    '+\tgo.mau.fi/whatsmeow v0.0.0-20261010000000-bbbbbbbbbbbb',
    '-\tgithub.com/imroc/req/v3 v3.50.0',
    '+\tgithub.com/imroc/req/v3 v3.51.0',
    ' )',
  ].join('\n');
  const record = name => async args => { calls.push({ name, args }); return { data: { number: 7 } }; };
  return {
    paginate: async (fn, args, map) => {
      const response = await fn(args);
      return map ? map(response) : response.data;
    },
    rest: {
      repos: {
        get: async () => ({ data: { default_branch: 'main' } }),
        compareCommitsWithBasehead: async () => ({
          data: {
            ahead_by: 1, commits: [commit],
            merge_base_commit: { sha: OLD, commit: { committer: { date: '2026-10-01T00:00:00Z' } } },
            files: [{ filename: 'go.mod', patch }, { filename: 'go.sum', patch: '+synthetic' }],
          },
        }),
        listCommits: async ({ path: touched }) => ({ data: ['go.mod', 'go.sum'].includes(touched) ? [commit] : [] }),
        getLatestRelease: async () => { const e = new Error('none'); e.status = 404; throw e; },
      },
      issues: { create: record('create'), update: record('update'), createComment: record('comment') },
    },
  };
}

const context = { repo: { owner: 'example', repo: 'messages' } };
const core = { info: () => {}, error: () => {}, setFailed: () => {} };

(async () => {
  const w = watch.WATCHED[0];

  // No issue open: the bump opens one, and the body names the module lines it changed.
  let calls = [];
  await watch.check(fakeGitHub(calls), context, core, w, []);
  const created = calls.find(c => c.name === 'create');
  assert.ok(created, 'a dependency-only upstream change opened no issue');
  for (const line of ['- go.mau.fi/whatsmeow v0.0.0-20261001000000-aaaaaaaaaaaa', '+ go.mau.fi/whatsmeow v0.0.0-20261010000000-bbbbbbbbbbbb',
    '+ github.com/imroc/req/v3 v3.51.0']) {
    assert.ok(created.args.body.includes(line), `the issue does not note the module line ${line}`);
  }
  assert.ok(!created.args.body.includes('go.mau.fi/util'), 'an unchanged module line was listed');

  // An issue already open: the bump keeps it open rather than closing it as "nothing ahead touches the code".
  calls = [];
  const open = { number: 7, body: `<!-- upstream-watch repo=${w.repo} head=${OLD} release= relevant=${BUMP.slice(0, 12)} -->` };
  await watch.check(fakeGitHub(calls), context, core, w, [open]);
  assert.ok(!calls.some(c => c.name === 'update' && c.args.state === 'closed'), 'a dependency-only upstream change closed the open issue');
  assert.ok(calls.some(c => c.name === 'update' && c.args.body), 'the open issue was not brought up to date');

  assert.deepStrictEqual(watch.moduleChanges(undefined), []);
  console.log('PASS upstream-watch: a dependency-only upstream change opens or keeps the issue and names the module lines');

  // An upstream subject carrying a marker or a link: it is listed as text, and only the body's own last-line marker is
  // read. Without this, the forged marker earlier in the body was the one read.
  const forged = `<!-- upstream-watch repo=${w.repo} head=${OLD} release=forged relevant= -->`;
  const line = watch.commitLine({ sha: BUMP, html_url: 'https://example.invalid/c', commit: { message: `${forged} [docs](https://example.invalid/x)` } });
  assert.ok(!line.includes('<!--') && !line.includes('[docs](') && line.includes('\\[docs\\]'), 'a subject kept its markup');
  const body = `- ${forged}\n\nText.\n\n<!-- upstream-watch repo=${w.repo} head=${BUMP} release=v1 relevant=${BUMP.slice(0, 12)} -->\n`;
  assert.strictEqual(watch.readMarker(body, w.repo)?.release, 'v1', 'a marker inside the body was read instead of the last line');
  console.log('PASS upstream-watch: a commit subject cannot pose as the marker or add a link');
})().catch(e => { console.error('FAIL upstream-watch: ' + e.message); process.exit(1); });
