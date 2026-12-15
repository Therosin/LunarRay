---
title: HUDs & in-game windows
description: Draw immediate-mode overlays with Screen.Draw, or build draggable windows and controls with LunarUI.
---

# HUDs & in-game windows

LunarRay has two UI layers:

1. **`Screen.Draw.*`** — immediate-mode primitives. Draw anything, every frame.
2. **LunarUI** (`Scripts/lib/LunarUI.lua`) — retained panels, buttons, inputs, windows,
   layout, focus and event bubbling. The console is built with it.

Both render above the 3D scene and share the same input/cursor system.

## Immediate-mode HUD

Register a draw callback once; it runs every frame.

```lua
-- Scripts/MyGame/hud.lua

local ink = { r = 235, g = 238, b = 245, a = 255 }
local dim = { r = 15, g = 20, b = 32, a = 165 }

local function draw()
  local x, y = 16, 16

  Screen.Draw.Rect(x, y, 320, 84, dim)
  Screen.Draw.RectLines(x, y, 320, 84, 2, { r = 99, g = 102, b = 241, a = 220 })

  Screen.Draw.Text(string.format("Biome  %s", World.Biomes.GetAt(Player.x, Player.z)),
    x + 12, y + 10, 18, ink)

  Screen.Draw.Text(string.format("Ground %.1f   Sea %.0f",
    World.GetTerrainHeight(Player.x, Player.z), World.GetSeaLevel()),
    x + 12, y + 34, 16, ink)

  Screen.Draw.Text(string.format("Chunks %d   Tris %d",
    World.GetActiveChunkCount(), World.GetTriangleCount()),
    x + 12, y + 58, 14, ink)
end

local remove = Screen.OnDraw(draw)   -- call remove() to unregister
```

### Drawing calls

| Call | Signature |
|---|---|
| `Screen.Draw.Rect` | `(x, y, w, h, color)` |
| `Screen.Draw.RectLines` | `(x, y, w, h, thickness, color)` |
| `Screen.Draw.Line` | `(x1, y1, x2, y2, thickness, color)` |
| `Screen.Draw.Circle` | `(cx, cy, radius, color)` |
| `Screen.Draw.CircleLines` | `(cx, cy, radius, color)` |
| `Screen.Draw.Text` | `(text, x, y, size, color)` |
| `Screen.Draw.Texture` | `(spec, x, y, w, h, tint)` — renders PNGs or `#col,row@colsxrows` atlas slices |
| `Screen.Draw.MeasureText` | `(text, size) -> width` |
| `Screen.Draw.BeginScissor` | `(x, y, w, h)` |
| `Screen.Draw.EndScissor` | `()` |

Colors are `{ r, g, b, a }` with 0–255 components. Coordinates are pixels from the
top-left. Query the viewport with `Screen.GetWidth()`, `Screen.GetHeight()` or
`Screen.GetSize()`.

### Projecting world positions

```lua
local sx, sy, visible = Screen.WorldToScreen(target.x, target.y, target.z)
if visible then
  Screen.Draw.Text("▼", sx - 6, sy - 12, 18, { r = 252, g = 211, b = 77, a = 255 })
end
```

An `afterUI` flag orders your callback relative to LunarUI roots:

```lua
Screen.OnDraw(drawHud)          -- under the windows
Screen.OnDraw(drawTooltip, true) -- above the windows
```

## Retained windows with LunarUI

LunarUI is a Lua library, not an engine module. Require it and build a tree:

```lua
local UI = require("lib.LunarUI")

local menu = UI.Window({
  name = "moon_menu",
  title = "Moon Menu",
  visible = true,
  style = { left = 40, top = 40, width = 300, height = 190, gap = 8 },
  events = {
    Closed = function() print("menu closed") end,
  },
})

menu:Label({ text = "The moon is listening." })
menu:Label({ text = "Tide strength" })

menu:Slider({
  min = 0,
  max = 100,
  value = 50,
  events = {
    Change = function(self, e) print("tide", e.value) end,
  },
})

menu:Row({
  height = 30,
  events = {},
}):Button({
  text = "Close",
  events = { Click = function() menu:Close() end },
})

Screen.AddRoot(menu)
```

