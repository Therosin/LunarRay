--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Components/Theme.lua
-- Shared design tokens, state colors, and cursor/input-suppression modal gate helper
-- for all LunarRay application-level UI components.

local UI = require("lib.LunarUI")

local Theme = {}

Theme.Colors = {
    -- Surfaces
    panel          = UI.Color(18, 22, 30, 240),
    panelAlt       = UI.Color(24, 30, 40, 245),
    surface        = UI.Color(30, 36, 48, 255),
    card           = UI.Color(38, 44, 56, 255),
    cardHover      = UI.Color(48, 56, 72, 255),
    cardPressed    = UI.Color(56, 66, 84, 255),
    cardSelected   = UI.Color(24, 52, 72, 255),
    slot           = UI.Color(22, 28, 38, 240),
    slotHover      = UI.Color(36, 46, 62, 248),
    slotSelected   = UI.Color(28, 60, 86, 255),
    input          = UI.Color(15, 20, 28, 255),
    backdrop       = UI.Color(8, 11, 16, 175),

    -- Borders
    border         = UI.Color(68, 80, 100, 255),
    borderSubtle   = UI.Color(50, 60, 76, 220),
    borderSelected = UI.Color(80, 166, 227, 255),

    -- Text
    text           = UI.Color(235, 238, 245, 255),
    muted          = UI.Color(155, 167, 185, 255),
    dim            = UI.Color(115, 126, 144, 255),

    -- Accents & Semantic Tones
    accent         = UI.Color(80, 166, 227, 255),
    accentBg       = UI.Color(26, 66, 98, 255),
    success        = UI.Color(72, 190, 116, 255),
    successBg      = UI.Color(32, 112, 66, 255),
    warning        = UI.Color(238, 184, 72, 255),
    warningBg      = UI.Color(102, 78, 24, 255),
    danger         = UI.Color(236, 112, 102, 255),
    dangerBg       = UI.Color(112, 36, 36, 255),
    info           = UI.Color(110, 185, 245, 255),
    infoBg         = UI.Color(30, 68, 106, 255),
}

Theme.Tones = {
    neutral = { bg = Theme.Colors.surface,   border = Theme.Colors.border,  text = Theme.Colors.text },
    accent  = { bg = Theme.Colors.accentBg,  border = Theme.Colors.accent,  text = Theme.Colors.text },
    success = { bg = Theme.Colors.successBg, border = Theme.Colors.success, text = Theme.Colors.text },
    warning = { bg = Theme.Colors.warningBg, border = Theme.Colors.warning, text = Theme.Colors.text },
    danger  = { bg = Theme.Colors.dangerBg,  border = Theme.Colors.danger,  text = Theme.Colors.text },
    info    = { bg = Theme.Colors.infoBg,    border = Theme.Colors.info,    text = Theme.Colors.text },
}

Theme.Spacing = {
    xs = 4,
    sm = 6,
    md = 10,
    lg = 14,
}

Theme.FontSize = {
    xs = 11,
    sm = 13,
    md = 15,
    lg = 18,
    xl = 22,
}

--- Resolves a tone name or custom { bg, border, text } table.
function Theme.ResolveTone(tone)
    if type(tone) == "table" then
        return {
            bg     = tone.bg or Theme.Colors.surface,
            border = tone.border or Theme.Colors.border,
            text   = tone.text or Theme.Colors.text,
        }
    end
    return Theme.Tones[tone or "neutral"] or Theme.Tones.neutral
end

--- Creates a reusable cursor-unlock + input-suppression gate backed by engine Tokens.
--- Ensures every modal/window claims and releases both gates cleanly with zero leaks.
--- @param name string Stable non-empty token name required by core/Token.cs
--- @param description string?
function Theme.CreateModalGate(name, description)
    assert(type(name) == "string" and name:match("%S") ~= nil, "Theme.CreateModalGate requires a non-empty token name")
    local gate = {
        _name = name,
        _description = description or name,
        _token = nil,
        _release = nil,
        _bound = false,
    }

    local function ensureBound()
        if gate._bound then return end
        if not (Tokens and Tokens.Create) then return end
        gate._token = Tokens.Create(gate._name, { description = gate._description })
        if Screen and Screen.Cursor and Screen.Cursor.BindToken then
            Screen.Cursor.BindToken(gate._token)
        end
        if Input and Input.Suppress and Input.Suppress.BindToken then
            Input.Suppress.BindToken(gate._token)
        end
        gate._bound = true
    end

    function gate:Acquire()
        ensureBound()
        if self._release then return end
        if self._token and self._token.Acquire then
            self._release = self._token:Acquire()
        end
    end

    function gate:Release()
        local rel = self._release
        self._release = nil
        if rel then rel() end
    end

    function gate:IsActive()
        return self._release ~= nil
    end

    return gate
end

return Theme
