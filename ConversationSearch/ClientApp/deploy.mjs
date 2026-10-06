// Packs ../wwwroot as web resources <prefix>_/conversationsearch/ into the solution in ../../Solution and imports it
// into the given environment, which must be the one selected in the active pac profile (pac auth select). No secrets.
// Usage: npm run build && npm run deploy -- https://ORG.crm.dynamics.com
import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { cpSync, existsSync, mkdirSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { dirname, extname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const targetEnvironment = process.argv[2]
if (!targetEnvironment?.startsWith('https://')) {
  console.error('Usage: npm run deploy -- https://ORG.crm.dynamics.com (target environment, required)')
  process.exit(1)
}
const here = dirname(fileURLToPath(import.meta.url))
const wwwroot = join(here, '../wwwroot')
const solution = join(here, '../../Solution')
const manifestPath = join(solution, 'src/Other/Solution.xml')
const manifest = readFileSync(manifestPath, 'utf8')
const uniqueName = manifest.match(/<UniqueName>(\w+)<\/UniqueName>/)[1] // the first one belongs to the solution
const prefix = manifest.match(/<CustomizationPrefix>(\w+)<\/CustomizationPrefix>/)[1]
const folder = `${prefix}_/conversationsearch`
const types = { '.html': 1, '.css': 2, '.js': 3, '.png': 5, '.ico': 10, '.svg': 11 }

// Id derived from the name, so every import updates the same web resource instead of creating a new one.
const stableWebResourceId = name => {
  const hash = createHash('md5').update(name).digest('hex')
  return `${hash.slice(0, 8)}-${hash.slice(8, 12)}-${hash.slice(12, 16)}-${hash.slice(16, 20)}-${hash.slice(20)}`
}

rmSync(join(solution, 'src/WebResources'), { recursive: true, force: true })
const names = []
for (const file of readdirSync(wwwroot, { recursive: true }).map(filePath => filePath.replaceAll('\\', '/'))) {
  const type = types[extname(file)]
  if (!type) continue
  const name = `${folder}/${file}`
  const destination = join(solution, 'src/WebResources', name)
  mkdirSync(dirname(destination), { recursive: true })
  cpSync(join(wwwroot, file), destination)
  writeFileSync(`${destination}.data.xml`, `<?xml version="1.0" encoding="utf-8"?>
<WebResource xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <WebResourceId>{${stableWebResourceId(name)}}</WebResourceId>
  <Name>${name}</Name>
  <DisplayName>${name}</DisplayName>
  <LanguageCode>0</LanguageCode>
  <WebResourceType>${type}</WebResourceType>
  <IntroducedVersion>1.0</IntroducedVersion>
  <IsEnabledForMobileClient>0</IsEnabledForMobileClient>
  <IsAvailableForMobileOffline>0</IsAvailableForMobileOffline>
  <IsCustomizable>1</IsCustomizable>
  <CanBeDeleted>1</CanBeDeleted>
  <IsHidden>0</IsHidden>
  <FileName>/WebResources/${name}</FileName>
</WebResource>
`)
  names.push(name)
}

// Web resources (61) generated above and environment variables (380) versioned in src/environmentvariabledefinitions.
const variables = readdirSync(join(solution, 'src/environmentvariabledefinitions'))
const components = [
  ...names.map(name => `\n      <RootComponent type="61" schemaName="${name}" behavior="0" />`),
  ...variables.map(variable => `\n      <RootComponent type="380" schemaName="${variable}" behavior="0" />`),
].join('')
writeFileSync(manifestPath, manifest.replace(/<RootComponents\s*\/>|<RootComponents>[\s\S]*?<\/RootComponents>/,
  `<RootComponents>${components}\n    </RootComponents>`))

const zip = join(solution, 'bin', `${uniqueName}.zip`)
const pac = (...args) => execFileSync('pac', args, { stdio: 'inherit' })

// Never import into the wrong environment by mistake: the active pac profile has to point at the one given.
const active = execFileSync('pac', ['org', 'who'], { encoding: 'utf8' }).match(/Org URL:\s*(\S+)/)?.[1] ?? ''
if (active.replace(/\/$/, '').toLowerCase() !== targetEnvironment.replace(/\/$/, '').toLowerCase()) {
  console.error(`pac points at ${active || '(no environment)'}, not at ${targetEnvironment}. Switch profile with pac auth select.`)
  process.exit(1)
}
pac('solution', 'pack', '--zipfile', zip, '--folder', join(solution, 'src'), '--packagetype', 'Unmanaged')
// Environment variable values for that environment (API URL, sign-in): Solution/settings/<host>.json.
const settingsFile = join(solution, 'settings', `${new URL(targetEnvironment).host}.json`)
const withSettings = existsSync(settingsFile) ? ['--settings-file', settingsFile] : []
pac('solution', 'import', '--path', zip, '--publish-changes', ...withSettings)
console.log(`\nPage: ${targetEnvironment.replace(/\/$/, '')}/WebResources/${folder}/index.html`)
