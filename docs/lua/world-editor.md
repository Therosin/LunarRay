---
title: World editor module
description: The optional Lua terrain editor — lifecycle, tools, UI, custom editors and multiplayer authority.
---

# World editor module

Terrain editing is an **engine capability**. The editor itself is an optional Lua module
that lives in the sample game. A game can use it as-is, replace it, or omit it and call
the engine primitives directly.

```text
engine capability   World.Edit.* / World.Preview.SetSelection / World.SetEditMode
bundled module      Core.WorldEditor  (+ GUI.WorldEditor)
```

`Program.cs` contains no editor input, selection rendering or editor HUD. Removing the
module removes the interactive editor completely; the underlying octree edit commands are
still available to custom tools.

## Files

| File | Responsibility |
|---|---|
| `Core/WorldEditor/init.lua` | Lifecycle, mode toggle, per-frame input, brush/depth/tool state, UI state |
| `Core/WorldEditor/Selection.lua` | Selection validation/formatting on top of `World.Edit.Select` |
| `Core/WorldEditor/Tools.lua` | `selectedTool` + held modifiers → `effectiveTool`, operation dispatch (local or `Net.EditTerrainOp`) |
| `GUI/WorldEditor/init.lua` | Compact bottom-center LunarUI panel |

## Opting in and out

The bundled game opts in from `Scripts/main.lua`:

```lua
local WorldEditor = require("Core.WorldEditor")

function OnInitAllLoaded()
  -- ... other systems ...
  WorldEditor.Init()
end

function OnWorldUnloading()
  WorldEditor.Shutdown()
  -- ... other systems ...
end
```

To omit the editor, remove the `require`/`Init` and `Shutdown` calls. No engine binding
changes are needed. To ship a different editor, keep `World.Edit.*` and skip this module.

`Init` and `Shutdown` are idempotent. **Warning:** `Init` is a no-op once
initialised (`Core/WorldEditor/init.lua:209-214` — it returns the module
immediately if `_initialized` is set). Because the bundled `main.lua:91`
already calls `WorldEditor.Init()` during load, a second `Init({...})` call
from your own code (custom tool/depth/brush) will silently **ignore your
options**. Pass options in the first call, or `Shutdown()` then `Init(...)`
to reconfigure (verify with `WorldEditor.GetState()`).

`Shutdown` cancels the frame task, clears the
selection preview, disables edit mode and destroys the UI root. Always call it from
`OnWorldUnloading` so a reload does not retain stale tasks or state.

**Verify:** open the editor (F2 by default), confirm `WorldEditor.IsActive()`
via a console/script check, and use the panel status line (`SetStatus`) —
rejections from the authority appear there.

## Module API

```lua
local WorldEditor = require("Core.WorldEditor")

WorldEditor.Init(opts?)          -- returns the module
WorldEditor.Shutdown()
WorldEditor.Enable()             -- -> boolean (fails if no terrain edit capability)
WorldEditor.Disable()            -- -> boolean (always false)
WorldEditor.Toggle()             -- -> boolean
WorldEditor.IsActive()           -- -> boolean

WorldEditor.SelectTool(tool)     -- "carve_place" | "face" | "corner" | "paint"
WorldEditor.SetGridDepth(depth)  -- clamped to World.Edit.GetGridDepthRange()
WorldEditor.SetBrushIndex(index) -- 1-based quick-slot index
WorldEditor.RefreshBrushes()     -- re-read Brushes.GetQuickSlots()
WorldEditor.GetBrush()           -- current brush table
WorldEditor.GetState()           -- { active, tool, depth, brushIndex, brush, sculptStep }
WorldEditor.SetStatus(message, isError?) -- transient panel status
```

### `Init` options

| Option | Type | Meaning |
|---|---|---|
| `tool` | string | Initial persistent tool |
| `depth` | integer | Initial grid depth (2–7) |
| `brush` | string | Select a quick-slot brush by label or block id |
| `brushIndex` | integer | Select a quick-slot brush by 1-based index |
| `showUI` | boolean | `false` runs the module headless (no panel) |

Builder-style:

```lua
WorldEditor.Init({ tool = "paint", depth = 4, brush = "stone" })
```

## Tools and effective state

Two states exist internally, but only one drives behaviour:

- `selectedTool` — what you last clicked in the panel.
- `effectiveTool` — `selectedTool` temporarily overridden by a held modifier.

Face and corner modifiers win over the persistent selection, and Face wins when both are
held. Releasing the modifier restores the persistent tool.

`effectiveTool` drives **all** of:

- the highlighted tool card,
- the selection preview colour (cyan / orange / magenta),
- the contextual hints,
- the actual wheel operation.

Clicking a tool makes it persistent; you do not need to hold its modifier afterwards.

The default mapping is preserved:

