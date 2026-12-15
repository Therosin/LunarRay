---
title: UI components (GUI.Components)
description: The shared LunarUI widgets in Scripts/GUI/Components — Theme, Badge, ActionBar, SelectableCard, SlotGrid, ItemSlot, ItemIcon, StatBar, Modal, TabBar, SearchList, ToastFeed, Tooltip and InteractPrompt — with constructors, options and methods.
---

# UI components (`GUI.Components.*`)

`Scripts/GUI/Components/` holds the shared application widgets built on
`lib.LunarUI` (see [Screen & LunarUI](./screen)). Most are LunarUI element
classes: require the module and call it like any other element constructor,
then add it to a root/parent and register the root with `Screen.AddRoot`.

```lua
local Components = require("GUI.Components")   -- barrel export
local Badge = Components.Badge                 -- or require("GUI.Components.Badge")
```

The barrel (`GUI/Components/init.lua`) exports every component below **except
`ItemIcon`** — require that one directly:
`require("GUI.Components.ItemIcon")` (it is used internally by
`SelectableCard`/`ItemSlot`).

## Theme

`require("GUI.Components.Theme")` — shared design tokens, no element.

| Member | Meaning |
|---|---|
| `Theme.Colors` | `{r,g,b,a}` palette: `panel`, `panelAlt`, `surface`, `card`, `cardHover`, `slot`, `input`, `backdrop`, `border`, `borderSubtle`, `borderSelected`, `text`, `muted`, `dim`, `accent`, semantic `success`/`warning`/`danger`/`info` (+ `*Bg` variants) |
| `Theme.Tones` | `neutral`, `accent`, `success`, `warning`, `danger`, `info` → `{ bg, border, text }` |
| `Theme.Spacing` | `xs=4, sm=6, md=10, lg=14` |
| `Theme.FontSize` | `xs=11, sm=13, md=15, lg=18, xl=22` |
| `Theme.ResolveTone(tone)` | Tone name or a custom `{bg,border,text}` table → resolved tone table (unknown names fall back to `neutral`) |
| `Theme.CreateModalGate(name, description?)` | Cursor-unlock + input-suppression lease pair; returns a gate with `:Acquire()`, `:Release()`, `:IsActive()` |

## Badge

`Badge(opts)` — compact status pill. Options: `text`, `tone` (name or custom
tone), `padding`, `background`, `borderColor`, `borderWidth`, `height`,
`fontSize`, `textColor`, plus the usual LunarUI `name`/`visible`/`style`/
`events`. Methods: `:SetText(text)`, `:GetText()`, `:SetTone(tone)`.

## ActionBar

`ActionBar.Create(opts)` — horizontal row of compact buttons (a factory, not an
element class). `opts`: `{ name?, gap?, height?, items = { { text, onClick, name?, width?, minWidth?, tone? }, … } }`.
Returns a `UI.Panel` you can add to any parent.

## SelectableCard

`SelectableCard(opts)` — clickable list row with optional icon/swatch, title,
subtitle and badge. Options include `title`, `subtitle`, `selected`, `active`,
`onClick`, `icon` (texture string) or `drawIcon` (custom draw fn), `iconSize`,
`swatchColor`/`swatchSize`, `badgeText`/`badgeTone`, `height`. Methods:
`:SetSelected(b)`, `:SetActive(b)`, `:SetTitle(t)`, `:SetSubtitle(t)`,
`:SetBadge(text, tone)`.

## SlotGrid

`SlotGrid(opts)` — grid of `ItemSlot`s. Options: `cols` (default 9), `rows`
(default 1), `count` (default `cols*rows`), `slotSize` (52), `gap` (5),
`showHotkeys`/`hotkeys`, `onSlotClick(index, item, slot, e)`,
`onSlotHover(index, item, entered, slot, e)`. Methods: `:SetLayout(cols, rows, count)`,
`:GetSlotCount()`, `:GetSlot(index)`, `:SetSlot(index, data)`, `:SetSlots(entries)`,
`:SetSelected(index)`.

## ItemSlot

`ItemSlot(opts)` — one inventory/hotbar cell. Options: `index`, `size` (52),
`selected`, `hotkey`, `onClick`, `onHover`, `data` (initial slot data).
Methods: `:SetSelected(b)`, `:SetHotkey(h)`, `:SetSlotData(data)`,
`:GetSlotData()`. Slot data is a table like `{ id=, count=, icon=, … }` or `nil`
for empty.

