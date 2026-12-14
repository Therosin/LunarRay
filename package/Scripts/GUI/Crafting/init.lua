--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Crafting/init.lua
-- Componentized crafting window built from SearchList, SelectableCard, RecipeDetail, and Theme.CreateModalGate.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local SearchList = require("GUI.Components.SearchList")
local SelectableCard = require("GUI.Components.SelectableCard")
local RecipeDetail = require("GUI.Crafting.components.RecipeDetail")
local Session = require("Core.Session")
local Inventory = require("Core.Inventory")
local Crafting = require("Core.Crafting")

local CraftingUI = {
    _root = nil,
    _list = nil,
    _detail = nil,
    _selectedId = nil,
    _stationTag = nil,
    _stationEntityId = nil,
    _actorId = nil,
    _gate = Theme.CreateModalGate("gui_crafting", "Crafting window"),
    _subId = nil,
}

local function ensureBuilt()
    if CraftingUI._root and not CraftingUI._root.destroyed then return end

    local win = UI.Window({
        name = "lunar_crafting_window",
        title = "Crafting",
        visible = false,
        resizable = false,
        style = {
            position = "absolute",
            alignX = "center",
            alignY = "center",
            width = 680,
            height = 420,
            background = Theme.Colors.panel,
            borderColor = Theme.Colors.border,
            borderWidth = 1,
            padding = 12,
            gap = 10,
            direction = "column",
        },
        events = {
            Closed = function()
                CraftingUI._gate:Release()
            end,
        },
    })

    local row = win:Add(UI.Panel({
        style = { direction = "row", gap = 12, flexGrow = 1, minHeight = 0 },
    }))

    CraftingUI._list = row:Add(SearchList({
        name = "crafting_recipe_list",
        placeholder = "Filter recipes...",
        emptyText = "No matching recipes.",
        style = { width = 280 },
        renderItem = function(recipe)
            local invId = CraftingUI._actorId and Inventory.GetContainerId(CraftingUI._actorId)
            local can = invId and Crafting.CanCraft(recipe.id, invId, { actorId = CraftingUI._actorId, stationTag = CraftingUI._stationTag })
            return SelectableCard({
                name = "recipe_card_" .. recipe.id,
                title = recipe.name or recipe.id,
                subtitle = recipe.category or "General",
                badgeText = can and "OK" or "LOCK",
                badgeTone = can and "success" or "neutral",
                selected = CraftingUI._selectedId == recipe.id,
                height = 46,
                onClick = function()
                    CraftingUI._selectedId = recipe.id
                    CraftingUI.Refresh()
                end,
            })
        end,
    }))

    CraftingUI._detail = RecipeDetail.Create({
        onCraft = function(recipeId)
            Crafting.RequestCraft(recipeId, {
                stationEntityId = CraftingUI._stationEntityId,
            }, function(ok, reason)
                if not ok then
                    require("GUI.Notifications").Push(reason or "Craft failed", { tone = "warning" })
                elseif Session.IsClient() then
                    require("GUI.Notifications").Push("Recipe accepted", { tone = "success" })
                end
                CraftingUI.Refresh()
            end)
        end,
    })
    row:Add(CraftingUI._detail.root)

    CraftingUI._root = win
    if Screen and Screen.AddRoot then
        Screen.AddRoot(win)
    end

    if not CraftingUI._subId then
        CraftingUI._subId = Session.On("game.container.changed", function()
            if CraftingUI.IsOpen() then CraftingUI.Refresh() end
        end, "gui_crafting")
        CraftingUI._statsSub = Session.On("game.stats.changed", function(ctx)
            if CraftingUI.IsOpen() and Session.SameActor(ctx.actorId, CraftingUI._actorId) then
                CraftingUI.Refresh()
            end
        end, "gui_crafting")
    end
end

function CraftingUI.Open(opts)
    opts = opts or {}
    ensureBuilt()
    CraftingUI._actorId = opts.actorId or Session.GetLocalActorId()
    CraftingUI._stationTag = opts.stationTag
    CraftingUI._stationEntityId = opts.stationEntityId
    CraftingUI._root.title = opts.title or (opts.stationTag and ("Crafting - " .. opts.stationTag) or "Crafting")
    CraftingUI.Refresh()
    CraftingUI._root:SetVisible(true)
    CraftingUI._gate:Acquire()
    return CraftingUI
end

function CraftingUI.Refresh()
    if not CraftingUI._root or CraftingUI._root.destroyed then return end
    local recipes = Crafting.GetAllRecipes(CraftingUI._stationTag)
    if not CraftingUI._selectedId and recipes[1] then
        CraftingUI._selectedId = recipes[1].id
    end
    CraftingUI._list:SetItems(recipes)
    local selected = CraftingUI._selectedId and Crafting.GetRecipe(CraftingUI._selectedId) or nil
    local invId = CraftingUI._actorId and Inventory.GetContainerId(CraftingUI._actorId) or nil
    CraftingUI._detail:ShowRecipe(selected, invId, CraftingUI._stationTag, CraftingUI._actorId)
end

function CraftingUI.Close()
    if CraftingUI._root and not CraftingUI._root.destroyed then
        CraftingUI._root:SetVisible(false)
    end
    CraftingUI._gate:Release()
end

function CraftingUI.IsOpen()
    return CraftingUI._root ~= nil and not CraftingUI._root.destroyed and CraftingUI._root.visible == true
end

function CraftingUI.GetRoot()
    return CraftingUI._root
end

function CraftingUI.Destroy()
    CraftingUI.Close()
    if CraftingUI._subId then
        Session.Off(CraftingUI._subId)
        Session.Off(CraftingUI._statsSub)
        CraftingUI._statsSub = nil
        CraftingUI._subId = nil
    end
    if CraftingUI._root and not CraftingUI._root.destroyed then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(CraftingUI._root) end
        CraftingUI._root:Destroy()
    end
    CraftingUI._root = nil
    CraftingUI._list = nil
    CraftingUI._detail = nil
end

return CraftingUI
