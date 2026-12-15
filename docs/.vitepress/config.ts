import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { defineConfig } from 'vitepress'
import { syncTools } from '../scripts/sync-tools.mjs'

// Always bundle tools/ from the repository root into docs/public/tools/ as a single source of truth.
syncTools()

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const repoToolsDir = path.resolve(__dirname, '../../tools')

// GitHub Pages serves project sites under /<repo>/. Override with DOCS_BASE when
// the repository name differs, or set DOCS_BASE=/ for a user/organisation site.
const repoName = process.env.GITHUB_REPOSITORY?.split('/')[1]
const base = process.env.DOCS_BASE ?? (repoName ? `/${repoName}/` : '/')

// World-authoring pages are part of the guide, even though their URLs live under /world/.
const guideSidebar = [
  {
    text: 'Start Here',
    items: [
      { text: 'What is LunarRay?', link: '/guide/' },
      { text: 'Install & run', link: '/guide/install' },
      { text: 'Your first game', link: '/guide/first-game' },
      { text: 'Play & controls', link: '/guide/controls' }
    ]
  },
  {
    text: 'Shape the World',
    items: [
      { text: 'The in-game editor', link: '/guide/editor' },
      { text: 'Blocks, covers & materials', link: '/guide/blocks' },
      { text: 'Resources, effects & prefabs', link: '/guide/content' },
      { text: 'Entities, voxel prefabs & access', link: '/guide/entities' },
      { text: 'World generation overview', link: '/world/' },
      { text: 'Biomes', link: '/world/biomes' },
      { text: 'Templates', link: '/world/templates' },
      { text: 'Stamps', link: '/world/stamps' }
    ]
  },
  {
    text: 'Make It Move',
    items: [
      { text: 'Grid Builder, Placeables & Hotbar', link: '/guide/building' },
      { text: 'Devices, wiring & programmable blocks', link: '/guide/devices' },
      { text: 'NPCs & AI', link: '/guide/npcs' },
      { text: 'Saves, persistence & InitialData', link: '/guide/persistence' },
      { text: 'Your player controller', link: '/guide/player' },
      { text: 'HUDs & in-game windows', link: '/guide/interface' },
      { text: 'Multiplayer & dedicated server', link: '/guide/multiplayer' },
      { text: 'The console & commands', link: '/guide/console' }
    ]
  },
  {
    text: 'Keep Going',
    items: [
      { text: 'Recipes', link: '/guide/recipes' },
      { text: 'Troubleshooting', link: '/guide/troubleshooting' }
    ]
  }
]

