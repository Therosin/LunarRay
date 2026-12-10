# LunarRay Documentation

The documentation site for **LunarRay**, a Lua-powered octree world engine. Built with
[VitePress](https://vitepress.dev) and deployed to GitHub Pages.

Two audiences, deliberately separated:

- **Guide / World / Lua** — game makers and scripters. Example-first, no C#.
- **Engine** — contributors working on the C# internals.

## Develop

```sh
bun install
bun run dev       # local preview with hot reload
```

- Build: `bun run build` → output in `.vitepress/dist`
- Preview the build: `bun run preview`

> Use **bun** for install and build. The deploy workflow uses `oven-sh/setup-bun`.

## Structure

| Section | What it covers |
|---|---|
| [`guide/`](guide/index.md) | Install, boot script, controls, editor, blocks, player, UI, commands |
| [`world/`](world/index.md) | Biomes, templates, stamps |
| [`lua/`](lua/index.md) | The complete scripting surface with signatures |
| [`reference/`](reference/index.md) | `engine.toml`, keybindings, API index, file layout, glossary |
| [`engine/`](engine/index.md) | Architecture, octree, streaming, meshing/LOD, settings, quantization, CI packaging, Lua runtime, validation |

## Theming

The palette lives in `.vitepress/theme/custom.css`:

- **Light:** indigo ink on paper (`#4F46E5` brand, moon-silver gradients)
- **Dark:** pale moon-silver (`#A5B4FC`) over a night-sky background
- Logos: `public/logo-light.svg`, `public/logo-dark.svg`; hero art: `public/hero.svg`
- The wide-rail layout override is intentionally the same approach as the DeepWard docs.

Edit those files to re-theme the whole site.

## Deployment

`.github/workflows/docs.yml` at the repository root builds this folder and deploys it
to GitHub Pages.

- Enable **Settings → Pages → Source: GitHub Actions**.
- `base` is derived from `GITHUB_REPOSITORY` during CI. Locally it is `/`.
- To force a path (user site, custom domain), set `DOCS_BASE` (e.g. `DOCS_BASE=/`).

## Links to update

The config currently points at the author's GitHub:

- `themeConfig.socialLinks` — `https://github.com/therosin`
- `themeConfig.editLink.pattern` — `https://github.com/therosin/LunarRay/edit/main/docs/:path`

Change both in `.vitepress/config.ts` once the canonical repository is known.
