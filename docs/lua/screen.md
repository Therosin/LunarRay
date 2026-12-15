---
title: Screen & LunarUI
description: Immediate-mode drawing, screen projection, cursor control, and the retained LunarUI widget library.
---

# Screen & LunarUI

`Screen` has two jobs: draw 2D primitives and host **roots** built with the bundled
`lib.LunarUI` library.

## Drawing

Coordinates are pixels from the top-left. The overlay draws after the 3D scene.

| Call | Signature |
|---|---|
| `Screen.Draw.Rect(x, y, w, h, color)` | Filled rectangle |
| `Screen.Draw.RectangleRec(rect, color)` | Filled rect from `{x,y,width,height}` |
| `Screen.Draw.RectLines(x, y, w, h, thickness, color)` | Rectangle outline |
| `Screen.Draw.RectangleLinesEx(rect, thickness, color)` | Outline from a rect |
| `Screen.Draw.Line(x1, y1, x2, y2, thickness, color)` | Line |
| `Screen.Draw.Circle(cx, cy, r, color)` | Filled circle |
| `Screen.Draw.CircleLines(cx, cy, r, color)` | Circle outline |
| `Screen.Draw.Text(text, x, y, size, color)` | Text |
| `Screen.Draw.Texture(spec, x, y, w, h, tint)` | Texture image or `#col,row@colsxrows` atlas slice (point-filtered) |
| `Screen.Draw.MeasureText(text, size)` | → width in pixels |
| `Screen.Draw.BeginScissor(x, y, w, h)` | Clip subsequent draws |
| `Screen.Draw.EndScissor()` | End clip |

`BeginScissorMode` / `EndScissorMode` are aliases. Colors are `{r,g,b,a}`, 0–255.

### Viewport and projection

| Call | Returns |
|---|---|
| `Screen.GetWidth()` | Pixels |
| `Screen.GetHeight()` | Pixels |
| `Screen.GetSize()` | `width, height` |
| `Screen.WorldToScreen(x, y, z)` | `screenX, screenY, visible` |
| `Screen.GetClipboard()` | Current OS clipboard text (`string`) |
| `Screen.SetClipboard(text)` | Copies `text` to the OS clipboard |

```lua
local sx, sy, visible = Screen.WorldToScreen(Player.x, Player.y + 2, Player.z)
if visible then
  Screen.Draw.Circle(sx, sy, 4, { r = 252, g = 211, b = 77, a = 255 })
end
```

### Draw hooks

```lua
local remove = Screen.OnDraw(function() end, afterUI)
```

- `afterUI = false` (default) — under LunarUI roots.
- `afterUI = true` — above roots.
- The return value unregisters the hook.

Hooks run every frame on the main thread. Keep them allocation-light.

## Cursor

| Call | Meaning |
|---|---|
| `Screen.SetCursorUnlocked(bool)` | Legacy explicit unlock (holds a claim) |
| `Screen.IsCursorUnlocked()` | Cursor gate state |
| `Screen.IsPointerOverUI()` | Pointer is over a root |
| `Screen.IsKeyboardCaptured()` | A UI element owns the keyboard |
| `Screen.IsTextInputActive()` | A text field owns typing |

Prefer tokens over `SetCursorUnlocked`:

```lua
Screen.Cursor.BindToken(tokenOrName)
Screen.Cursor.UnbindToken(tokenOrName)
Screen.Cursor.IsActive()
Screen.Cursor.GetActiveTokens()
Screen.Cursor.OnChanged(function(active) end)
```

## Roots and focus

LunarUI is **retained**: you build a tree once, and the engine routes input and draws it
each frame.

```lua
Screen.AddRoot(root)        -- register (idempotent)
Screen.RemoveRoot(root)     -- unregister (also drops captures owned by it)
Screen.ClearRoots()         -- remove all roots and dismiss captures
Screen.RootCount()
Screen.Focus(element)       -- keyboard focus; unlocks cursor for text
Screen.ClearFocus()
Screen.PushDismissCapture(fn, owner?) -- claim dismiss presses; returns an unsubscribe
```

Roots are Lua tables (`LunarUIPanel`). The host validates them but does not own their
lifetime — call `root:Destroy()` when you are done.

### Minimal runnable root

In the sample game, `Scripts/main.lua` defines `OnInitAllLoaded()` — invoked once
the world, entities and IO are ready — and `OnWorldUnloading()` on teardown.
That is where screens are initialised, matching the bundled `GUI/Console`
pattern (`Screen.AddRoot(win)` in its `Init`, `Screen.RemoveRoot` + `Destroy` in
its `Destroy`):

```lua
local UI = require("lib.LunarUI")

local root, window

local function initHud()
    window = UI.Window({ name = "my_window", title = "My Window", visible = false })
    root = window
    window:Add(UI.Label({ text = "Hello" }))
    Screen.AddRoot(root)   -- idempotent
end

function OnInitAllLoaded()
    initHud()
end

function OnWorldUnloading()
    if root then
        Screen.RemoveRoot(root)
        root:Destroy()
        root, window = nil, nil
    end
end
```

