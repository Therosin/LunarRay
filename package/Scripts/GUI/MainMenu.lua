--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/MainMenu.lua
-- Pre-world LunarUI Main Menu shown on OnInitPreloaded and OnReturnToMenu.

local UI = require("lib.LunarUI")
local SettingsMenu = require("GUI.SettingsMenu")
local LoadingScreen = require("GUI.LoadingScreen")

local MainMenu = {
    _root = nil,
    _worldNameInput = nil,
    _seedInput = nil,
    _worldsLabel = nil,
}

local function refreshWorldList()
    if not MainMenu._worldsLabel then return end
    local worlds = (Game and Game.ListWorlds and Game.ListWorlds()) or {}
    if #worlds > 0 then
        MainMenu._worldsLabel:SetText("Saved worlds: " .. table.concat(worlds, ", "))
    else
        MainMenu._worldsLabel:SetText("No saved worlds yet — click Play to create 'default'.")
    end
end

function MainMenu.Show()
    if not MainMenu._root or MainMenu._root.destroyed then
        local root = UI.Panel({
            name = "lunar_main_menu",
            style = {
                position = "absolute",
                alignX = "center",
                alignY = "center",
                width = 420,
                height = 390,
                direction = "column",
                gap = 10,
                padding = 22,
                background = UI.Color(16, 22, 32, 235),
                borderColor = UI.Theme.accent,
                borderWidth = 2,
                zIndex = 100,
            },
        })

        root:Label({
            text = "LUNARRAY",
            align = "center",
            style = { width = "100%", height = 34, fontSize = 28, color = UI.Theme.text },
        })
        root:Label({
            text = "Octree Voxel World Engine",
            align = "center",
            style = { width = "100%", height = 20, fontSize = 13, color = UI.Theme.muted },
        })

        MainMenu._worldsLabel = root:Label({
            text = "",
            align = "center",
            style = { width = "100%", height = 18, fontSize = 12, color = UI.Theme.muted },
        })

        local worldRow = root:Row({ style = { width = "100%", height = 32, gap = 8 } })
        worldRow:Label({
            text = "World:",
            style = { width = 58, height = 28, fontSize = 14, color = UI.Theme.text },
        })
        MainMenu._worldNameInput = worldRow:Input({
            value = "default",
            placeholder = "default",
            style = { flexGrow = 1, height = 30 },
        })

        local seedRow = root:Row({ style = { width = "100%", height = 32, gap = 8 } })
        seedRow:Label({
            text = "Seed:",
            style = { width = 58, height = 28, fontSize = 14, color = UI.Theme.text },
        })
        MainMenu._seedInput = seedRow:Input({
            value = "1337",
            placeholder = "1337",
            style = { flexGrow = 1, height = 30 },
        })

        local playBtn = root:Button({
            text = "Play / Continue World",
            style = { width = "100%", height = 38, borderColor = UI.Theme.accent },
        })
        playBtn:On("Click", function()
            local wid = (MainMenu._worldNameInput and MainMenu._worldNameInput.value ~= "" and MainMenu._worldNameInput.value) or "default"
            local seed = tonumber(MainMenu._seedInput and MainMenu._seedInput.value) or 1337
            MainMenu.Hide()
            LoadingScreen.Show("Loading world '" .. wid .. "'...")
            Game.LoadWorld({ world_id = wid, seed = seed, new_world = false })
        end)

        local newBtn = root:Button({
            text = "New World (Reset Save)",
            style = { width = "100%", height = 34 },
        })
        newBtn:On("Click", function()
            local wid = (MainMenu._worldNameInput and MainMenu._worldNameInput.value ~= "" and MainMenu._worldNameInput.value) or "default"
            local seed = tonumber(MainMenu._seedInput and MainMenu._seedInput.value) or math.random(1, 999999)
            MainMenu.Hide()
            LoadingScreen.Show("Generating new world '" .. wid .. "' (seed " .. tostring(seed) .. ")...")
            Game.LoadWorld({ world_id = wid, seed = seed, new_world = true })
        end)

        local settingsBtn = root:Button({
            text = "Settings",
            style = { width = "100%", height = 34 },
        })
        settingsBtn:On("Click", function()
            MainMenu.Hide()
            SettingsMenu.Open(function()
                if Game and Game.GetState and Game.GetState() == "menu" then
                    MainMenu.Show()
                end
            end)
        end)

        local quitBtn = root:Button({
            text = "Quit",
            style = { width = "100%", height = 34 },
        })
        quitBtn:On("Click", function()
            if Game and Game.Quit then Game.Quit(false) end
        end)

        MainMenu._root = root
        if Screen and Screen.AddRoot then
            Screen.AddRoot(root)
        end
    end

    refreshWorldList()
    MainMenu._root:SetVisible(true)
    return MainMenu
end

function MainMenu.Hide()
    if MainMenu._root and not MainMenu._root.destroyed then
        MainMenu._root:SetVisible(false)
    end
end

function MainMenu.Destroy()
    if MainMenu._root then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(MainMenu._root) end
        MainMenu._root:Destroy()
        MainMenu._root = nil
    end
end

return MainMenu