export default defineConfig({
  title: 'LunarRay',
  titleTemplate: ':title · LunarRay',
  description:
    'LunarRay is a Lua-powered octree world engine. Build a game out of blocks, biomes and scripts — no C# required.',
  base,
  cleanUrls: true,
  lastUpdated: true,
  // Synced tool READMEs are downloadable files, not VitePress pages.
  srcExclude: ['README.md', 'public/tools/**/*.md'],

  vite: {
    plugins: [
      {
        name: 'lunarray-sync-tools',
        buildStart() {
          syncTools()
        },
        configureServer(server) {
          syncTools()
          server.watcher.add(repoToolsDir)
          const onToolChange = (changedPath: string) => {
            if (path.resolve(changedPath).startsWith(repoToolsDir)) {
              syncTools()
              server.ws.send({ type: 'full-reload' })
            }
          }
          server.watcher.on('change', onToolChange)
          server.watcher.on('add', onToolChange)
          server.watcher.on('unlink', onToolChange)
        }
      }
    ]
  },

  head: [
    ['link', { rel: 'icon', type: 'image/svg+xml', href: `${base}favicon.svg` }],
    ['meta', { name: 'theme-color', content: '#4F46E5' }],
    ['meta', { property: 'og:type', content: 'website' }],
    ['meta', { property: 'og:title', content: 'LunarRay — make worlds with Lua' }],
    ['meta', {
      property: 'og:description',
      content: 'A Lua-powered octree world engine. Build a game out of blocks, biomes and scripts.'
    }]
  ],

  markdown: {
    theme: { light: 'github-light', dark: 'github-dark' },
    lineNumbers: false
  },

  themeConfig: {
    logo: {
      light: '/logo-light.svg',
      dark: '/logo-dark.svg'
    },
    siteTitle: 'LunarRay',

    search: {
      provider: 'local'
    },

    outline: {
      level: [2, 3],
      label: 'On this page'
    },

    editLink: {
      pattern: 'https://github.com/therosin/LunarRay/edit/main/docs/:path',
      text: 'Edit this page'
    },

    socialLinks: [
      { icon: 'github', link: 'https://github.com/therosin' }
    ],

    footer: {
      message: 'LunarRay · a Lua-powered octree world engine',
      copyright: 'GPL-3.0 · made with moonlight'
    },

    nav: [
      { text: 'Guide', link: '/guide/', activeMatch: '^/(guide|world)/' },
      { text: 'Lua', link: '/lua/', activeMatch: '^/lua/' },
      { text: 'Tools', link: '/tools/asset-studio', activeMatch: '^/tools/' },
      { text: 'Reference', link: '/reference/', activeMatch: '^/reference/' },
      { text: 'Engine', link: '/engine/', activeMatch: '^/engine/' }
    ],

    sidebar: {
      '/guide/': guideSidebar,
      '/world/': guideSidebar,

      '/lua/': [
        {
          text: 'Lua',
          items: [
            { text: 'Overview', link: '/lua/' },
            { text: 'Boot & lifecycle', link: '/lua/lifecycle' },
            { text: 'World', link: '/lua/world' },
            { text: 'World editor module', link: '/lua/world-editor' },
            { text: 'Entities, Brushes & Access', link: '/lua/entities' },
            { text: 'Animation', link: '/lua/animation' },
            { text: 'Equipment & clothing', link: '/lua/equipment' },
            { text: 'IO Network & Messaging', link: '/lua/io' },
            { text: 'Networking & RPCs', link: '/lua/networking' },
            { text: 'Sandbox', link: '/lua/sandbox' },
            { text: 'PlayerData & 3D Preview', link: '/lua/playerdata' },
            { text: 'Progression & unlocks', link: '/lua/progression' },
            { text: 'Gameplay systems', link: '/lua/gameplay-systems' },
            { text: 'Atmosphere & Lighting', link: '/lua/atmosphere' },
            { text: 'Materials', link: '/lua/materials' },
            { text: 'Audio', link: '/lua/audio' },
            { text: 'Player', link: '/lua/player' },
            { text: 'Input', link: '/lua/input' },
            { text: 'Screen & LunarUI', link: '/lua/screen' },
            { text: 'UI components', link: '/lua/ui-components' },
            { text: 'State, tokens & conditions', link: '/lua/state' },
            { text: 'Timers', link: '/lua/tasks' },
            { text: 'Files & assets', link: '/lua/files' },
            { text: 'Block events', link: '/lua/block-events' },
            { text: 'Commands', link: '/lua/commands' }
          ]
        }
      ],

      '/tools/': [
        {
          text: 'Tools',
          items: [
            { text: 'Overview', link: '/tools/' },
            { text: 'AssetStudio', link: '/tools/asset-studio' }
          ]
        }
      ],

      '/reference/': [
        {
          text: 'Reference',
          items: [
            { text: 'Overview', link: '/reference/' },
            { text: 'engine.toml', link: '/reference/engine-toml' },
            { text: 'Keybindings', link: '/reference/keybindings' },
            { text: 'Lua API index', link: '/reference/lua-api' },
            { text: 'File layout', link: '/reference/layout' },
            { text: 'Glossary', link: '/reference/glossary' }
          ]
        }
      ],

      '/engine/': [
        {
          text: 'Engine (contributors)',
          items: [
            { text: 'Overview', link: '/engine/' },
            { text: 'Architecture', link: '/engine/architecture' },
            { text: 'Octree world', link: '/engine/octree' },
            { text: 'Chunk streaming', link: '/engine/streaming' },
            { text: 'Meshing & rendering', link: '/engine/rendering' },
            { text: 'Animation, clothing & equipment', link: '/engine/animation-clothing' },
            { text: 'Engine settings', link: '/engine-settings' },
            { text: 'Octree quantization', link: '/octree-quantization' },
            { text: 'CI & rolling releases', link: '/engine/ci' },
            { text: 'Lua runtime', link: '/engine/lua-runtime' },
            { text: 'Networking & dedicated server', link: '/engine/networking' },
            { text: 'NPC & AI', link: '/engine/npc-ai' },
            { text: 'Editor commands', link: '/engine/editor' },
            { text: 'Content pipeline', link: '/engine/content-pipeline' },
            { text: 'Validation', link: '/engine/validation' },
            { text: 'Contributing', link: '/engine/contributing' }
          ]
        }
      ]
    },

    docFooter: {
      prev: 'Previous',
      next: 'Next'
    }
  }
})