| Input | Operation |
|---|---|
| Scroll up / down | Carve / place (default tool) |
| <kbd>Ctrl</kbd> + scroll | Grid depth |
| Hold <kbd>F</kbd> + scroll | Push/pull face |
| Hold <kbd>R</kbd> + scroll | Push/pull corner |
| Left click | Paint one face |
| Right click | Paint the whole block |
| <kbd>T</kbd> | Cycle cover |
| <kbd>G</kbd> | Cycle surface effect |
| <kbd>1</kbd>–<kbd>8</kbd> | Quick-slot brush |
| <kbd>Ctrl</kbd>+<kbd>Z</kbd> / <kbd>Ctrl</kbd>+<kbd>Y</kbd> | Undo / redo |
| <kbd>F2</kbd> | Enter/leave edit mode |

Key hints in the panel (Face, Corner, Cover, Effect, Undo, Redo, Exit) come from
`Input.GetBinding(...)`, so they follow `engine.toml` rebinds immediately. `Scroll` and
`LMB/RMB` are semantic input labels, not rebindable keyboard letters. The Paint card
shows `LMB/RMB`; wheel painting is an additional convenience when Paint is the persistent
tool.

## Brushes

The quick slots are the same `Brushes.*` palette used by the rest of the game:

```lua
local slots = Brushes.GetQuickSlots()
WorldEditor.SetBrushIndex(3)
print(WorldEditor.GetBrush().label, WorldEditor.GetBrush().block)
```

The panel footer shows the current grid size/depth, brush label and sculpt step. The
brush's `block`, `resource`, `cover` and `effect` layers are passed to placement and
whole-block painting; face painting uses the block material only.

## Selection preview

The editor writes to the **single shared preview channel**:

```lua
World.Preview.SetSelection(selection, { mode = "default" | "face" | "corner" })
World.Preview.Clear()
```

`SetSelection` draws a wire cell, the targeted face outline and (in corner mode) the
nearest-corner marker. It replaces any build ghost in the same slot, so the active mode
must own the channel. The editor clears it on `Disable`/`Shutdown`; the builder yields
while edit mode is active instead of clearing every frame.

## Mode exclusivity

`World.SetEditMode(true)` is the engine's "terrain interaction active" flag. The Lua
module calls it from `Enable`/`Disable`.

- The grid builder hides its hotbar and stops updating its preview in edit mode.
- Texture mode deactivates while edit mode is active.
- Hotbar palette keys and wheel cycling are skipped in edit mode; the editor owns them.
- Terrain edits require a locked cursor and no pointer over UI.
- Pause, `Input.Suppress` and text-input gates disable editor input; the panel hides.
- `World.Preview` has one slot, so modes must yield rather than write concurrently.

## Multiplayer and authority

The panel is client-side UX, not permission to edit.

- On a remote client `World.Edit.IsLocalAuthority()` is `false`; local `World.Edit.*`
  mutations return `false` and undo/redo is disabled.
- The module sends every mutation through `Net.EditTerrainOp(opts, callback)`. The server
  resolves the actor from the authenticated session, re-raycasts from that player's eye,
  validates reach/depth/material/corner/deltas and applies the edit authoritatively.
- Rejections arrive in the callback and are shown in the panel status line.
- Server authors can gate editor-only operations with the cancellable
  `world.before_edit` event; place/break remain ordinary gameplay operations. See
  [terrain editor operations](/lua/networking#terrain-editor-operations).
- Remote undo/redo is explicitly unsupported: history is streamer-global, not actor-scoped.
  The server rejects `undo`/`redo`.
- Enabling the editor never grants noclip or server-side flight. `input.edit_mode` is
  only set for local authority; remote clients keep normal movement.

`World.SetEditMode` itself only changes local interaction state. It does not grant
permission and does not mutate terrain.

## Writing a custom editor

Use `World.Edit.*` directly without loading `Core.WorldEditor`:

```lua
local frame = Tasks.on_frame(function()
  if not World.IsEditMode() then return end

  local reach = World.Edit.GetReach()
  local hit = World.RaycastFromCamera(reach, { includeTerrain = true, includeEntities = false })
  local sel = hit and World.Edit.Select(hit, 4)

  if not sel then
    World.Preview.Clear()
    return
  end

  World.Preview.SetSelection(sel, { mode = "default" })

  if Input.WasPressed("MouseLeft") then
    World.Edit.Place(hit, 4, "stone", nil, "grass")
  elseif Input.WasPressed("MouseRight") then
    World.Edit.Paint(hit, 4, "stone", true)
  end
end)

World.SetEditMode(true)
-- later: Tasks.cancel(frame); World.SetEditMode(false); World.Preview.Clear()
```

For a remote client, replace the mutation calls with `Net.EditTerrainOp`. The full
primitive list is on the [World API](/lua/world#terrain-editing); the command/undo
internals are in [Editor internals](/engine/editor).

## Testing

`LunarRay.Editor.Tests` runs headless and covers:

- hit/selection round-tripping and every `World.Edit` operation,
- remote read-only guards and history detach on world dispose,
- `Tools`/`Selection` logic and the module lifecycle,
- LunarUI layout/click routing for the panel,
- `Input.GetBinding` hints,
- authoritative server validation, events and `world.before_edit`,
- backwards-compatible `TerrainEditRequest` JSON.

Visual and interaction testing in the running game is still required before integration.
