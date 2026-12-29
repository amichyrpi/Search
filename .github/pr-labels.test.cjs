const test = require('node:test')
const assert = require('node:assert/strict')
const {targetPulls, countChanges, labelVouch, sizeFor, vouchFor} = require('./pr-labels.cjs')

const head = {repo: {id: 42}, ref: 'next', sha: 'a'.repeat(40)}
const pull = {number: 14, user: {login: 'author'}, head}
const run = {
  event: 'pull_request', head_repository: {...head.repo, owner: {login: 'fork'}},
  head_branch: head.ref, head_sha: head.sha, pull_requests: [],
}

function fixture(eventName, payload, pulls = [pull]) {
  const context = {eventName, payload, repo: {owner: 'owner', repo: 'Search'}}
  const queries = []
  const github = {
    rest: {pulls: {list: 'list'}},
    async paginate(method, options) {
      assert.equal(method, 'list')
      queries.push(options)
      return pulls
    },
  }
  return {context, github, queries}
}

test('a workflow run resolves the actual PR author even with an empty PR list', async () => {
  const others = [{repo: null}, {repo: {id: 41}}, {ref: 'main'}, {sha: 'b'.repeat(40)}]
  const env = fixture('workflow_run', {workflow_run: run}, [
    ...others.map(change => ({head: {...head, ...change}})), pull,
  ])
  assert.deepEqual(await targetPulls(env), [pull])
  assert.deepEqual(env.queries, [{...env.context.repo, state: 'open', per_page: 100, head: 'fork:next'}])
})

test('stale or unrelated events cannot relabel a newer PR', async () => {
  for (const change of [{event: 'push'}, {head_repository: null}, {head_sha: 'b'.repeat(40)}]) {
    const env = fixture('workflow_run', {workflow_run: {...run, ...change}})
    assert.deepEqual(await targetPulls(env), [])
  }
  assert.deepEqual(await targetPulls(fixture('issue_comment', {issue: {number: 1}})), [])
})

test('rechecks use the PR author and maintenance events list open PRs', async () => {
  const issue = {number: 14, user: pull.user, pull_request: {}}
  const payload = {issue, comment: {user: {login: 'commenter'}}}
  assert.deepEqual(await targetPulls(fixture('issue_comment', payload)), [issue])
  for (const event of ['push', 'workflow_dispatch']) {
    assert.deepEqual(await targetPulls(fixture(event, {})), [pull])
  }
})

test('vouch status replaces only the previous vouch label', async () => {
  for (const status of ['bot', 'collaborator', 'vouched']) assert.equal(vouchFor(status), 'vouch:trusted')
  assert.equal(vouchFor('unknown'), 'vouch:unvouched')
  assert.equal(vouchFor('denounced'), 'vouch:denounced')
  assert.throws(() => vouchFor(''))
  const changes = []
  const issues = {
    listLabelsForRepo: 'repo', listLabelsOnIssue: 'pr', createLabel: async () => {},
    addLabels: async ({issue_number, labels}) => changes.push([issue_number, ...labels]),
    removeLabel: async ({issue_number, name}) => changes.push([issue_number, name]),
  }
  const github = {
    rest: {issues},
    paginate: async method => method === 'repo' ? [] : [{name: 'size:S'}, {name: 'vouch:unvouched'}],
  }
  await labelVouch({github, context: fixture('workflow_run', {}).context}, 14, 'vouched')
  assert.deepEqual(changes, [[14, 'vouch:trusted'], [14, 'vouch:unvouched']])
})

test('size counts production lines in mixed PRs and all lines in test-only PRs', () => {
  assert.equal(sizeFor(9, 0), 'size:XS')
  assert.equal(sizeFor(1000, 1000), 'size:XXL')
  const diff = production => (...args) => args.includes('--') ? production : '20\t10\tTests/Case.cs\n-\t-\tasset.png\n' + production
  assert.equal(countChanges(diff('6\t4\tSources/App.cs\n'), 'base...head'), 'size:S')
  assert.equal(countChanges(diff(''), 'base...head'), 'size:M')
})
