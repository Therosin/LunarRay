--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/SettingsMenu.lua
-- Tabbed LunarUI Settings dialog backed by Settings.* (saves user overrides to <data_dir>/user.toml).

local UI = require("lib.LunarUI")

local SettingsMenu = {
    _window = nil,
    _body = nil,
    _statusLabel = nil,
    _activeTab = "graphics",
    _onClose = nil,
    _listeningAction = nil,
    _listeningBtn = nil,
    _pollUnsub = nil,
    _dismissUnsub = nil,
}

local KEYBIND_ORDER = {
    { key = "move_forward", label = "Move Forward" },
    { key = "move_backward", label = "Move Backward" },
    { key = "move_left", label = "Move Left" },
    { key = "move_right", label = "Move Right" },
    { key = "jump", label = "Jump / Swim Up" },
    { key = "crouch", label = "Crouch / Swim Down" },
    { key = "sprint", label = "Sprint" },
    { key = "interact", label = "Interact" },
    { key = "build_place", label = "Build / Place" },
    { key = "build_remove", label = "Remove / Deconstruct" },
    { key = "build_rotate", label = "Rotate Build" },
    { key = "toggle_inventory", label = "Inventory" },
    { key = "toggle_build", label = "Build Library" },
    { key = "toggle_fly", label = "Toggle Fly Mode" },
    { key = "toggle_edit", label = "Toggle Sculpt Edit Mode" },
    { key = "toggle_console", label = "Toggle Lua Console" },
    { key = "ui_dismiss", label = "Dismiss UI / Pause" },
    { key = "cursor_unlock", label = "Hold Unlock Cursor" },
    { key = "cursor_toggle", label = "Toggle Cursor Lock" },
    { key = "wire_toggle", label = "Toggle Wire Overlay" },
    { key = "wire_select", label = "Select Wire Source" },
    { key = "wire_connect", label = "Connect Wire" },
    { key = "toggle_hud", label = "Toggle Dev HUD" },
    { key = "view_dist_down", label = "View Distance -" },
    { key = "view_dist_up", label = "View Distance +" },
    { key = "edit_undo", label = "Edit Undo" },
    { key = "edit_redo", label = "Edit Redo" },
    { key = "edit_subdivide", label = "Edit Subdivide / Effect" },
    { key = "edit_paint", label = "Edit Paint / Cover" },
    { key = "edit_face_mode", label = "Edit Face Mode" },
    { key = "edit_corner_mode", label = "Edit Corner Mode" },
}

local function getVal(sec, key, fallback)
    if Settings and Settings.Get then
        local v = Settings.Get(sec, key)
        if v ~= nil then return v end
    end
    return fallback
end

local function setVal(sec, key, val)
    if Settings and Settings.Set then
        Settings.Set(sec, key, val)
    end
end

local function cancelListening()
    if SettingsMenu._dismissUnsub then
        local unsub = SettingsMenu._dismissUnsub
        SettingsMenu._dismissUnsub = nil
        unsub()
    end
    if SettingsMenu._listeningBtn and not SettingsMenu._listeningBtn.destroyed and SettingsMenu._listeningAction then
        local cur = getVal("keybindings", SettingsMenu._listeningAction, "?")
        SettingsMenu._listeningBtn:SetText(tostring(cur))
    end
    SettingsMenu._listeningAction = nil
    SettingsMenu._listeningBtn = nil
end

-- While listening for a rebind, the dismiss intent must not close the Settings window.
-- The Screen.OnDraw poller still owns chord capture (including Escape to cancel), so the
-- capture only claims the intent and lets that poller consume the pending key.
local function beginListening(actionKey, displayLabel, btn)
    cancelListening()
    SettingsMenu._listeningAction = actionKey
    SettingsMenu._listeningBtn = btn
    btn:SetText("[Press key...]")
    if SettingsMenu._statusLabel then
        SettingsMenu._statusLabel:SetText("Press any key for '" .. tostring(displayLabel or actionKey) .. "' (Esc to cancel).")
    end
    -- Only claim dismiss presses when the matching key poller is available; otherwise a
    -- capture could never be consumed/cancelled and would swallow dismissal indefinitely.
    if Screen and Screen.PushDismissCapture and Settings and Settings.PollPressedChord then
        SettingsMenu._dismissUnsub = Screen.PushDismissCapture(function()
            return true
        end, SettingsMenu._window)
    end
