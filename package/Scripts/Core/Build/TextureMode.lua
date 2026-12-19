--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Build/TextureMode.lua
-- Cube 2 / Sauerbraten-inspired interactive surface texturing & UV alignment mode
-- for player-spawned entities and 3D models (.obj/.glb/.gltf/boxes).

local Hud = require("GUI.TextureModeHud")

local TextureMode = {
    _actorId = "player:Player01",
    _active = false,
    _reach = 14.0,
    _folders = {},       -- ordered folder names
    _byFolder = {},      -- folder -> list of texture paths
    _folderIndex = 1,
    _textureIndex = 1,
    _scope = "face",     -- "face" | "sides" | "all"
    _brush = {
        texture = "",
        offsetU = 0.0,
        offsetV = 0.0,
        scaleU = 1.0,
        scaleV = 1.0,
        rotationDeg = 0.0,
    },
    _lastTargetName = nil,
    _lastTargetFace = nil,
}

local FALLBACK_TEXTURES = {
    "Textures/Blocks/default_stone.png",
    "Textures/Blocks/default_stone_brick.png",
    "Textures/Blocks/default_cobble.png",
    "Textures/Blocks/default_wood.png",
    "Textures/Blocks/default_glass.png",
    "Textures/Blocks/default_copper_block.png",
}

local SCOPES = { "face", "sides", "all" }

local function isTextureFile(path)
    if type(path) ~= "string" then return false end
    local lower = path:lower()
    -- Skip auxiliary normal/specular/emissive maps from paint cycling
    if lower:find("_nrm.", 1, true) or lower:find("_em.", 1, true) or lower:find("_spc.", 1, true) then
        return false
    end
    return lower:sub(-4) == ".png" or lower:sub(-4) == ".jpg" or lower:sub(-5) == ".jpeg"
end

local function folderOf(path)
    local norm = path:gsub("\\", "/")
    local dir = norm:match("^(.*)/[^/]+$")
    return dir or "Textures"
end

local function baseNameOf(path)
    local norm = tostring(path or ""):gsub("\\", "/")
    return norm:match("([^/]+)$") or norm
end

local function clamp(v, lo, hi)
    if v < lo then return lo end
    if v > hi then return hi end
    return v
end

local function wasKeyPressed(chord)
    if not Input or not Input.GetRawKeyState then return false end
    local st = Input.GetRawKeyState(chord)
    return st ~= nil and st.wasPressedThisFrame == true
end

local function isKeyDown(chord)
    if not Input or not Input.GetRawKeyState then return false end
    local st = Input.GetRawKeyState(chord)
    return st ~= nil and st.isDown == true
end

local function isBlockedByContext()
    if World and World.IsEditMode and World.IsEditMode() then
        return true
    end
    if Screen and ((Screen.IsCursorUnlocked and Screen.IsCursorUnlocked()) or (Screen.IsPointerOverUI and Screen.IsPointerOverUI())) then
        return true
    end
    if Input and Input.Suppress and Input.Suppress.IsActive and Input.Suppress.IsActive() then
        return true
    end
    return false
end

