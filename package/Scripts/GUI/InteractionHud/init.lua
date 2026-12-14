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

local Interaction = require("Core.Interaction")
local Notifications = require("GUI.Notifications")

local function focus()
    if Screen.IsCursorUnlocked() or Game.IsPaused() or World.IsEditMode() or Input.Suppress.IsActive() then return end
    local hit = World.RaycastFromCamera(5)
    if hit and hit.entity then
        local id = hit.entity:GetId()
        return Interaction.GetPrompt(id), hit.entity
    end
end

local function interact()
    local prompt, entity = focus()
    if not prompt then return false end -- let the device pack handle wiring and switches
    local prefab = entity:GetPrefabId()
    local id = prompt.targetId
    Interaction.Request(id, nil, function(ok, err)
        if not ok then
            Notifications.Push(err or "Interaction failed", { tone = "warning" })
        elseif prefab == "treasure_chest" then
            require("GUI.Container").Open("chest:" .. id, { title = "Supply chest", capacity = 18 })
        elseif prefab == "field_bench" then
            require("GUI.Crafting").Open({ stationTag = "workbench", stationEntityId = id })
        end
    end)
    return true
end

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
    InteractionHud._unsubscribe = Input.RegisterPressAction("interact", interact, 40)
    InteractionHud._task = Tasks.set_interval(function()
        local prompt = focus()
        if prompt then
            prompt.keyHint = Input.GetBinding("interact") or prompt.keyHint
            InteractionHud.Show(prompt)
        else
            InteractionHud.Hide()
        end
    end, 125)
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
    if InteractionHud._unsubscribe then InteractionHud._unsubscribe() end
    if InteractionHud._task then Tasks.cancel(InteractionHud._task) end
    InteractionHud._unsubscribe, InteractionHud._task = nil, nil
    if InteractionHud._root and not InteractionHud._root.destroyed then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(InteractionHud._root) end
        InteractionHud._root:Destroy()
    end
    InteractionHud._root = nil
end

return InteractionHud