end

local function addSliderRow(parent, label, sec, key, minV, maxV, step, fmt, fallback)
    local cur = tonumber(getVal(sec, key, fallback)) or fallback
    local row = parent:Row({
        style = { width = "100%", height = 34, gap = 10, align = "center" },
    })
    row:Label({
        text = label,
        style = { width = 195, height = 24, fontSize = 14, color = UI.Theme.text },
    })
    local valLabel = row:Label({
        text = string.format(fmt or "%.0f", cur),
        align = "end",
        style = { width = 62, height = 24, fontSize = 14, color = UI.Theme.accent },
    })
    local slider = row:Slider({
        min = minV,
        max = maxV,
        step = step,
        value = cur,
        style = { flexGrow = 1, height = 26 },
    })
    slider:On("Change", function(_, e)
        local v = e.value
        valLabel:SetText(string.format(fmt or "%.0f", v))
        setVal(sec, key, v)
    end)
end

local function addToggleRow(parent, label, sec, key, fallback)
    local cur = getVal(sec, key, fallback) == true
    local toggle = parent:Toggle({
        text = label,
        value = cur,
        style = { width = "100%", height = 32 },
    })
    toggle:On("Change", function(_, e)
        setVal(sec, key, e.value == true)
    end)
end

local function populateTab()
    if not SettingsMenu._body then return end
    SettingsMenu._body:Clear()

    local tab = SettingsMenu._activeTab
    if tab == "graphics" then
        addSliderRow(SettingsMenu._body, "Render Distance (chunks)", "graphics", "render_distance", 2, 24, 1, "%.0f", 10)
        addSliderRow(SettingsMenu._body, "Field of View (deg)", "graphics", "fov", 45, 105, 1, "%.0f", 65)
        addSliderRow(SettingsMenu._body, "Target FPS (0=uncap)", "runtime", "target_fps", 0, 240, 10, "%.0f", 60)
        addSliderRow(SettingsMenu._body, "Shadow Distance", "atmosphere", "shadow_distance", 24, 240, 8, "%.0f", 110)
        addSliderRow(SettingsMenu._body, "Prop Distance", "graphics", "prop_distance", 24, 240, 8, "%.0f", 96)
        addToggleRow(SettingsMenu._body, "Directional Shadows", "atmosphere", "shadows_enabled", true)
        addToggleRow(SettingsMenu._body, "Atmospheric Fog", "graphics", "fog_enabled", true)
        addToggleRow(SettingsMenu._body, "Foliage Billboards", "graphics", "foliage_enabled", true)
        addToggleRow(SettingsMenu._body, "Biome Props", "graphics", "props_enabled", true)
        addToggleRow(SettingsMenu._body, "Show Dev HUD (F1)", "diagnostics", "show_dev_hud", false)
    elseif tab == "audio" then
        addToggleRow(SettingsMenu._body, "Audio Enabled", "audio", "enabled", true)
        addSliderRow(SettingsMenu._body, "Master Volume", "audio", "master_volume", 0, 1, 0.05, "%.2f", 0.85)
        addSliderRow(SettingsMenu._body, "SFX Volume", "audio", "sfx_volume", 0, 1, 0.05, "%.2f", 0.90)
        addSliderRow(SettingsMenu._body, "Music Volume", "audio", "music_volume", 0, 1, 0.05, "%.2f", 0.60)
        addSliderRow(SettingsMenu._body, "Ambient Volume", "audio", "ambient_volume", 0, 1, 0.05, "%.2f", 0.70)
        addSliderRow(SettingsMenu._body, "UI Volume", "audio", "ui_volume", 0, 1, 0.05, "%.2f", 0.80)
    elseif tab == "controls" then
        addSliderRow(SettingsMenu._body, "Mouse Sensitivity", "controls", "mouse_sensitivity", 0.0005, 0.010, 0.0002, "%.4f", 0.0024)
        addToggleRow(SettingsMenu._body, "Invert Y Axis", "controls", "invert_y", false)

        SettingsMenu._body:Label({
            text = "Keybindings (click a key to rebind, Esc to cancel):",
            style = { width = "100%", height = 20, fontSize = 13, color = UI.Theme.accent },
        })

        local scroll = SettingsMenu._body:ScrollView({
            style = {
                width = "100%",
                flexGrow = 1,
                gap = 4,
                padding = 4,
                background = UI.Color(10, 14, 22, 220),
                borderColor = UI.Theme.border,
                borderWidth = 1,
            },
        })

        local bindings = (Settings and Settings.GetKeyBindings and Settings.GetKeyBindings()) or {}
        local seen = {}
        local function addBindRow(actionKey, displayLabel)
            seen[actionKey] = true
            local chord = bindings[actionKey] or getVal("keybindings", actionKey, "Unbound")
            local row = scroll:Row({ style = { width = "100%", height = 30, gap = 8, align = "center" } })
            row:Label({
                text = displayLabel,
                style = { flexGrow = 1, height = 24, fontSize = 13, color = UI.Theme.text },
            })
            local btn = row:Button({
                text = tostring(chord),
                style = { width = 150, height = 26 },
            })
            btn:On("Click", function()
                beginListening(actionKey, displayLabel, btn)
            end)
        end

        for _, entry in ipairs(KEYBIND_ORDER) do
            if bindings[entry.key] ~= nil then
                addBindRow(entry.key, entry.label)
            end
        end
        -- Also list any extra custom keybindings defined in engine.toml / user.toml
        local extras = {}
        for k in pairs(bindings) do
            if not seen[k] then table.insert(extras, k) end
        end
        table.sort(extras)
        for _, k in ipairs(extras) do
            addBindRow(k, k)
        end
    elseif tab == "simulation" then
        addToggleRow(SettingsMenu._body, "Cellular Simulation", "simulation", "enabled", true)
        addSliderRow(SettingsMenu._body, "Simulation Radius", "simulation", "radius", 16, 192, 8, "%.0f", 64)
        addSliderRow(SettingsMenu._body, "Max Updates / Tick", "simulation", "max_updates_per_tick", 8, 256, 8, "%.0f", 64)
        addSliderRow(SettingsMenu._body, "Frame Budget (ms)", "simulation", "budget_ms", 0.5, 8.0, 0.25, "%.2f", 2.0)
        addToggleRow(SettingsMenu._body, "Save World On Exit", "storage", "save_on_exit", true)
    end