function TextureMode.RefreshLibrary()
    local files = {}
    if Assets and Assets.List then
        local raw = Assets.List("Textures")
        if type(raw) == "table" then
            for _, p in ipairs(raw) do
                if isTextureFile(p) then
                    local clean = tostring(p):gsub("\\", "/")
                    table.insert(files, clean)
                end
            end
        end
    end
    if #files == 0 then
        for _, p in ipairs(FALLBACK_TEXTURES) do
            table.insert(files, p)
        end
    end
    table.sort(files)

    local byFolder = {}
    local folders = {}
    for _, p in ipairs(files) do
        local dir = folderOf(p)
        if not byFolder[dir] then
            byFolder[dir] = {}
            table.insert(folders, dir)
        end
        table.insert(byFolder[dir], p)
    end
    table.sort(folders)

    TextureMode._folders = folders
    TextureMode._byFolder = byFolder
    TextureMode._folderIndex = clamp(TextureMode._folderIndex, 1, math.max(1, #folders))

    local curList = TextureMode.GetCurrentFolderTextures()
    TextureMode._textureIndex = clamp(TextureMode._textureIndex, 1, math.max(1, #curList))
    if #curList > 0 then
        TextureMode._brush.texture = curList[TextureMode._textureIndex]
    end
end

function TextureMode.GetCurrentFolderName()
    return TextureMode._folders[TextureMode._folderIndex] or "Textures"
end

function TextureMode.GetCurrentFolderTextures()
    local dir = TextureMode.GetCurrentFolderName()
    return TextureMode._byFolder[dir] or {}
end

function TextureMode.GetCurrentTexture()
    local list = TextureMode.GetCurrentFolderTextures()
    return list[TextureMode._textureIndex] or TextureMode._brush.texture or ""
end

local function resolveTargetAndSlot(hitOverride)
    local hit = hitOverride or (World and World.RaycastFromCamera and World.RaycastFromCamera(TextureMode._reach, { includeTerrain = false, includeEntities = true }))
    if not hit or hit.kind ~= "entity" or not hit.entity or not hit.entity:IsValid() then
        TextureMode._lastTargetName = nil
        TextureMode._lastTargetFace = nil
        return nil, nil, nil
    end

    local ent = hit.entity
    if Access and not Access.Can(TextureMode._actorId, ent, "configure") then
        TextureMode._lastTargetName = ExpandString("$name [Locked]", { name = ent:GetName() })
        TextureMode._lastTargetFace = nil
        return nil, nil, nil
    end

    local face = ent:ResolveLocalFace(hit.normalX or 0, hit.normalY or 1, hit.normalZ or 0)
    local slot = face
    if TextureMode._scope == "all" then
        slot = "all"
    elseif TextureMode._scope == "sides" then
        if face ~= "top" and face ~= "bottom" then
            slot = "sides"
        end
    end

    TextureMode._lastTargetName = ent:GetName()
    TextureMode._lastTargetFace = (slot ~= face) and ExpandString("$slot/$face", { slot = slot, face = face }) or face
    return ent, slot, face
end

local function applyBrushToTarget(ent, slot)
    if not ent or not slot or TextureMode._brush.texture == "" then
        return false
    end
    local b = TextureMode._brush
    ent:SetSurfaceOverride(slot, b.texture, b.offsetU, b.offsetV, b.scaleU, b.scaleV, b.rotationDeg)
    return true
end

local function syncHud()
    local list = TextureMode.GetCurrentFolderTextures()
    local tex = TextureMode.GetCurrentTexture()
    local b = TextureMode._brush
    Hud.UpdateView({
        folder = TextureMode.GetCurrentFolderName(),
        textureIndex = #list > 0 and TextureMode._textureIndex or 0,
        textureCount = #list,
        texture = tex,
        textureName = baseNameOf(tex),
        scope = TextureMode._scope,
        targetName = TextureMode._lastTargetName,
        targetFace = TextureMode._lastTargetFace,
        offsetU = b.offsetU,
        offsetV = b.offsetV,
        scaleU = b.scaleU,
        scaleV = b.scaleV,
        rotationDeg = b.rotationDeg,
    })
end

function TextureMode.SelectTextureInLibrary(path)
    if type(path) ~= "string" or path == "" then return false end
    local norm = path:gsub("\\", "/")
    local cleanPath = norm:match("^([^#]+)") or norm
    for fi, dir in ipairs(TextureMode._folders) do
        local list = TextureMode._byFolder[dir]
        for ti, item in ipairs(list) do
            if item:lower() == cleanPath:lower() then
                TextureMode._folderIndex = fi
                TextureMode._textureIndex = ti
                TextureMode._brush.texture = norm
                return true
            end
        end
    end
    return false
end

function TextureMode.CycleFolder(delta)
    if #TextureMode._folders == 0 then return end
    local n = #TextureMode._folders
    TextureMode._folderIndex = ((TextureMode._folderIndex - 1 + delta) % n) + 1
    TextureMode._textureIndex = 1
    local list = TextureMode.GetCurrentFolderTextures()
    if #list > 0 then
        TextureMode._brush.texture = list[1]
    end
    syncHud()
end

function TextureMode.CycleTexture(delta, hitOverride)
    local list = TextureMode.GetCurrentFolderTextures()
    if #list == 0 then return false end
    local n = #list
    TextureMode._textureIndex = ((TextureMode._textureIndex - 1 + delta) % n) + 1
    TextureMode._brush.texture = list[TextureMode._textureIndex]

    local ent, slot = resolveTargetAndSlot(hitOverride)
    if ent and slot then
        applyBrushToTarget(ent, slot)
    end
    syncHud()
    return true
end

function TextureMode.CycleScope()
    local idx = 1
    for i, s in ipairs(SCOPES) do
        if s == TextureMode._scope then idx = i; break end
    end
    TextureMode._scope = SCOPES[(idx % #SCOPES) + 1]
    syncHud()
    return TextureMode._scope
end

function TextureMode.NudgeOffset(du, dv, hitOverride)
    local b = TextureMode._brush
    b.offsetU = (b.offsetU + du) % 1.0
    b.offsetV = (b.offsetV + dv) % 1.0
    local ent, slot, face = resolveTargetAndSlot(hitOverride)
    if ent and slot then
        local existing = ent:GetSurfaceOverride(slot) or ent:ResolveSurfaceOverride(face)
        if existing and existing.texture then
            b.texture = existing.texture
        end
        applyBrushToTarget(ent, slot)
    end
    syncHud()
end

function TextureMode.AdjustScale(dsu, dsv, hitOverride)
    local b = TextureMode._brush
    b.scaleU = clamp(b.scaleU + dsu, 0.125, 16.0)
    b.scaleV = clamp(b.scaleV + dsv, 0.125, 16.0)
    local ent, slot, face = resolveTargetAndSlot(hitOverride)
    if ent and slot then
        local existing = ent:GetSurfaceOverride(slot) or ent:ResolveSurfaceOverride(face)
        if existing and existing.texture then
            b.texture = existing.texture
        end
        applyBrushToTarget(ent, slot)
    end
    syncHud()
end

function TextureMode.RotateBrush(degDelta, hitOverride)
    local b = TextureMode._brush
    b.rotationDeg = (b.rotationDeg + (degDelta or 90)) % 360
    local ent, slot, face = resolveTargetAndSlot(hitOverride)
    if ent and slot then
        local existing = ent:GetSurfaceOverride(slot) or ent:ResolveSurfaceOverride(face)
        if existing and existing.texture then
            b.texture = existing.texture
        end
        applyBrushToTarget(ent, slot)
    end
    syncHud()
end

function TextureMode.Eyedropper(hitOverride)
    local ent, slot, face = resolveTargetAndSlot(hitOverride)
    if not ent then return false end
    local ov = (slot and ent:GetSurfaceOverride(slot)) or ent:ResolveSurfaceOverride(face or "top")
    if not ov or not ov.texture then
        return false
    end
    TextureMode._brush.texture = ov.texture
    TextureMode._brush.offsetU = ov.offsetU or 0
    TextureMode._brush.offsetV = ov.offsetV or 0
    TextureMode._brush.scaleU = ov.scaleU or 1
    TextureMode._brush.scaleV = ov.scaleV or 1
    TextureMode._brush.rotationDeg = ov.rotationDeg or 0
    TextureMode.SelectTextureInLibrary(ov.texture)
    syncHud()
    return true
end

function TextureMode.Stamp(hitOverride)
    local ent, slot = resolveTargetAndSlot(hitOverride)
    if not ent or not slot then return false end
    local ok = applyBrushToTarget(ent, slot)
    syncHud()
    return ok
end

function TextureMode.ResetTarget(hitOverride)
    local ent, slot = resolveTargetAndSlot(hitOverride)
    if not ent then return false end
    if TextureMode._scope == "all" then slot = nil end
    local ok = ent:ClearSurfaceOverride(slot)
    syncHud()
    return ok
end

function TextureMode.IsActive()
    return TextureMode._active == true
end

function TextureMode.SetActive(active)
    local nextState = active == true
    if nextState == TextureMode._active then
        return TextureMode._active
    end
    TextureMode._active = nextState
    if nextState and #TextureMode._folders == 0 then
        TextureMode.RefreshLibrary()
    end
    Hud.SetVisible(nextState)
    if nextState then
        syncHud()
    end
    return TextureMode._active
end

function TextureMode.Toggle()
    return TextureMode.SetActive(not TextureMode._active)
end

local inputReleases = {}

local function bindCycle(action, chord, cycle, step)
    local release = Input.RegisterDefaultBinding(action, chord)
    if release then table.insert(inputReleases, release) end
    table.insert(inputReleases, Input.RegisterPressAction(action, function()
        if not TextureMode.IsActive() or isBlockedByContext() then return false end
        cycle(step)
        return true
    end))
end

function TextureMode.Init(actorId)
    if type(actorId) == "string" and actorId ~= "" then
        TextureMode._actorId = actorId
    end
    if #inputReleases == 0 and Input and Input.RegisterDefaultBinding and Input.RegisterPressAction then
        bindCycle("texture_mode_texture_prev", "MouseWheelUp", TextureMode.CycleTexture, -1)
        bindCycle("texture_mode_texture_next", "MouseWheelDown", TextureMode.CycleTexture, 1)
        bindCycle("texture_mode_folder_prev", "Shift+MouseWheelUp", TextureMode.CycleFolder, -1)
        bindCycle("texture_mode_folder_next", "Shift+MouseWheelDown", TextureMode.CycleFolder, 1)
    end
    Hud.Init()
    TextureMode.RefreshLibrary()
    Hud.SetVisible(TextureMode._active)
    return TextureMode
end

function TextureMode.Update(hitOverride)
    if World and World.IsEditMode and World.IsEditMode() then
        if TextureMode._active then
            TextureMode.SetActive(false)
        end
        return false
    end

    if isBlockedByContext() then
        return false
    end

    if wasKeyPressed("T") then
        TextureMode.Toggle()
        return true
    end

    if not TextureMode._active then
        return false
    end

    resolveTargetAndSlot(hitOverride)

    local shift = isKeyDown("Shift")
    local ctrl = isKeyDown("Ctrl")
    local alt = isKeyDown("Alt")

    local nudgeStep = shift and 0.015625 or 0.0625
    if wasKeyPressed("Left") then TextureMode.NudgeOffset(-nudgeStep, 0, hitOverride) end
    if wasKeyPressed("Right") then TextureMode.NudgeOffset(nudgeStep, 0, hitOverride) end
    if wasKeyPressed("Up") then TextureMode.NudgeOffset(0, -nudgeStep, hitOverride) end
    if wasKeyPressed("Down") then TextureMode.NudgeOffset(0, nudgeStep, hitOverride) end

    local scaleStep = shift and 0.0625 or 0.125
    if wasKeyPressed("PageUp") then
        TextureMode.AdjustScale(alt and 0 or scaleStep, ctrl and 0 or scaleStep, hitOverride)
    elseif wasKeyPressed("PageDown") then
        TextureMode.AdjustScale(alt and 0 or -scaleStep, ctrl and 0 or -scaleStep, hitOverride)
    end

    if wasKeyPressed("R") then
        TextureMode.RotateBrush(90, hitOverride)
    end
    if wasKeyPressed("F") then
        TextureMode.CycleScope()
    end
    if wasKeyPressed("C") or wasKeyPressed("MouseMiddle") then
        TextureMode.Eyedropper(hitOverride)
    end
    if wasKeyPressed("MouseLeft") then
        TextureMode.Stamp(hitOverride)
    end
    if wasKeyPressed("Backspace") then
        TextureMode.ResetTarget(hitOverride)
    end

    syncHud()
    return true
end

function TextureMode.Destroy()
    TextureMode._active = false
    for i = #inputReleases, 1, -1 do
        pcall(inputReleases[i])
        inputReleases[i] = nil
    end
    Hud.Destroy()
end

return TextureMode