Add the root once per session/world load; do not call `Screen.AddRoot` every
frame (`AddRoot` itself is idempotent, but destroying and recreating roots per
frame thrashes layout). If you write a standalone script outside `main.lua`,
call your init from `OnInitAllLoaded` (or an equivalent post-load hook) rather
than at file top level, so `Screen` and the world runtime exist.

### Shared components: `GUI.Components`

Beyond raw LunarUI widgets, the bundled game ships reusable application
components under `Scripts/GUI/Components/` — `Theme`, `Badge`, `ActionBar`,
`SelectableCard`, `SlotGrid`, `ItemSlot`, `ItemIcon`, `StatBar`, `Modal`,
`TabBar`, `SearchList`, `ToastFeed`, `Tooltip`, `InteractPrompt`. Compose
windows and HUDs from these instead of restyling primitives by hand; see
[UI components](/lua/ui-components) for each constructor, options and methods,
and `GUI/Inventory` / `GUI/WorldEditor` for shipped compositions.

### Contextual dismissal

`ui_dismiss` (Escape by default) is a single rebindable intent. The engine passes it to
the UI once per press and falls back to pause/resume only when no UI consumes it.

- Exactly one topmost visible dismissible layer closes, in draw order. Nested dialogs and
  higher `zIndex` windows win; hidden/destroyed layers are skipped.
- `UI.Window` is dismissible by default. Other elements opt in with `dismissible = true`
  and implement `Dismiss` returning `true` when handled. A `dismissible` element whose
  `Dismiss` returns `false`/nil is a no-op and does not swallow the intent.
- `Window:Dismiss()` calls `Close("dismiss")`; `Close` receives `reason = "dismiss"`.
  `Closing` can veto with `e:PreventDefault()`, but a vetoed window still counts as having
  consumed the press. `closeable` only controls the title-bar X.
- `Screen.PushDismissCapture(fn, owner?)` runs before window dismissal. Return `true` to
  consume (e.g. while capturing a key rebind). `owner` must be a LunarUI element, normally
  the owning screen-root `UI.Window`; the capture lapses when that layer or an ancestor is
  hidden/destroyed, or when the owner is removed/reset. Non-element or incomplete owners are
  ignored. Omitting `owner` leaves the capture live until the returned unsubscribe runs or
  `Screen.ClearRoots()` resets UI captures.
- Dismissal runs inside the normal `Context:Update` input pass. If `ui_dismiss` is rebound
  to a printable key (for example `J`), typing it in a focused text field inserts `J`
  instead of dismissing. Text-editing keys (Enter, Tab, Backspace, Delete, arrows,
  Home/End, printable keys) stay with the field; Escape still dismisses.
- A consumed/reserved dismiss chord is claimed for that frame, so a different action bound
  to the same chord (for example `toggle_console`) does not also fire and raw
  `WasPressed`/`IsDown` queries for it return false.
- A consumed mouse chord is resolved before hit-testing, so it does not click through to
  the layer beneath it; pointer capture is cancelled for that frame so no state sticks.

```lua
local unsaved = false
window:On("Closing", function(_, e)
  if e.reason == "dismiss" and unsaved and not confirmed then
    confirmed = true          -- first press warns; second press discards
    return e:PreventDefault()
  end
end)
```

## LunarUI

```lua
local UI = require("lib.LunarUI")
```

### Theme and color

```lua
UI.Color(r, g, b, a)   -- -> { r, g, b, a }
UI.Theme               -- text, muted, panel, border, control, hover, active, accent, input
```

Override entries in place or pass explicit colors in styles.

### Elements

`UI.Element` is the base class. Every element has:

| Member | Meaning |
|---|---|
| `name`, `parent`, `children`, `bounds` | Tree and layout results |
| `visible`, `enabled`, `focused`, `hovered`, `pressed` | State |
| `:Add(child)`, `:Remove(child)`, `:Clear(destroy?)` | Tree editing |
| `:Get(name)`, `:Find(name)`, `:GetChildren()` | Lookup |
| `:SetStyle(t)`, `:SetPosition(x,y)`, `:SetSize(w,h)` | Styling |
| `:SetVisible(v)`, `:SetEnabled(v)` | State |
| `:On(event, fn)`, `:Off(event, fn)` | Listeners |
| `:Emit(event, data, bubble?)` | Dispatch |
| `:Destroy()` | Remove and destroy |

Lifecycle hooks to override: `OnAdded`, `OnRemoved`, `OnDestroyed`.
Input hooks: `OnPointerDown`, `OnPointerUp`, `OnPointerMove`, `OnPointerEnter`,
`OnPointerLeave`, `OnClick`, `OnFocus`, `OnBlur`, `OnKeyDown`, `OnTextInput`, `OnWheel`.

### Widgets