## ItemIcon

`ItemIcon` extends `UI.Image` (`LunarItemIcon`). Not in the barrel export.
Methods: `:SetItem(item)` — shows `item.icon` (plus `item.iconOverlays`, drawn
over the base image) and hides itself when there is no icon. Used by
`SelectableCard` and `ItemSlot`.

## StatBar

`StatBar(opts)` — labelled value/max bar with threshold colours. Options:
`label`, `value`, `max` (100), `fillColor`, `warnColor`, `lowColor`,
`warnThreshold` (0.5), `lowThreshold` (0.25), `trackColor`, `showText`,
`formatter`, `barHeight`. Methods: `:SetValue(value, maxValue?)`,
`:SetLabel(text)`, `:SetFillColor(color)`, `:GetRatio()`.

## Modal

`Modal(opts)` — dismissible card over a backdrop. Options: `title`, `message`,
`actions` (ActionBar items), `onDismiss`, `width` (420), `visible` (default
hidden), `dismissible` (default `true`), `backdropColor`, `zIndex` (500).
Methods: `:GetBody()`, `:SetTitle(t)`, `:SetMessage(msg)`, `:Dismiss()`
(removes itself; pairs with `Theme.CreateModalGate`, see `GUI/RespawnModal`).

## TabBar

`TabBar(opts)` — tab strip. Options: `tabs` (array of `{ id=, label=, … }`),
`activeId`, `onSelect(id)`, `gap`, `height`. Methods: `:SetTabs(tabs, activeId?)`,
`:SetActive(id, notify?)`, `:GetActive()`.

## SearchList

`SearchList(opts)` — search box + scrollable list. Options: `items`,
`searchable` (default true), `placeholder`, `emptyText`, `filterFn(item, query)`,
`renderItem(item, row)`, `itemGap`. Methods: `:SetItems(items)`,
`:SetQuery(q)`, `:GetQuery()`, `:Refresh()`.

## ToastFeed

`ToastFeed(opts)` — stacked notification toasts. Options: `maxVisible` (5),
`defaultDuration` (3.5s), `right`/`top` offsets, `width` (280), `visible`.
Methods: `:Push(text, opts?)` (`opts`: `{ title?, tone?, duration? }`),
`:Tick(dt)` (advance timers — call from your frame hook),
`:ClearAll()`, `:GetCount()`.

## Tooltip

`Tooltip(opts)` — floating hover tooltip. Options: `minWidth` (180),
`maxWidth` (300), `zIndex` (900). Methods: `:Show(spec, x, y)` where `spec`
is `{ title?, body?, lines? }`-style content (see `GUI/Container` for a live
usage), `:Hide()`, and module functions `Tooltip.Attach(tip)` /
`Tooltip.Detach(tip)` to manage the shared instance.

## InteractPrompt

`InteractPrompt(opts)` — bottom-centre "[E] Label" prompt with a progress fill.
Options: `keyHint` (default `"E"`), `bottom` (120). Methods:
`:Show({ keyHint?, label?, progress? })`, `:Hide()`.

## Composing a screen

Screens are LunarUI roots assembled from these components. Two shipped
examples to copy:

- `GUI/Inventory/init.lua` — composes `SlotGrid`, `ActionBar`, `Tooltip` plus
  its own `EquipmentPanel`/`StatsPanel` sub-components into a window root.
- `GUI/WorldEditor/init.lua` — panel of `SelectableCard` tool cards over the
  shared preview channel.

Minimal runnable root (standalone `Scripts/main.lua` calls
`OnInitAllLoaded()` after the world, entities and IO are ready — see
[Screen](./screen#roots-and-focus)):

```lua
local UI = require("lib.LunarUI")
local Components = require("GUI.Components")

local root = UI.Panel({
    name = "my_hud",
    style = { position = "absolute", right = 16, top = 16 },
})
root:Add(Components.Badge({ text = "Hello", tone = "info" }))
root:Add(Components.StatBar({ label = "Hull", value = 80, max = 100 }))

Screen.AddRoot(root)   -- idempotent; call once from OnInitAllLoaded

-- later, on unload:
Screen.RemoveRoot(root)
root:Destroy()
```

`Screen.AddRoot` is idempotent, but the host does not own the root's lifetime —
destroy it yourself on unload (the bundled screens do exactly this in their
`Destroy`/`Shutdown`).
