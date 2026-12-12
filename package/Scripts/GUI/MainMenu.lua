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

local MainMenu = {
    _root = nil,
    _worldNameInput = nil,
    _seedInput = nil,
    _worldsLabel = nil,
    _serverAddrInput = nil,
    _playerNameInput = nil,
}

local function parseHostPort(raw)
    local text = tostring(raw or ""):match("^%s*(.-)%s*$")
    if text == "" then return "127.0.0.1", 27015 end
    local h, p = text:match("^([^:]+):(%d+)$")
    if h and p then
        return h, math.max(1, math.min(65535, tonumber(p) or 27015))
    end
    return text, 27015
end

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
                width = 430,
                height = 515,
                direction = "column",
                gap = 9,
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

        local function inputText(widget, fallback)
            if widget and type(widget.text) == "string" and widget.text ~= "" then
                return widget.text
            end
            return fallback
        end

        -- A fixed seed is the default; "Random" is the explicit opt-out. An empty
        -- seed field also resolves to the fixed seed instead of generating one.
        local function loadSeed()
            if MainMenu._randomSeedToggle and MainMenu._randomSeedToggle.value then
                return math.random(1, 999999)
            end
            return tonumber(MainMenu._seedInput and MainMenu._seedInput.text) or 183694
        end

        local worldRow = root:Row({ style = { width = "100%", height = 32, gap = 8 } })
        worldRow:Label({
            text = "World:",
            style = { width = 58, height = 28, fontSize = 14, color = UI.Theme.text },
        })
        MainMenu._worldNameInput = worldRow:Input({
            text = "default",
            placeholder = "default",
            style = { flexGrow = 1, height = 30 },
        })

        local seedRow = root:Row({ style = { width = "100%", height = 32, gap = 8 } })
        seedRow:Label({
            text = "Seed:",
            style = { width = 58, height = 28, fontSize = 14, color = UI.Theme.text },
        })
        MainMenu._seedInput = seedRow:Input({
            text = "183694",
            placeholder = "183694",
            style = { flexGrow = 1, height = 30 },
        })
        -- Only the input grows, so adding the toggle narrows it by the toggle's
        -- width and the row keeps its original 100% length.
        MainMenu._randomSeedToggle = seedRow:Toggle({
            text = "Random",
            value = false,
            style = { width = 92, height = 30 },
        })

        local playBtn = root:Button({
            text = "Play / Continue World",
            style = { width = "100%", height = 38, borderColor = UI.Theme.accent },
        })
        playBtn:On("Click", function()
            local wid = inputText(MainMenu._worldNameInput, "default")
            Game.LoadWorld({ world_id = wid, seed = loadSeed(), new_world = false })
        end)

        local newBtn = root:Button({
            text = "New World (Reset Save)",
            style = { width = "100%", height = 34 },
        })
        newBtn:On("Click", function()
            local wid = inputText(MainMenu._worldNameInput, "default")
            Game.LoadWorld({ world_id = wid, seed = loadSeed(), new_world = true })
        end)

        root:Label({
            text = "Multiplayer",
            align = "center",
            style = { width = "100%", height = 18, fontSize = 12, color = UI.Theme.muted },
        })

        local serverRow = root:Row({ style = { width = "100%", height = 30, gap = 8 } })
        serverRow:Label({
            text = "Server:",
            style = { width = 58, height = 26, fontSize = 13, color = UI.Theme.text },
        })
        MainMenu._serverAddrInput = serverRow:Input({
            text = "127.0.0.1:27015",
            placeholder = "127.0.0.1:27015",
            style = { flexGrow = 1, height = 28 },
        })

        local nameRow = root:Row({ style = { width = "100%", height = 30, gap = 8 } })
        nameRow:Label({
            text = "Name:",
            style = { width = 58, height = 26, fontSize = 13, color = UI.Theme.text },
        })
        MainMenu._playerNameInput = nameRow:Input({
            text = "Player",
            placeholder = "Player",
            style = { flexGrow = 1, height = 28 },
        })

        local joinBtn = root:Button({
            text = "Join Server",
            style = { width = "100%", height = 34, borderColor = UI.Theme.accent },
        })
        joinBtn:On("Click", function()
            local host, port = parseHostPort(MainMenu._serverAddrInput and MainMenu._serverAddrInput.text)
            local pname = inputText(MainMenu._playerNameInput, "Player")
            if Game and Game.ConnectServer then
                Game.ConnectServer({ host = host, port = port, player_name = pname })
            end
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
