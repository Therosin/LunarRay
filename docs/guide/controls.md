---
title: Play & controls
description: Default movement, editing, cursor and diagnostic controls in LunarRay.
---

# Play & controls

All of these are defaults from `engine.toml`. Any action can be rebound in the
`[keybindings]` section; see [Keybindings](/reference/keybindings).

## On foot

| Input | Action |
|---|---|
| <kbd>W</kbd> <kbd>A</kbd> <kbd>S</kbd> <kbd>D</kbd> | Move |
| Mouse | Look |
| <kbd>Space</kbd> | Jump / swim up (variable height: release early to jump lower) |
| <kbd>C</kbd> or <kbd>Ctrl</kbd> | Crouch / dive |
| <kbd>Shift</kbd> (hold) | Sprint — drains stamina |
| <kbd>Shift</kbd> (tap) | Lunge forward in your movement/facing direction (small hop on the ground) |
| <kbd>V</kbd> | Toggle fly mode |
| <kbd>I</kbd> | Open/close Inventory (`toggle_inventory`) |
| <kbd>K</kbd> | Open/close Crafting (`toggle_crafting`) |
| <kbd>P</kbd> | Open/close Progression (`toggle_progression`) |
| <kbd>[</kbd> / <kbd>]</kbd> | Decrease / increase render distance |
| <kbd>&#96;</kbd> (grave) | Open / close the console |

Stamina and the <kbd>Shift</kbd> tap, in the bundled controller (`Scripts/Core/Player.lua`):

- **Sprinting drains stamina** (10/s in the bundled tuning); when the bar empties you
  become *exhausted* and cannot sprint (or lunge) again until it recovers to 25%.
  Sprinting only counts while actually moving forward. Stamina regenerates after a
  short idle delay.
- **Jumps cost stamina too:** an *affordable* jump (enough stamina, not exhausted)
  pays a takeoff fee and is the only kind that builds bunny-hop momentum; a jump you
  cannot afford still fires, it just builds no momentum.
- **Tap <kbd>Shift</kbd> to lunge:** press and release within ~0.22 s (holding longer
  disarms it, so holding to sprint never lunges). A lunge costs a little stamina,
  has a short cooldown, and needs a non-exhausted player.
- **Variable jump:** releasing <kbd>Space</kbd> while still rising fast cuts the
  upward velocity, so a tapped jump is lower than a held one.

The `K`/`P` windows are bound in the sample game (`Scripts/main.lua` registers
`toggle_crafting`/`toggle_progression` against the Crafting and Progression UIs).
Rebind any of these in `[keybindings]` (`engine.toml`) or Settings → Controls — see
[Keybindings](/reference/keybindings).

Movement is a **Lua script**. The engine supplies collision sweeps and fluid sensors, and
the same controller runs on the authoritative server at a fixed step. That means the "feel"
above is editable in `Scripts/Core/Player.lua` — see
[Your player controller](/guide/player). Remote servers may deny <kbd>V</kbd> flight via
`[controls] allow_client_flight`.

## The cursor

The game locks the cursor for mouse-look. UI and editing need it free.

| Input | Behaviour |
|---|---|
| Hold <kbd>Alt</kbd> | Temporarily unlock the cursor |
| <kbd>Tab</kbd> | Toggle a manual cursor latch |
| Focus a text field | Keeps the cursor unlocked while typing |
| <kbd>Esc</kbd> (`ui_dismiss`) | Contextual dismissal: closes the topmost LunarUI window/dialog. With nothing open it pauses/resumes in a world, and does nothing on the main menu or loading screen. |

The cursor state is coordinated through **lease tokens**, so the console, a text input
and Alt can overlap without fighting each other. See [Tokens](/lua/state#tokens).

Dismissal is not a per-window key handler. `ui_dismiss` is one rebindable action that
asks the UI to close its topmost dismissible layer; only if no UI consumes the press does
the engine pause/resume. Rebind it in Settings → Controls or in `[keybindings]`. See
[Contextual dismissal](/lua/screen#contextual-dismissal) for the window extension API.

## Editing

Press <kbd>F2</kbd> to toggle **edit mode**. A compact editor panel appears and the
crosshair turns cyan; a grid selection is drawn in the world. Full walkthrough:
[The in-game editor](/guide/editor).

| Input | Action |
|---|---|
| Scroll up / down | Carve / place |
| <kbd>Ctrl</kbd> + scroll | Change grid detail (depth 2–7) |
| Hold <kbd>F</kbd> + scroll | Push / pull the targeted face |
| Hold <kbd>R</kbd> + scroll | Push / pull the nearest corner |
| Left click | Paint the targeted face only |
| Right click | Paint the whole block (with resource + cover) |
| <kbd>T</kbd> | Cycle cover on the targeted block |
| <kbd>G</kbd> | Cycle surface effect on the targeted block (despite the key's name) |
| <kbd>1</kbd>–<kbd>8</kbd> | Pick a palette entry |
| <kbd>Ctrl</kbd>+<kbd>Z</kbd> / <kbd>Ctrl</kbd>+<kbd>Y</kbd> | Undo / redo |

## Devices & wiring

When the optional bundled devices pack (`require("Core.Devices").Init()`) is enabled:

| Input | Action |
|---|---|
| <kbd>E</kbd> | Interact with the looked-at device (flip switch, press button, open door or Code Terminal) |
| <kbd>H</kbd> | Toggle 3D wire overlay for the looked-at entity's connected network |
| <kbd>X</kbd> | Select the looked-at entity as wiring source (look at air to clear) |
| <kbd>Z</kbd> | Connect / disconnect selected source to looked-at target (opens Port Picker for multi-port devices) |

See [Devices, wiring & programmable blocks](/guide/devices).

## Diagnostics

| Input | Action |
|---|---|
| <kbd>F1</kbd> | Toggle the developer HUD |
| <kbd>F7</kbd> | `lod_override` — cycle fixed render-quality presets (raw / Q1 / Q2 / Q4 / tessellated / combined) |
| <kbd>F8</kbd> | `lod_toggle` — toggle distance-based render LOD on/off (off by default in `engine.toml`) |
| <kbd>F10</kbd> | Cycle the debug renderer: wireframe, leaf depth, leaf boundaries, region boundaries, chunk boundaries, all |

## Console essentials

Open with <kbd>&#96;</kbd>, type a command, press <kbd>Enter</kbd>.

```text
help                 list every command
pos                  position, biome, ground height, state
dist 16              set render distance
fly                  toggle flight
tp 120 80 -40        teleport
lua World.GetActiveChunkCount()
reload               hot-reload console commands
```

See [The console & commands](/guide/console) for the full set and how to add your own.