::: warning Window size comes from `style` only
`UI.Window({ width = 300, height = 190 })` **silently ignores** top-level `width`/
`height` — they are not window options. A window's size is read exclusively from
`style` (default `320×240` when omitted), as in `style = { width = 300, height = 190 }`
above (`Scripts/lib/LunarUI.lua`, `Window:Init`). The same applies to every LunarUI
widget: layout keys (`width`, `height`, `left`, `gap`, …) belong in `style`, not at
the top level of the options table.
:::

Verify it took effect: add the root, open the window, and check the rendered size
matches your `style` — if you passed top-level `width`/`height` you will instead get
the `320×240` default.

### Widget constructors

| Constructor | Notable options |
|---|---|
| `UI.Panel(opts)` | Layout container |
| `UI.Label(opts)` | `text`, `align` |
| `UI.Image(opts)` | `texture` (supports `#col,row@colsxrows` sprite sheets), `tint` |
| `UI.Button(opts)` | `text`, `events.Click` |
| `UI.Toggle(opts)` | `text`, `value`, `events.Change` |
| `UI.Slider(opts)` | `min`, `max`, `step`, `value`, `events.Change` |
| `UI.Input(opts)` | `text`, `placeholder`, `historyEnabled`, `events.Submit`, `events.Change` |
| `UI.TextBox(opts)` | `text`, `wordWrap`, `maxLines`, scrolling |
| `UI.TextArea(opts)` | Editable multi-line code editor (`showLineNumbers`, `tabSpaces`, clipboard, wheel scroll) |
| `UI.ScrollView(opts)` | Clipped vertical scroll container with wheel scrolling & scrollbar thumb |
| `UI.Window(opts)` | `title`, `visible`, `closeable` (title-bar X), `dismissible` (contextual dismiss, default true), `resizable`, `draggable` |

Panels also have convenience methods: `:Row{}`, `:Column{}`, `:Panel{}`, `:Label{}`,
`:Image{}`, `:Button{}`, `:Toggle{}`, `:Slider{}`, `:Input{}`, `:TextBox{}`,
`:TextArea{}`, `:ScrollView{}`, `:Window{}`.

Roots also support viewport alignment (`alignX = "center"|"right"`, `alignY = "center"|"bottom"`)
and receive `ViewportResize` (`{ width, height }`) whenever the OS window resizes.

Bundled reference screens live under `Scripts/GUI/`, each with an `init.lua` entry
point — copy these when you need a working screen, rather than starting from an empty
window:

| Screen folder | What it is |
|---|---|
| `MainMenu/`, `LoadingScreen/`, `PauseMenu/`, `SettingsMenu/` | Shell flow: title, loading, pause, settings |
| `Console/`, `DeviceEditor/`, `WorldEditor/`, `TextureModeHud/` | Developer/tooling overlays |
| `Hotbar/`, `BuildCatalog/` | Build placement and the hotbar strip |
| `Inventory/`, `Crafting/`, `Progression/`, `Container/` | Backpack/equipment, recipes, unlocks, open containers |
| `InteractionHud/`, `StatusHud/`, `VitalsHud/` | Context prompt, status effects, health/stamina bars |
| `RespawnModal/`, `Notifications/` | Death/respawn dialog, toast feed |

Shared controls live in `Scripts/GUI/Components/` — see the next subsection.

### Layout

Styles are flex-like:

```lua
style = {
  direction = "row",       -- or "column"
  gap = 6,
  padding = 8,             -- number or { left, right, top, bottom }
  alignItems = "stretch",  -- start | center | end | stretch
  justifyContent = "start",
  flexGrow = 1,
  width = 320,
  height = 240,
  minWidth = 240,
  background = UI.Theme.panel,
  borderColor = UI.Theme.border,
  borderWidth = 1,
}
```

`UI.Theme` holds the default colours; override entries or pass your own
`UI.Color(r, g, b, a)`.

### Events

