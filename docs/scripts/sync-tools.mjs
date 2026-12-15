import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const repoToolsDir = path.resolve(__dirname, '../../tools')
const docsPublicToolsDir = path.resolve(__dirname, '../public/tools')

// Never publish build output or VCS metadata from tools/: a local
// `dotnet build tools/<Probe>` leaves bin/ and obj/ trees that must not be
// copied into the docs site. Everything else (AssetStudio.html, READMEs,
// probe sources, gen-normals.py) is published as-is.
const EXCLUDED_SEGMENTS = new Set(['bin', 'obj'])

function isPublishable(source) {
  const relative = path.relative(repoToolsDir, path.resolve(source))
  if (!relative || relative === '.') return true
  return !relative
    .split(path.sep)
    .some((segment) => EXCLUDED_SEGMENTS.has(segment) || segment.startsWith('.git'))
}

export function syncTools() {
  fs.rmSync(docsPublicToolsDir, { recursive: true, force: true })
  if (!fs.existsSync(repoToolsDir)) {
    return
  }
  fs.mkdirSync(docsPublicToolsDir, { recursive: true })
  fs.cpSync(repoToolsDir, docsPublicToolsDir, { recursive: true, filter: isPublishable })
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  syncTools()
  console.log(`Synced tools -> ${docsPublicToolsDir}`)
}