end

function SettingsMenu.Open(onClose)
    SettingsMenu._onClose = onClose
    if not SettingsMenu._window or SettingsMenu._window.destroyed then
        local win = UI.Window({
            name = "lunar_settings_menu",
            title = "Settings  (saved to data/user.toml)",
            draggable = true,
            resizable = false,
            closeable = true,
            style = {
                position = "absolute",
                alignX = "center",
                alignY = "center",
                width = 560,
                height = 500,
                direction = "column",
                gap = 8,
                padding = 12,
                zIndex = 160,
            },
        })

        win:On("Closed", function()
            cancelListening()
            if SettingsMenu._onClose then
                local cb = SettingsMenu._onClose
                SettingsMenu._onClose = nil
                cb()
            end
        end)

        -- Tab row
        local tabs = win:Row({ style = { width = "100%", height = 34, gap = 6 } })
        local tabDefs = {
            { id = "graphics", label = "Graphics" },
            { id = "audio", label = "Audio" },
            { id = "controls", label = "Controls" },
            { id = "simulation", label = "Simulation" },
        }
        for _, td in ipairs(tabDefs) do
            local btn = tabs:Button({
                text = td.label,
                style = { flexGrow = 1, height = 32 },
            })
            btn:On("Click", function()
                SettingsMenu._activeTab = td.id
                populateTab()
            end)
        end

        -- Settings body
        SettingsMenu._body = win:Column({
            style = {
                width = "100%",
                flexGrow = 1,
                gap = 6,
                padding = 6,
                background = UI.Color(14, 18, 26, 200),
                borderColor = UI.Theme.border,
                borderWidth = 1,
            },
        })

        SettingsMenu._statusLabel = win:Label({
            text = "Changes apply live; click Save to write data/user.toml.",
            style = { width = "100%", height = 18, fontSize = 12, color = UI.Theme.muted },
        })

        -- Footer action buttons
        local footer = win:Row({ style = { width = "100%", height = 36, gap = 8 } })
        local saveBtn = footer:Button({
            text = "Save (user.toml)",
            style = { flexGrow = 1, height = 34, borderColor = UI.Theme.accent },
        })
        saveBtn:On("Click", function()
            local ok = Settings and Settings.Save and Settings.Save()
            if SettingsMenu._statusLabel then
                SettingsMenu._statusLabel:SetText(ok and "Saved user overrides to data/user.toml." or "Failed to save user.toml.")
            end
        end)

        local resetBtn = footer:Button({
            text = "Reset Defaults",
            style = { width = 140, height = 34 },
        })
        resetBtn:On("Click", function()
            if Settings and Settings.Reset then
                Settings.Reset()
                Settings.Save()
            end
            populateTab()
            if SettingsMenu._statusLabel then
                SettingsMenu._statusLabel:SetText("Reset all user overrides to engine.toml defaults.")
            end
        end)

        local closeBtn = footer:Button({
            text = "Close",
            style = { width = 100, height = 34 },
        })
        closeBtn:On("Click", function()
            SettingsMenu.Close()
        end)

        SettingsMenu._window = win
        if Screen and Screen.AddRoot then
            Screen.AddRoot(win)
        end
        if Screen and Screen.OnDraw and not SettingsMenu._pollUnsub then
            SettingsMenu._pollUnsub = Screen.OnDraw(function()
                if not SettingsMenu._listeningAction or not SettingsMenu.IsOpen() then return end
                if not Settings or not Settings.PollPressedChord then return end
                local chord = Settings.PollPressedChord()
                if not chord then return end
                local action = SettingsMenu._listeningAction
                local btn = SettingsMenu._listeningBtn
                -- Releases the dismiss capture and restores the button's current chord.
                cancelListening()
                if chord == "Escape" then
                    if SettingsMenu._statusLabel then
                        SettingsMenu._statusLabel:SetText("Rebind cancelled.")
                    end
                    return
                end
                setVal("keybindings", action, chord)
                if btn and not btn.destroyed then
                    btn:SetText(chord)
                end
                if SettingsMenu._statusLabel then
                    SettingsMenu._statusLabel:SetText("Bound '" .. action .. "' -> " .. chord .. " (click Save to write user.toml).")
                end
            end)
        end
    end

    cancelListening()
    populateTab()
    SettingsMenu._window:SetVisible(true)
    return SettingsMenu
end

function SettingsMenu.Close()
    cancelListening()
    if SettingsMenu._window and not SettingsMenu._window.destroyed then
        SettingsMenu._window:SetVisible(false)
    end
    if SettingsMenu._onClose then
        local cb = SettingsMenu._onClose
        SettingsMenu._onClose = nil
        cb()
    end
end

function SettingsMenu.IsOpen()
    return SettingsMenu._window ~= nil and not SettingsMenu._window.destroyed and SettingsMenu._window.visible == true
end

function SettingsMenu.Destroy()
    cancelListening()
    if SettingsMenu._pollUnsub then
        local unsub = SettingsMenu._pollUnsub
        SettingsMenu._pollUnsub = nil
        unsub()
    end
    if SettingsMenu._window then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(SettingsMenu._window) end
        SettingsMenu._window:Destroy()
        SettingsMenu._window = nil
    end
    SettingsMenu._body = nil
    SettingsMenu._statusLabel = nil
    SettingsMenu._onClose = nil
end

return SettingsMenu