| Constructor | Options |
|---|---|
| `UI.Panel(o)` | Container; `direction`, `gap`, `padding`, `alignItems`, `justifyContent` |
| `UI.Label(o)` | `text`, `align`; `:SetText` |
| `UI.Image(o)` | Point-filtered image/sprite-sheet tile: `texture` (`"Textures/..."` or `"sheet.png#c,r@16x16"`), `tint`; `:SetTexture`, `:SetTint` |
| `UI.Button(o)` | `text`; click emits `Click`; Enter/Space activates |
| `UI.Toggle(o)` | `text`, `value`; emits `Change`; `:SetValue(v, silent?)` |
| `UI.Slider(o)` | `min`, `max`, `step`, `value`; emits `Change` |
| `UI.Input(o)` | `text`, `placeholder`, `historyEnabled`, `historyLimit`; emits `Submit`, `Change`; `:SetText`, `:Submit` |
| `UI.TextBox(o)` | `text`, `wordWrap`, `maxLines`; `:AddText`, `:ClearText`, `:ScrollToTop`, `:ScrollToBottom` |
| `UI.TextArea(o)` | Editable multi-line code/text editor: `text`, `showLineNumbers`, `tabSpaces`; `:GetText`, `:SetText`; emits `Change`; supports arrow/Home/End navigation, `Tab` indent, mouse-wheel scroll, and `Ctrl+C`/`Ctrl+V` clipboard |
| `UI.ScrollView(o)` | Vertical scrollable container with clipped children, mouse-wheel scrolling (`scrollSpeed`), scrollbar thumb overlay, `:ScrollToTop`, `:ScrollToBottom` |
| `UI.Window(o)` | `title`, `visible`, `closeable` (title-bar X), `dismissible` (contextual dismiss, default true), `resizable`, `draggable`, `titleHeight` |

Panel convenience methods add and return a child:

```lua
local root = UI.Panel({ style = { padding = 12, gap = 8 } })
root:Label({ text = "Settings" })
root:Toggle({ text = "Foliage", value = true })
root:Row({ gap = 6 }):Button({ text = "Apply", events = { Click = apply } })
```

### Styles

Flex-like layout with percentage strings supported for some sizes:

```lua
{
  direction = "column",     -- row | column
  alignItems = "stretch",   -- start | center | end | stretch
  justifyContent = "start",
  gap = 8,
  flexGrow = 1,
  flexShrink = 1,
  position = "relative",    -- relative | absolute
  overflow = "hidden",      -- visible | hidden
  alignX = "center",        -- optional root alignment: left | center | right | end
  alignY = "center",        -- optional root alignment: top | center | bottom | end
  left = 0, top = 0, right = nil, bottom = nil,
  width = 320,              -- number or "50%"
  height = 200,
  minWidth = 200, maxWidth = 640,
  minHeight = 120, maxHeight = 480,
  padding = 8,              -- or { left, right, top, bottom } / {x, y}
  margin = 0,
  background = UI.Theme.panel,
  borderColor = UI.Theme.border,
  borderWidth = 1,
  color = UI.Theme.text,
  fontSize = 16,
  zIndex = 0,
}
```

### Layout invalidation

Layout is the expensive retained pass. The host's LunarUI input pass (`Context:Input`,
which composes `Context:Update`) and the render pass (`Context:Render`) share this check;
it runs only when something changed — `SetStyle`, `SetText`, `SetVisible`, `Add`/`Remove`,
the root count or the viewport. A static HUD pays render only. `Context:Frame` remains a
convenience composition of input + render for embedders that do both together.

```lua
label:SetText("Idle")             -- no-op when the text is unchanged
panel:SetStyle({ width = 320 })   -- invalidates only for layout-affecting keys
window:SetVisible(false)          -- skipped while hidden
UI.InvalidateLayout()             -- force a re-layout after raw style writes
```

::: warning Direct style writes bypass tracking
`el.style.width = 200` changes the table without notifying the context. Call
`UI.InvalidateLayout()` afterwards, or the element keeps stale bounds until some other
mutation happens.

Do not refresh widgets every frame. Set text/styles from change events (hotbar selection,
inventory updates, resize) — repeated full-tree layout is the most common LunarUI frame
cost, and can reach tens of milliseconds on larger trees.
:::

### Events

```lua
events = {
  Click    = function(self, e) end,
  Change   = function(self, e) end,
  Submit   = function(self, e) end,
  Closed   = function(self, e) end,
}
```

`e` carries `context` (the UI context) and event-specific fields such as `value`,
`previous`, `key`, `text`, `x`, `y`, `delta`.

`Window` emits `Closing` (`e.reason` is `"close"` or `"dismiss"`; can call
`e:PreventDefault()`), `Closed`, `Dragged` and `Resized`.

All roots also emit `ViewportResize` (`{ width, height }`) automatically whenever the OS window resizes, keeping centered/anchored HUDs and menus responsive.

### Raylib adapter

If you are porting the library, `UI.Raylib(screen, types)` builds the draw adapter. It
calls `Screen.Draw.*`; you do not normally need it directly.

## The console as a reference

`Scripts/GUI/Console/init.lua` is a complete LunarUI application: a draggable window, a
toolbar, a scrollable log, an input with history, a lease token bound to the cursor, and
a log subscription. Read it when you want a working pattern.

Next: [state, tokens & conditions](/lua/state).
