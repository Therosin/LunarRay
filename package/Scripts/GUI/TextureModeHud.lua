--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/TextureModeHud.lua
-- Retained LunarUI bottom-center HUD strip for Cube 2 / Sauerbraten-style Texture Mode.

local UI = require("lib.LunarUI")

local TextureModeHud = {
    _root = nil,
    _thumb = nil,
    _headerLbl = nil,
    _scopeBadge = nil,
    _statusLbl = nil,
    _hintLbl = nil,
}

local HUD_W = 700
local HUD_H = 80

function TextureModeHud.Init()
    if TextureModeHud._root and not TextureModeHud._root.destroyed then
        return TextureModeHud
    end

    local root = UI.Panel({
        name = "lunar_texture_mode_hud",
        visible = false,
        pointerEvents = false,
        style = {
            position = "absolute",
            alignX = "center",
            bottom = 14,
            width = HUD_W,
            height = HUD_H,
            direction = "row",
            alignItems = "center",
            gap = 10,
            padding = 8,
            background = UI.Color(14, 18, 26, 228),
            borderColor = UI.Theme.accent,
            borderWidth = 2,
            zIndex = 24,
        },
    })

    local thumbFrame = root:Panel({
        name = "texmode_thumb_frame",
        pointerEvents = false,
        style = {
            width = 60,
            height = 60,
            padding = 2,
            background = UI.Color(24, 30, 42, 240),
            borderColor = UI.Theme.border,
            borderWidth = 1,
        },
    })
    TextureModeHud._thumb = thumbFrame:Image({
        name = "texmode_thumb_img",
        texture = "",
        pointerEvents = false,
        style = { width = 54, height = 54 },
    })

    local infoCol = root:Column({
        name = "texmode_info_col",
        pointerEvents = false,
        style = { flexGrow = 1, height = 62, gap = 3 },
    })

    local topRow = infoCol:Row({
        name = "texmode_top_row",
        pointerEvents = false,
        style = { width = "100%", height = 20, gap = 8, alignItems = "center" },
    })
    TextureModeHud._headerLbl = topRow:Label({
        name = "texmode_header",
        text = "TEXTURE MODE",
        pointerEvents = false,
        style = { flexGrow = 1, height = 18, fontSize = 13, color = UI.Theme.text },
    })
    TextureModeHud._scopeBadge = topRow:Label({
        name = "texmode_scope",
        text = "[FACE]",
        align = "center",
        pointerEvents = false,
        style = {
            width = 76,
            height = 18,
            fontSize = 11,
            color = UI.Theme.text,
            background = UI.Theme.active,
            borderColor = UI.Theme.accent,
            borderWidth = 1,
        },
    })

    TextureModeHud._statusLbl = infoCol:Label({
        name = "texmode_status",
        text = "",
        pointerEvents = false,
        style = { width = "100%", height = 16, fontSize = 12, color = UI.Theme.accent },
    })

    TextureModeHud._hintLbl = infoCol:Label({
        name = "texmode_hint",
        text = "Scroll: Paint | Shift+Scroll: Folder | Arrows: Nudge | PgUp/Dn: Scale | R: Rot | F: Scope | MMB/C: Pick | LMB: Stamp | Bksp: Reset | T: Exit",
        pointerEvents = false,
        style = { width = "100%", height = 14, fontSize = 10, color = UI.Theme.muted },
    })

    TextureModeHud._root = root
    if Screen and Screen.AddRoot then
        Screen.AddRoot(root)
    end
    return TextureModeHud
end

function TextureModeHud.SetVisible(visible)
    if TextureModeHud._root and not TextureModeHud._root.destroyed then
        TextureModeHud._root:SetVisible(visible == true)
    end
end

function TextureModeHud.UpdateView(state)
    if not TextureModeHud._root or TextureModeHud._root.destroyed or type(state) ~= "table" then
        return
    end

    if TextureModeHud._thumb then
        local tex = state.texture or ""
        TextureModeHud._thumb:SetTexture(tex)
        TextureModeHud._thumb:SetVisible(tex ~= "")
    end

    if TextureModeHud._headerLbl then
        local folder = state.folder or "Textures"
        local idx = state.textureIndex or 0
        local total = state.textureCount or 0
        local name = state.textureName or "(none)"
        TextureModeHud._headerLbl:SetText(string.format("TEXTURE MODE  |  %s  [%d/%d]  %s", folder, idx, total, name))
    end

    if TextureModeHud._scopeBadge then
        local scope = tostring(state.scope or "face"):upper()
        TextureModeHud._scopeBadge:SetText("[" .. scope .. "]")
    end

    if TextureModeHud._statusLbl then
        local targetText = state.targetName
            and string.format("Aim: %s (%s)", state.targetName, state.targetFace or "?")
            or "Aim at any spawned object / model"
        TextureModeHud._statusLbl:SetText(string.format(
            "%s   |   Off: (%.2f, %.2f)   Scale: (%.2f, %.2f)   Rot: %d deg",
            targetText,
            state.offsetU or 0,
            state.offsetV or 0,
            state.scaleU or 1,
            state.scaleV or 1,
            math.floor((state.rotationDeg or 0) + 0.5)))
    end
end

function TextureModeHud.Destroy()
    if TextureModeHud._root then
        if Screen and Screen.RemoveRoot then
            Screen.RemoveRoot(TextureModeHud._root)
        end
        TextureModeHud._root:Destroy()
        TextureModeHud._root = nil
    end
    TextureModeHud._thumb = nil
    TextureModeHud._headerLbl = nil
    TextureModeHud._scopeBadge = nil
    TextureModeHud._statusLbl = nil
    TextureModeHud._hintLbl = nil
end

return TextureModeHud
