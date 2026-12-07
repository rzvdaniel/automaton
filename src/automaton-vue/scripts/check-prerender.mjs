// Fails the build when a prerendered marketing page lacks its real content or per-route meta tags
// (crawlers and link previews read this HTML).
import fs from 'node:fs'
import path from 'node:path'

const dist = path.resolve('dist')
const pages = [
  ['index.html', 'A small cloud of your own', 'https://automaton.monster/'],
  ['product/index.html', 'Five parts.', 'https://automaton.monster/product'],
  ['use-cases/index.html', 'Small apps that matter.', 'https://automaton.monster/use-cases'],
  ['how-catalogs-work/index.html', 'Apps as source code.', 'https://automaton.monster/how-catalogs-work'],
  ['spec/index.html', 'An open catalog format', 'https://automaton.monster/spec'],
  ['how-setup-works/index.html', 'From a rented server to your first app.', 'https://automaton.monster/how-setup-works'],
  ['roadmap/index.html', 'Where Automaton is going.', 'https://automaton.monster/roadmap'],
  ['get-started/index.html', 'Pick how you want to begin', 'https://automaton.monster/get-started'],
  ['cli/index.html', 'One CLI to create, deploy and publish apps on your own server.', 'https://automaton.monster/cli'],
  ['hire/index.html', 'I build and run software people can host themselves.', 'https://automaton.monster/hire'],
  ['pricing/index.html', 'Own your installation.', 'https://automaton.monster/pricing'],
  ['catalog/index.html', 'Official catalog · free to install', 'https://automaton.monster/catalog'],
  ['live/index.html', 'Public apps · this server', 'https://automaton.monster/live'],
  ['404/index.html', 'Page not found', 'https://automaton.monster/404'],
]

let failed = false
for (const [file, text, canonical] of pages) {
  const full = path.join(dist, file)
  const html = fs.existsSync(full) ? fs.readFileSync(full, 'utf8') : ''
  const bodyStart = html.indexOf('<body')
  const body = bodyStart >= 0 ? html.slice(bodyStart) : ''
  const problems = []
  if (!body.includes(text)) problems.push(`body lacks "${text}"`)
  if (/<div id="app"><\/div>/.test(html)) problems.push('empty app root')
  if (!/<title>[^<]+<\/title>/.test(html)) problems.push('no <title>')
  if (!html.includes(`rel="canonical" href="${canonical}"`)) problems.push(`no canonical ${canonical}`)
  if (!html.includes('property="og:title"')) problems.push('no og:title')
  if (problems.length) {
    console.error(`Prerender check failed: ${file}: ${problems.join('; ')}`)
    failed = true
  }
}
// Every item in ROADMAP.md must reach the page (the parser skips lines that do not match).
const items = (fs.readFileSync(path.resolve('..', '..', 'ROADMAP.md'), 'utf8').match(/^- .+\(\[#\d+\]\(https:\/\/github\.com\/.+\)\)\s*$/gm) ?? []).length
const rendered = (fs.readFileSync(path.join(dist, 'roadmap/index.html'), 'utf8').match(/href="https:\/\/github\.com\/[^"]+\/issues\/\d+"/g) ?? []).length
const listed = (fs.readFileSync(path.resolve('..', '..', 'ROADMAP.md'), 'utf8').match(/^- /gm) ?? []).length
if (rendered !== listed || items !== listed) {
  console.error(`Prerender check failed: roadmap lists ${listed} items, ${items} parse, ${rendered} render`)
  failed = true
}
if (failed) process.exit(1)
console.log('Prerender check passed')
