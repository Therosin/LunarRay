--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Notifications/init.lua
-- Global HUD toast feed backed by GUI.Components.ToastFeed.
-- Auto-subscribes to loot & crafting completion events for immediate player feedback.

local ToastFeed = require("GUI.Components.ToastFeed")
local Session = require("Core.Session")
local Items = require("Core.Items")

local Notifications = {
    _root = nil,
    _subs = {},
    _tickTask = nil,
}

function Notifications.Init(opts)
    opts = opts or {}
    if Notifications._root and not Notifications._root.destroyed then
        return Notifications
    end

    Notifications._root = ToastFeed({
        name = "lunar_notifications_hud",
        maxVisible = opts.maxVisible or 5,
        defaultDuration = opts.defaultDuration or 3.5,
    })

    if Screen and Screen.AddRoot then
        Screen.AddRoot(Notifications._root)
    end

    if opts.autoSubscribe ~= false then
        Notifications._subs[#Notifications._subs + 1] = Session.On("game.inventory.use_failed", function(ctx)
            Notifications.Push(ctx.reason or "Cannot use item", { tone = "warning" })
        end, "gui_notifications")
        Notifications._subs[#Notifications._subs + 1] = Session.On("game.loot.granted", function(ctx)
            if not ctx or type(ctx.drops) ~= "table" then return end
            for i = 1, #ctx.drops do
                local d = ctx.drops[i]
                if (d.count or 0) > 0 then
                    local def = Items.Get(d.id)
                    Notifications.Push(ExpandString("+$count $name", { count = d.count, name = def and def.name or d.id }), {
                        title = "Acquired",
                        tone = "success",
                    })
                end
            end
        end, "gui_notifications")

        Notifications._subs[#Notifications._subs + 1] = Session.On("game.craft.completed", function(ctx)
            if not ctx or type(ctx.outputs) ~= "table" then return end
            for i = 1, #ctx.outputs do
                local o = ctx.outputs[i]
                local def = Items.Get(o.id)
                Notifications.Push(ExpandString("Crafted ${count}x $name", { count = o.count or 1, name = def and def.name or o.id }), {
                    title = "Crafting",
                    tone = "accent",
                })
            end
        end, "gui_notifications")
    end

    if Tasks and Tasks.set_interval then
        Notifications._tickTask = Tasks.set_interval(function()
            Notifications.Tick(0.1)
        end, 100)
    end

    return Notifications
end

function Notifications.Push(text, opts)
    if not Notifications._root or Notifications._root.destroyed then return nil end
    return Notifications._root:Push(text, opts)
end

function Notifications.Tick(dt)
    if Notifications._root and not Notifications._root.destroyed then
        Notifications._root:Tick(dt)
    end
end

function Notifications.GetRoot()
    return Notifications._root
end

function Notifications.Destroy()
    if Notifications._tickTask and Tasks and Tasks.cancel then
        Tasks.cancel(Notifications._tickTask)
    end
    Notifications._tickTask = nil
    for i = 1, #Notifications._subs do
        Session.Off(Notifications._subs[i])
    end
    Notifications._subs = {}
    if Notifications._root and not Notifications._root.destroyed then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(Notifications._root) end
        Notifications._root:Destroy()
    end
    Notifications._root = nil
end

return Notifications