Declarative handlers go in `events` and map to `On<Name>`:

```lua
events = {
  Click = function(self, e) end,
  Change = function(self, e) end,
  Submit = function(self, e) end,
  Closing = function(self, e) end, -- e.reason = "close" | "dismiss"; e:PreventDefault()
  Closed = function(self, e) end,
}
```

Add runtime listeners with `element:On("Click", fn)` and remove them with
`:Off("Click", fn)`. Events bubble to parents unless stopped:

```lua
menu:On("Click", function(self, e) print("clicked inside menu") end)
```

### Shared components (`GUI/Components/`)

Game screens should compose these instead of re-drawing one-off panels. Each is a
LunarUI panel class you construct and `parent:Add(...)` (except `ActionBar`, which is
a factory). Full signatures and more patterns are on the
[UI components API](/lua/ui-components) page.

**Theme & Badge** — shared colours/tones, and a compact status pill:

```lua
local Theme = require("GUI.Components.Theme")
local Badge = require("GUI.Components.Badge")

local badge = Badge({ text = "LOCAL", tone = "success" }) -- tones: neutral|accent|success|warning|danger|info
badge:SetText("REMOTE"); badge:SetTone("info")
local panelColour = Theme.Colors.panel -- Theme.ResolveTone(tone) -> { bg, border, text }
```

**SelectableCard, TabBar, SearchList** — interactive list/card building blocks:

```lua
local SelectableCard = require("GUI.Components.SelectableCard")
local card = SelectableCard({
  title = "Copper Pick", subtitle = "Tool", selected = false,
  onClick = function() card:SetSelected(true) end,
})
card:SetBadge("2", "accent") -- SetActive(bool) marks the currently-effective entry

local TabBar = require("GUI.Components.TabBar")
local tabs = TabBar({
  tabs = { { id = "gear", label = "Gear" }, { id = "bag", label = "Bag" } },
  activeId = "gear",
  onSelect = function(id) print("tab", id) end,
})
tabs:SetActive("bag", true) -- second arg true = notify onSelect on change

local SearchList = require("GUI.Components.SearchList")
local list = SearchList({ items = recipes, placeholder = "Search recipes..." })
list:SetQuery("copper") -- filters by name/title/id (or your filterFn)
```

**ItemSlot, SlotGrid, ItemIcon** — inventory-shaped widgets. Slot data is the
`{ id?, item?, count?, durability?, maxDurability?, label?, color? }` shape used by
`Core.Inventory`; an entry with no id/item and count ≤ 0 renders empty:

```lua
local SlotGrid = require("GUI.Components.SlotGrid")
local grid = SlotGrid({ cols = 9, rows = 1, count = 9, showHotkeys = true })
grid:SetSlots({ { id = "grid_stone", count = 32 }, { id = "torch", count = 1 } })
grid:SetSelected(1)

local icon = require("GUI.Components.ItemIcon")({}) -- an Image; texture comes from item.icon
icon:SetItem({ icon = "Textures/Blocks/default_stone.png",
               iconOverlays = { "Textures/Resources/default_mineral_copper.png" } })
```

**StatBar, Modal, ToastFeed** — bars, dialogs, and notifications:

```lua
local StatBar = require("GUI.Components.StatBar")
local hp = StatBar({ label = "HP", value = 80, max = 100 })
hp:SetValue(65, 100)

local Modal = require("GUI.Components.Modal")
local modal = Modal({
  title = "Respawn?", message = "You died.",
  actions = { { text = "Respawn", onClick = function() modal:Dismiss() end } },
})
modal:GetBody():Label({ text = "Extra detail goes here." }) -- body is a normal panel

local ToastFeed = require("GUI.Components.ToastFeed")
local toasts = ToastFeed({}) -- screen root, top-right by default
toasts:Push("Picked up copper", { tone = "success", duration = 3.5 })
```

**Tooltip, InteractPrompt** — hover detail and the `[E]` world prompt:

