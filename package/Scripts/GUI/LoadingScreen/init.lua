--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/LoadingScreen/init.lua
-- Centered LunarUI loading screen shown while a world is being initialized or loaded.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")

local LoadingScreen = {
    _root = nil,
    _titleLabel = nil,
    _statusLabel = nil,
    _progress = nil,
}

function LoadingScreen.Show(statusText, titleText)
    if not LoadingScreen._root or LoadingScreen._root.destroyed then
        local root = UI.Panel({
            name = "lunar_loading_screen",
            style = {
                position = "absolute",
                alignX = "center",
                alignY = "center",
                width = 440,
                height = 172,
                direction = "column",
                gap = 10,
                padding = 20,
                background = UI.Color(16, 22, 32, 240),
                borderColor = Theme.Colors.accent,
                borderWidth = 2,
                zIndex = 200,
            },
        })

        LoadingScreen._titleLabel = root:Label({
            text = titleText or "Loading World...",
            align = "center",
            style = { width = "100%", height = 28, fontSize = 22, color = Theme.Colors.text },
        })

        LoadingScreen._statusLabel = root:Label({
            text = statusText or "Preparing terrain, biomes, and world state...",
            align = "center",
            style = { width = "100%", height = 22, fontSize = 14, color = Theme.Colors.muted },
        })

        LoadingScreen._progress = root:Add(require("GUI.LoadingScreen.components.Progress")())

        LoadingScreen._root = root
        if Screen and Screen.AddRoot then
            Screen.AddRoot(root)
        end
    end

    if titleText and LoadingScreen._titleLabel then
        LoadingScreen._titleLabel:SetText(titleText)
    end
    if statusText and LoadingScreen._statusLabel then
        LoadingScreen._statusLabel:SetText(statusText)
    end
    LoadingScreen.SetProgress("initializing", 0, statusText)
    LoadingScreen._root:SetVisible(true)
    return LoadingScreen
end

function LoadingScreen.SetProgress(stage, progress, detail)
    if not LoadingScreen._root or LoadingScreen._root.destroyed then
        return
    end
    local p = tonumber(progress) or 0
    if p < 0 then p = 0 elseif p > 1 then p = 1 end

    LoadingScreen._progress:SetValue(p, 1)
    if type(detail) == "string" and detail ~= "" and LoadingScreen._statusLabel then
        LoadingScreen._statusLabel:SetText(detail)
    end
end

function LoadingScreen.Hide()
    if LoadingScreen._root and not LoadingScreen._root.destroyed then
        LoadingScreen._root:SetVisible(false)
    end
end

function LoadingScreen.Destroy()
    if LoadingScreen._root then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(LoadingScreen._root) end
        LoadingScreen._root:Destroy()
        LoadingScreen._root = nil
    end
    LoadingScreen._titleLabel = nil
    LoadingScreen._statusLabel = nil
    LoadingScreen._progress = nil
end

return LoadingScreen
