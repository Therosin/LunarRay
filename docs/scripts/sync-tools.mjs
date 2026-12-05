import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const repoToolsDir = path.resolve(__dirname, '../../tools')
const docsPublicToolsDir = path.resolve(__dirname, '../public/tools')

export function syncTools() {
  fs.rmSync(docsPublicToolsDir, { recursive: true, force: true })
  if (!fs.existsSync(repoToolsDir)) {
    return
  }
  fs.mkdirSync(docsPublicToolsDir, { recursive: true })
  fs.cpSync(repoToolsDir, docsPublicToolsDir, { recursive: true })
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  syncTools()
  console.log(`Synced tools -> ${docsPublicToolsDir}`)
}
