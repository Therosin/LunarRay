--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/InteractionHud/init.lua
-- Contextual interaction prompt HUD built on GUI.Components.InteractPrompt.

local InteractPrompt = require("GUI.Components.InteractPrompt")

local InteractionHud = {
    _root = nil,
}

function InteractionHud.Init(opts)
    opts = opts or {}
    if InteractionHud._root and not InteractionHud._root.destroyed then
        return InteractionHud
    end

    InteractionHud._root = InteractPrompt({
        name = "lunar_interaction_hud",
        bottom = opts.bottom or 120,
    })

    if Screen and Screen.AddRoot then
        Screen.AddRoot(InteractionHud._root)
    end
    return InteractionHud
end

function InteractionHud.Show(prompt)
    if not InteractionHud._root or InteractionHud._root.destroyed then return end
    InteractionHud._root:Show(prompt)
end

function InteractionHud.Hide()
    if InteractionHud._root and not InteractionHud._root.destroyed then
        InteractionHud._root:Hide()
    end
end

function InteractionHud.GetRoot()
    return InteractionHud._root
end

function InteractionHud.Destroy()
    if InteractionHud._root and not InteractionHud._root.destroyed then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(InteractionHud._root) end
        InteractionHud._root:Destroy()
    end
    InteractionHud._root = nil
end

return InteractionHud
