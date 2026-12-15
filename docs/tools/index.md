---
title: Tools
description: Browser and CLI tools shipped with LunarRay — AssetStudio, quantization/streaming/render probes and gen-normals.
---

<script setup>
import { withBase } from 'vitepress'
const studioUrl = withBase('/tools/AssetStudio.html')
const readmeUrl = withBase('/tools/README.md')
const streamingReadmeUrl = withBase('/tools/StreamingProbe/README.md')
</script>

# Tools

LunarRay ships tools in the repository's `tools/` directory. They fall into two
groups: a zero-dependency **browser tool** you can open from disk, and **CLI
tools** you run from a checkout. The documentation build copies `tools/` into
`docs/public/tools/` (see `docs/scripts/sync-tools.mjs`), so the files below are
also served from this site — without build output (`bin/`, `obj/`) or `.git*`
metadata, which the sync excludes.

## Browser tool

- **[AssetStudio](asset-studio.md)** — layer-based multi-resolution voxel prefab
  authoring with LunarRay brush palettes and direct YAML import/export.
  <a :href="studioUrl" target="_blank" rel="noopener">Open standalone ↗</a> — or
  open `tools/AssetStudio.html` directly from disk; no server, build step or
  dependencies required.

## CLI tools

Run these from the repository root. Full details: <a :href="readmeUrl">tools/README.md</a>.

| Tool | What it does | Run |
|---|---|---|
| `tools/QuantBench/` | Octree quantization benchmark: generates real terrain chunks, derives quantized snapshots at several levels, measures quantization + mesher cost | `dotnet run --project tools/QuantBench -c Release -- [--grid N] [--depth D] [--levels L] [--spacing S]` |
| `tools/StreamingProbe/` | Replays terrain movement against `package/Assets` in a hidden 960×540 Raylib window; reports frame time (avg/p95), triangles, draw calls, uploads | See <a :href="streamingReadmeUrl">StreamingProbe README</a> — build with `dotnet build tools/StreamingProbe -c Release -p:SkipPackageCopy=true`, then run the DLL with `--gpu --motion --coverage --warmup --cache=<file>` |
| `tools/RenderLifecycleProbe/` | Headless render-lifecycle probe over `TerrainRenderWork` (uploads, foliage, persistent store) using linked `core/` sources | `tools/RenderLifecycleProbe/Program.cs` in the repo (project: `RenderLifecycleProbe.csproj`, `net10.0`) |
| `tools/gen-normals.py` | Estimates tangent-space normal maps (`_NRM`) from texture brightness, per atlas tile | Python 3.12 + NumPy/Pillow/SciPy, or uv: `uv run --python 3.12 --with numpy --with pillow --with scipy python tools/gen-normals.py --help` |

::: warning `docs/public/tools/` is generated
Files under `/tools/…` on this site are copies produced by `syncTools()` from the
repository `tools/` folder at docs-build time. Edit the originals in `tools/`,
never the copies — and don't treat a stale local `docs/public/tools/` (gitignored)
as truth.
:::