```lua
local Tooltip = require("GUI.Components.Tooltip")
local tip = Tooltip.Attach(Tooltip({})) -- MUST be a screen root, never window:Add(...)
tip:Show({ title = "Copper Pick", subtitle = "Tool", body = "+12 mining" }, mouseX, mouseY)
tip:Hide()

local InteractPrompt = require("GUI.Components.InteractPrompt")
local prompt = InteractPrompt({ keyHint = "E" })
prompt:Show({ label = "Open Crate", progress = 0.5 }) -- omit progress to hide the bar
prompt:Hide()
```

`ActionBar` (the button row) is covered in [A toolbar](#a-toolbar) below. Mount
components with `parent:Add(component)` inside a window, or `Screen.AddRoot(...)`
for full-screen ones (`Modal`, `ToastFeed`, `InteractPrompt`; `Tooltip` has its own
`Tooltip.Attach`). All of these take the usual `style = { ... }` overrides; remember
layout keys go in `style`, not at the top level.

## Cursor and focus

Windows need the cursor unlocked, but the game re-locks it by default. Use a lease
token and bind it to the cursor gate, exactly like the console does:

```lua
local UI = require("lib.LunarUI")

local token = Tokens.Create("moon_menu", { description = "Moon menu interaction" })
Screen.Cursor.BindToken(token)

local menu = UI.Window({
  title = "Moon Menu",
  visible = false,
  style = { width = 300, height = 190 }, -- size lives in style only; see note below
})
local release = nil

local function open()
  menu:SetVisible(true)
  release = token:Acquire({ owner = "MoonMenu", reason = "open" })
end

local function close()
  menu:SetVisible(false)
  if release then release(); release = nil end
  Screen.ClearFocus()
end

menu:On("Closing", function() close() end) -- note: Closing can be prevented
Screen.AddRoot(menu)

-- Bind the key first, then subscribe to its action.
Input.RegisterBinding("toggle_menu", "M")
Input.RegisterPressAction("toggle_menu", function()
  if menu.visible then close() else open() end
  return true
end)
```

Rules of thumb:

- `Screen.Focus(element)` gives a text input keyboard focus and keeps the cursor
  unlocked until `Screen.ClearFocus()`.
- `Screen.IsPointerOverUI()` tells you whether the pointer is over a root.
- `Screen.IsKeyboardCaptured()` / `Screen.IsTextInputActive()` reflect focus state.
- Removing a root: `Screen.RemoveRoot(root)`; destroying it: `root:Destroy()`.

## A toolbar

`Scripts/GUI/Components/ActionBar.lua` is a reusable button row:

```lua
local ActionBar = require("GUI.Components.ActionBar")

window:Add(ActionBar.Create({
  items = {
    { text = "Save", onClick = function() end },
    { text = "Reload", onClick = function() require("GUI.Console").Execute("reload") end },
  },
}))
```

## Performance notes

- `Screen.OnDraw` runs every frame. Keep allocations out of the hot path.
- Precompute strings only when values change; cache the last frame's text.
- **Retained LunarUI layout is not free.** The host's input/render passes run layout
  (measure + arrange) but LunarUI skips it unless something changed: `SetStyle`,
  `SetText`, `SetVisible`, `Add`/`Remove` and root/viewport changes bump
  `UI._layoutVersion` automatically. A static HUD therefore costs a render pass, not a
  re-layout every frame.
- Only *layout-affecting* style keys (`width`, `height`, `padding`, `margin`, `gap`,
  `flexGrow`, `left`, `fontSize`, …) trigger `UI.InvalidateLayout()`. Colour, border and
  `zIndex` changes are render-only.
- **If you write `element.style` directly, call `UI.InvalidateLayout()` afterwards** —
  direct table writes bypass change tracking and leave stale bounds.
- Update widgets only when their data changes (e.g. on a hotbar/inventory event). Calling
  `SetStyle`/`SetText` every frame with new values re-lays out the tree and can cost tens of
  milliseconds in MoonSharp — the single biggest UI frame cost.
- Hide closed windows with `SetVisible(false)`; invisible roots are skipped entirely.
- Avoid adding/removing roots per frame.

Next: [the console & commands](/guide/console).
