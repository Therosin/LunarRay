--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Components/Modal.lua
-- Reusable full-screen dimmed backdrop + centered dialog frame + action bar.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local ActionBar = require("GUI.Components.ActionBar")

local Modal = UI.Panel:Extend("LunarModal")

function Modal:Init(opts)
    opts = opts or {}
    self._onDismiss = opts.onDismiss

    UI.Panel.Init(self, {
        name = opts.name or "lunar_modal",
        visible = opts.visible == true,
        dismissible = opts.dismissible ~= false,
        style = {
            position = "absolute",
            left = 0,
            top = 0,
            right = 0,
            bottom = 0,
            background = opts.backdropColor or Theme.Colors.backdrop,
            alignItems = "center",
            justifyContent = "center",
            zIndex = opts.zIndex or 500,
        },
    })

    self._card = self:Add(UI.Panel({
        name = (opts.name or "lunar_modal") .. "_card",
        style = {
            width = opts.width or 420,
            padding = opts.padding or 16,
            gap = 10,
            direction = "column",
            background = Theme.Colors.panel,
            borderColor = opts.borderColor or Theme.Colors.border,
            borderWidth = 1,
        },
    }))

    self._titleEl = self._card:Label({
        text = tostring(opts.title or ""),
        style = {
            fontSize = Theme.FontSize.lg,
            color = opts.titleColor or Theme.Colors.text,
            align = "center",
        },
    })

    self._body = self._card:Add(UI.Panel({
        name = (opts.name or "lunar_modal") .. "_body",
        style = {
            direction = "column",
            gap = 8,
            alignItems = "stretch",
        },
    }))

    if opts.message then
        self._messageEl = self._body:Label({
            text = tostring(opts.message),
            style = {
                fontSize = Theme.FontSize.sm,
                color = Theme.Colors.muted,
                align = "center",
            },
        })
    end

    if type(opts.actions) == "table" and #opts.actions > 0 then
        self._actionBar = self._card:Add(ActionBar.Create({
            name = (opts.name or "lunar_modal") .. "_actions",
            height = 30,
            gap = 8,
            items = opts.actions,
        }))
        self._actionBar:SetStyle({ justifyContent = "center" })
    end
end

function Modal:GetBody()
    return self._body
end

function Modal:SetTitle(title)
    self._titleEl:SetText(tostring(title or ""))
    return self
end

function Modal:SetMessage(msg)
    if not self._messageEl then
        self._messageEl = self._body:Label({
            text = "",
            style = { fontSize = Theme.FontSize.sm, color = Theme.Colors.muted, align = "center" },
        })
    end
    self._messageEl:SetText(tostring(msg or ""))
    return self
end

function Modal:Dismiss()
    if self.destroyed or not self.visible or self.dismissible == false then return false end
    self:SetVisible(false)
    if type(self._onDismiss) == "function" then
        self._onDismiss(self)
    end
    return true
end

return Modal
