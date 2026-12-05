---
title: Reference
description: Settings, keybindings, API lookup, file layout and terminology.
---

# Reference

| Page | Use it for |
|---|---|
| [engine.toml](/reference/engine-toml) | Every configuration key, default and range |
| [Keybindings](/reference/keybindings) | Default controls and chord syntax |
| [Lua API index](/reference/lua-api) | One-page lookup of every namespace and function |
| [File layout](/reference/layout) | Where every kind of file belongs |
| [Glossary](/reference/glossary) | Octree, chunk, macro grid, token, … |

## Conventions used in this site

- **Paths in `Assets/`** are relative to that folder unless stated otherwise.
- **Paths in `Scripts/`** are relative to that folder, and are what `require` sees.
- **Angles** are radians in Lua APIs unless the name says degrees.
- **Colors** are `{ r, g, b, a }`, 0–255.
- **World units** are blocks/cells; one cell at chunk depth 4 is 1×1×1.
- **Ranges** are clamped by the engine on load; values outside are silently corrected.
