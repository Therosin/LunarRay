--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/PauseMenu/init.lua
-- Centered LunarUI Esc Pause Menu built with shared Theme tokens.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local SettingsMenu = require("GUI.SettingsMenu")

local PauseMenu = {
    _root = nil,
    _statusLabel = nil,
    _saveButton = nil,
    _menuButton = nil,
    _quitButton = nil,
}

local function isRemote()
    return Game and Game.IsRemoteClient and Game.IsRemoteClient() == true
end

local function dismissHint()
    local chord = Input and Input.GetBinding and Input.GetBinding("ui_dismiss")
    return "Press " .. tostring(chord or "Esc") .. " to resume"
end

local function refreshSessionActions()
    local remote = isRemote()
    if PauseMenu._saveButton then PauseMenu._saveButton:SetVisible(not remote) end
    if PauseMenu._menuButton then PauseMenu._menuButton:SetText(remote and "Return to Main Menu" or "Save & Return to Main Menu") end
    if PauseMenu._quitButton then PauseMenu._quitButton:SetText(remote and "Quit" or "Save & Quit") end
end

function PauseMenu.Init()
    if PauseMenu._root and not PauseMenu._root.destroyed then
        return PauseMenu
    end

    local root = UI.Panel({
        name = "lunar_pause_menu",
        visible = false,
        style = {
            position = "absolute",
            alignX = "center",
            alignY = "center",
            width = 340,
            height = 310,
            direction = "column",
            gap = 10,
            padding = 20,
            background = Theme.Colors.panel,
            borderColor = Theme.Colors.accent,
            borderWidth = 2,
            zIndex = 140,
        },
    })

    root:Label({
        text = "PAUSED",
        align = "center",
        style = { width = "100%", height = 30, fontSize = 24, color = Theme.Colors.text },
    })

    PauseMenu._statusLabel = root:Label({
        text = dismissHint(),
        align = "center",
        style = { width = "100%", height = 18, fontSize = 12, color = Theme.Colors.muted },
    })

    local resumeBtn = root:Button({
        text = "Resume",
        style = { width = "100%", height = 36, borderColor = Theme.Colors.accent },
    })
    resumeBtn:On("Click", function()
        SettingsMenu.Close()
        if Game and Game.SetPaused then Game.SetPaused(false) end
    end)

    local saveBtn = root:Button({
        text = "Save World",
        style = { width = "100%", height = 34 },
    })
    saveBtn:On("Click", function()
        if isRemote() then return end
        local ok = Game and Game.SaveWorld and Game.SaveWorld()
        if PauseMenu._statusLabel then
            PauseMenu._statusLabel:SetText(ok and "World saved." or "Save failed.")
        end
    end)

    local settingsBtn = root:Button({
        text = "Settings",
        style = { width = "100%", height = 34 },
    })
    settingsBtn:On("Click", function()
        PauseMenu.SetVisible(false)
        SettingsMenu.Open(function()
            if Game and Game.IsPaused and Game.IsPaused() then
                PauseMenu.SetVisible(true)
            end
        end)
    end)

    local menuBtn = root:Button({
        text = "Save & Return to Main Menu",
        style = { width = "100%", height = 34 },
    })
    menuBtn:On("Click", function()
        SettingsMenu.Close()
        if Game and Game.ReturnToMenu then Game.ReturnToMenu(not isRemote()) end
    end)

    local quitBtn = root:Button({
        text = "Save & Quit",
        style = { width = "100%", height = 34 },
    })
    quitBtn:On("Click", function()
        SettingsMenu.Close()
        if Game and Game.Quit then Game.Quit(not isRemote()) end
    end)

    PauseMenu._root = root
    PauseMenu._saveButton = saveBtn
    PauseMenu._menuButton = menuBtn
    PauseMenu._quitButton = quitBtn
    refreshSessionActions()

    if Screen and Screen.AddRoot then
        Screen.AddRoot(root)
    end
    return PauseMenu
end

function PauseMenu.SetVisible(visible)
    if not PauseMenu._root or PauseMenu._root.destroyed then return end
    if visible then
        refreshSessionActions()
        if PauseMenu._statusLabel then
            PauseMenu._statusLabel:SetText(dismissHint())
        end
    else
        SettingsMenu.Close()
    end
    PauseMenu._root:SetVisible(visible == true)
end

function PauseMenu.Destroy()
    SettingsMenu.Close()
    if PauseMenu._root and not PauseMenu._root.destroyed then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(PauseMenu._root) end
        PauseMenu._root:Destroy()
    end
    PauseMenu._root = nil
    PauseMenu._statusLabel = nil
    PauseMenu._saveButton = nil
    PauseMenu._menuButton = nil
    PauseMenu._quitButton = nil
end

return PauseMenu
