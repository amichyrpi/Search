// Jobs with write access load this module only from the default branch.
const sizes = [
  [10, 'XS', '0e8a16', '0–9'], [30, 'S', '5ebd3e', '10–29'],
  [100, 'M', 'fbca04', '30–99'], [500, 'L', 'fe7d37', '100–499'],
  [1000, 'XL', 'd93f0b', '500–999'], [Infinity, 'XXL', 'b60205', '1,000+'],
]
const sizeLabels = sizes.map(([, size, color, range]) => ({
  name: 'size:' + size, color, description: range + ' changed lines (tests excluded in mixed PRs).',
}))
const vouchLabels = [
  {name: 'vouch:trusted', color: '1f883d', description: 'Trusted by repository permissions or the VOUCHED list.'},
  {name: 'vouch:unvouched', color: 'fbca04', description: 'Contributor has not been vouched for.'},
  {name: 'vouch:denounced', color: 'd1242f', description: 'Explicitly denounced in the VOUCHED list.'},
]

async function sync({github, context}, labels, number, next) {
  const api = github.rest.issues
  const repo = context.repo
  const existing = await github.paginate(api.listLabelsForRepo, {...repo, per_page: 100})
  for (const label of labels) {
    const current = existing.find(item => item.name === label.name)
    if (!current) {
      try { await api.createLabel({...repo, ...label}) }
      catch (err) {
        if (err.status !== 422) throw err
        await api.getLabel({...repo, name: label.name}) // Concurrent first run
      }
    } else if (current.color !== label.color || current.description !== label.description) {
      await api.updateLabel({...repo, ...label})
    }
  }
  if (!number) return
  const target = {...repo, issue_number: number}
  const applied = await github.paginate(api.listLabelsOnIssue, {...target, per_page: 100})
  if (!applied.some(item => item.name === next)) {
    await api.addLabels({...target, labels: [next]})
  }
  for (const {name} of applied) {
    if (name === next || !labels.some(item => item.name === name)) continue
    try { await api.removeLabel({...target, name}) }
    catch (err) { if (err.status !== 404) throw err }
  }
}

function sizeFor(total, production) {
  return 'size:' + sizes.find(([limit]) => (production || total) < limit)[1]
}

function vouchFor(status) {
  if (status === 'denounced') return 'vouch:denounced'
  if (['bot', 'collaborator', 'vouched'].includes(status)) return 'vouch:trusted'
  if (status === 'unknown') return 'vouch:unvouched'
  throw Error('Unexpected Vouch result')
}

function countChanges(git, range) {
  const args = ['diff', '--no-ext-diff', '--no-textconv', '--numstat',
    '--ignore-all-space', '--ignore-blank-lines', range]
  const count = text => text.split('\n').reduce((sum, line) => {
    const [added, deleted] = line.split('\t')
    return sum + (Number(added) || 0) + (Number(deleted) || 0)
  }, 0)
  const exclude = ['**/tests/**', '**/test/**', '**/__tests__/**', '**/*.test.*',
    '**/*.spec.*', '**/*.browser.*', '**/*.integration.*', '**/test_*.py',
    '**/*Tests.cs', '**/*Tests.swift'].map(pattern => ':(exclude,icase,glob)' + pattern)
  return sizeFor(count(git(...args)), count(git(...args, '--', '.', ...exclude)))
}

// workflow_run.pull_requests may be empty, especially for forks. Resolve
// the PR and author from GitHub rather than trusting artifacts from a PR.
async function targetPulls({github, context}) {
  const {eventName, payload, repo} = context
  if (eventName === 'issue_comment') return payload.issue?.pull_request ? [payload.issue] : []
  const options = {...repo, state: 'open', per_page: 100}
  if (eventName === 'push' || eventName === 'workflow_dispatch') {
    return github.paginate(github.rest.pulls.list, options)
  }
  const run = payload.workflow_run
  if (eventName !== 'workflow_run' || run?.event !== 'pull_request' ||
      !run.head_repository?.id || !run.head_branch || !run.head_sha) return []
  const owner = run.head_repository.owner?.login
  if (owner) options.head = owner + ':' + run.head_branch
  const pulls = await github.paginate(github.rest.pulls.list, options)
  return pulls.filter(pr => pr.head.repo?.id === run.head_repository.id &&
    pr.head.ref === run.head_branch && pr.head.sha === run.head_sha)
}

async function labelSize(env) {
  const pulls = await targetPulls(env)
  if (!pulls.length && env.context.eventName !== 'workflow_run') await sync(env, sizeLabels)
  for (const pr of pulls) await labelPullSize(env, pr)
}

async function labelPullSize(env, pr) {
  const {context, core} = env
  const {execFileSync} = require('node:child_process')
  const {mkdtempSync, rmSync} = require('node:fs')
  const dir = mkdtempSync(require('node:path').join(process.env.RUNNER_TEMP, 'size-'))
  const git = (...args) => execFileSync('git', ['-C', dir, ...args], {encoding: 'utf8', maxBuffer: 16777216})
  try {
    const remote = context.serverUrl + '/' + context.repo.owner + '/' + context.repo.repo + '.git'
    git('init', '--bare', '--quiet')
    git('fetch', '--no-tags', remote, pr.base.sha, 'refs/pull/' + pr.number + '/head:refs/pr/head')
    if (git('rev-parse', 'refs/pr/head').trim() !== pr.head.sha) return core.info('PR head changed')
    const label = countChanges(git, pr.base.sha + '...' + pr.head.sha)
    await sync(env, sizeLabels, pr.number, label)
  } finally { rmSync(dir, {recursive: true, force: true}) }
}

async function labelVouch(env, number, status) {
  await sync(env, vouchLabels, number, vouchFor(status))
}

module.exports = {targetPulls, labelSize, labelVouch, sizeFor, vouchFor, countChanges}
