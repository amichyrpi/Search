const { execFileSync } = require('node:child_process')
const fs = require('node:fs')
const path = require('node:path')
const git = (...args) => execFileSync('git', args, { encoding: 'utf8' }).trim()

function releaseNotes(tag) {
  if (!/^v(?:0|[1-9]\d*)(?:\.(?:0|[1-9]\d*)){2}$/.test(tag)) throw Error('Invalid Windows release tag')
  const curated = path.join(__dirname, tag + '.md')
  let body
  if (fs.existsSync(curated)) {
    body = fs.readFileSync(curated, 'utf8').replace(/\r\n/g, '\n').trim()
  } else {
    const previous = git('describe', '--tags', '--abbrev=0', '--match', 'v[0-9]*.[0-9]*.[0-9]*', '--exclude', '*-*', '--always', 'HEAD^')
    const commits = git('log', '--no-merges', '--format=%s', previous + '..HEAD')
    const sections = { Added: [], Changed: [], Fixed: [] }
    for (const subject of commits.split('\n').filter(Boolean)) {
      const group = /^(fix|repair|resolve|correct|prevent|restore)/i.test(subject) ? 'Fixed'
        : /^(feat|add|introduce|support|enable)/i.test(subject) ? 'Added' : 'Changed'
      // Commit subjects are text, not Markdown, mentions or HTML.
      sections[group].push('- ' + subject.replace(/([\\`*_{}[\]()<>@#~|])/g, '\\$1'))
    }
    const populated = Object.entries(sections).filter(([, items]) => items.length)
    const summary = populated[0]?.[1][0].slice(2) || 'A new Windows release is ready.'
    body = '**' + summary + '**'
    for (const [name, items] of populated) body += '\n\n### ' + name + '\n\n' + items.slice(0, 40).join('\n')
    body += '\n\n[All changes since the previous build](https://github.com/amichyrpi/Search/compare/' +
      encodeURIComponent(previous) + '...' + tag + ')'
  }
  const install = 'Search installs updates while you browse and restarts when it can restore your session safely.'
  const asset = (label, file) => `[${label}](https://github.com/amichyrpi/Search/releases/download/${tag}/${file})`
  const downloads = ['### Windows downloads', '',
    'For a first install or an older build, choose the installer that matches **Settings > System > About > System type** in Windows.',
    '', '| Processor | Installer | Portable app | Debug symbols |',
    '| --- | --- | --- | --- |', ...['x64', 'arm64'].map(arch => {
      const base = `Search-${tag.slice(1)}-win-${arch}`
      return `| ${arch === 'arm64' ? 'ARM64' : 'x64'} | ${asset('Setup', 'SearchInstall-' + arch + '.exe')} | ` +
        `${asset('ZIP', base + '.zip')} | ${asset('PDB ZIP', base + '-PDB.zip')} |`
    }), '', 'The PDB files help diagnose crashes. Search handles the .update files automatically.'].join('\n')
  const requirements = 'For a first install, Windows x64 and ARM64 use the [.NET 8 Desktop Runtime]' +
    '(https://dotnet.microsoft.com/download/dotnet/8.0) and [WebView2 Evergreen]' +
    '(https://developer.microsoft.com/microsoft-edge/webview2/).'
  const [intro, ...details] = body.split('\n\n')
  return [intro, install, ...details, downloads, requirements].join('\n\n') + '\n'
}

if (require.main === module) fs.writeFileSync(process.argv[3], releaseNotes(process.argv[2]))
module.exports = releaseNotes
