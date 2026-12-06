--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/PauseMenu.lua
-- Centered LunarUI Esc Pause Menu shown when Game.IsPaused() is true.

local UI = require("lib.LunarUI")
local SettingsMenu = require("GUI.SettingsMenu")

local PauseMenu = {
    _root = nil,
    _statusLabel = nil,
}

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
            background = UI.Color(16, 22, 32, 238),
            borderColor = UI.Theme.accent,
            borderWidth = 2,
            zIndex = 140,
        },
    })

    root:Label({
        text = "PAUSED",
        align = "center",
        style = { width = "100%", height = 30, fontSize = 24, color = UI.Theme.text },
    })

    PauseMenu._statusLabel = root:Label({
        text = "Press Esc to resume",
        align = "center",
        style = { width = "100%", height = 18, fontSize = 12, color = UI.Theme.muted },
    })

    local resumeBtn = root:Button({
        text = "Resume",
        style = { width = "100%", height = 36, borderColor = UI.Theme.accent },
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
        if Game and Game.ReturnToMenu then Game.ReturnToMenu(true) end
    end)

    local quitBtn = root:Button({
        text = "Save & Quit",
        style = { width = "100%", height = 34 },
    })
    quitBtn:On("Click", function()
        SettingsMenu.Close()
        if Game and Game.Quit then Game.Quit(true) end
    end)

    PauseMenu._root = root
    if Screen and Screen.AddRoot then
        Screen.AddRoot(root)
    end
    return PauseMenu
end

function PauseMenu.SetVisible(visible)
    if not PauseMenu._root or PauseMenu._root.destroyed then return end
    if visible and PauseMenu._statusLabel then
        PauseMenu._statusLabel:SetText("Press Esc to resume")
    end
    PauseMenu._root:SetVisible(visible == true)
    if not visible and SettingsMenu.IsOpen() then
        SettingsMenu.Close()
    end
end

function PauseMenu.Destroy()
    if PauseMenu._root then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(PauseMenu._root) end
        PauseMenu._root:Destroy()
        PauseMenu._root = nil
    end
    PauseMenu._statusLabel = nil
end

return PauseMenu
