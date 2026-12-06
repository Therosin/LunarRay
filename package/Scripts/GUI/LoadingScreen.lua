--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/LoadingScreen.lua
-- Centered LunarUI loading screen shown while a world is being initialized or loaded.

local UI = require("lib.LunarUI")

local LoadingScreen = {
    _root = nil,
    _titleLabel = nil,
    _statusLabel = nil,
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
                height = 136,
                direction = "column",
                gap = 10,
                padding = 20,
                background = UI.Color(16, 22, 32, 240),
                borderColor = UI.Theme.accent,
                borderWidth = 2,
                zIndex = 200,
            },
        })

        LoadingScreen._titleLabel = root:Label({
            text = titleText or "Loading World...",
            align = "center",
            style = { width = "100%", height = 28, fontSize = 22, color = UI.Theme.text },
        })

        LoadingScreen._statusLabel = root:Label({
            text = statusText or "Preparing terrain, biomes, and world state...",
            align = "center",
            style = { width = "100%", height = 22, fontSize = 14, color = UI.Theme.muted },
        })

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
    LoadingScreen._root:SetVisible(true)
    return LoadingScreen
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
end

return LoadingScreen
