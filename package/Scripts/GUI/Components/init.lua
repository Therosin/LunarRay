--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Components/init.lua
-- Barrel export for reusable LunarUI application components.

return {
    Theme          = require("GUI.Components.Theme"),
    ActionBar      = require("GUI.Components.ActionBar"),
    Badge          = require("GUI.Components.Badge"),
    StatBar        = require("GUI.Components.StatBar"),
    SelectableCard = require("GUI.Components.SelectableCard"),
    ItemSlot       = require("GUI.Components.ItemSlot"),
    SlotGrid       = require("GUI.Components.SlotGrid"),
    TabBar         = require("GUI.Components.TabBar"),
    SearchList     = require("GUI.Components.SearchList"),
    Tooltip        = require("GUI.Components.Tooltip"),
    Modal          = require("GUI.Components.Modal"),
    ToastFeed      = require("GUI.Components.ToastFeed"),
    InteractPrompt = require("GUI.Components.InteractPrompt"),
}
