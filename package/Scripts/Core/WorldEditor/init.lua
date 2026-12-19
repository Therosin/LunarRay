--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/WorldEditor/init.lua
-- Optional Lua terrain editor: mode lifecycle, tool/brush/depth state, input
-- handling and the compact LunarUI panel. Geometry, raycasting, undo history and
-- authority stay in the engine (World.Edit.* / Net.EditTerrainOp).
--
-- Games opt in from Scripts/main.lua:
--   local WorldEditor = require("Core.WorldEditor")
--   WorldEditor.Init()
-- and call WorldEditor.Shutdown() from OnWorldUnloading.

local Selection = require("Core.WorldEditor.Selection")
local Tools = require("Core.WorldEditor.Tools")
local WorldEditorUI = require("GUI.WorldEditor")

local WorldEditor = {
    _initialized = false,
    _active = false,
    _tool = Tools.CARVE_PLACE,
    _depth = 4,
    _brushIndex = 1,
    _brushChosen = false,
    _brushes = {},
    _brushRevision = nil,
    _sculptStep = 0.125,
    _reach = 64.0,
    _hit = nil,
    _selection = nil,
    _status = nil,
    _statusError = false,
    _statusFrames = 0,
    _frameTaskId = nil,
    _uiReady = false,
}

local STATUS_FRAMES = 150

local function hasEditApi()
    return World ~= nil and World.Edit ~= nil
        and World.Edit.IsAvailable ~= nil and World.Edit.IsAvailable() == true
end

local function isPaused()
    return Game ~= nil and Game.IsPaused ~= nil and Game.IsPaused() == true
end

local function isSuppressed()
    return Input ~= nil and Input.Suppress ~= nil and Input.Suppress.IsActive ~= nil
        and Input.Suppress.IsActive() == true
end

local function isTextInputActive()
    return Screen ~= nil and Screen.IsTextInputActive ~= nil and Screen.IsTextInputActive() == true
end

local function binding(action, fallback)
    local value = Input and Input.GetBinding and Input.GetBinding(action)
    if type(value) == "string" and value ~= "" then
        return value
    end
    return fallback
end

local function fallbackBrush()
    return { block = "stone", label = "stone" }
end

function WorldEditor.GetBrush()
    local brush = WorldEditor._brushes[WorldEditor._brushIndex]
    return brush or fallbackBrush()
end

function WorldEditor.RefreshBrushes()
    local previous = WorldEditor.GetBrush().label
    local quick = Brushes and Brushes.GetQuickSlots and Brushes.GetQuickSlots() or {}
    if type(quick) ~= "table" then quick = {} end

    WorldEditor._brushes = quick
    WorldEditor._brushRevision = Brushes and Brushes.GetRevision and Brushes.GetRevision() or nil

    local index = nil
    if previous and WorldEditor._brushChosen then
        for i, brush in ipairs(quick) do
            if brush.label == previous then
                index = i
                break
            end
        end
    end

    if not index and not WorldEditor._brushChosen then
        for i, brush in ipairs(quick) do
            if brush.label == "stone" or brush.block == "stone" then
                index = i
                break
            end
        end
    end

    index = index or WorldEditor._brushIndex or 1
    if #quick == 0 then
        WorldEditor._brushIndex = 1
    else
        WorldEditor._brushIndex = math.max(1, math.min(#quick, index))
    end
    return WorldEditor._brushes
end

function WorldEditor.SetStatus(message, isError)
    if message and message ~= "" then
        WorldEditor._status = tostring(message)
        WorldEditor._statusError = isError == true
        WorldEditor._statusFrames = STATUS_FRAMES
    else
        WorldEditor._status = nil
        WorldEditor._statusError = false
        WorldEditor._statusFrames = 0
    end
end

function WorldEditor.SelectTool(tool)
    if Tools.IsTool(tool) then
        WorldEditor._tool = tool
    end
    return WorldEditor._tool
end

function WorldEditor.SetGridDepth(depth)
    local value = math.floor(tonumber(depth) or WorldEditor._depth)
    local range = World and World.Edit and World.Edit.GetGridDepthRange
        and World.Edit.GetGridDepthRange() or nil
    local low = (range and range.min) or 2
    local high = (range and range.max) or 7
    WorldEditor._depth = math.max(low, math.min(high, value))
    return WorldEditor._depth
end

function WorldEditor.SetBrushIndex(index)
    local value = math.floor(tonumber(index) or 1)
    local count = #WorldEditor._brushes
    if count > 0 then
        WorldEditor._brushIndex = math.max(1, math.min(count, value))
        WorldEditor._brushChosen = true
    end
    return WorldEditor._brushIndex
end

function WorldEditor.IsActive()
    return WorldEditor._active == true
end

local function resultHandler(ok, err)
    if ok then return end
    WorldEditor.SetStatus(err or "Terrain edit rejected.", true)
end

local function dispatchContext(useNetwork)
    return {
        hit = WorldEditor._hit,
        selection = WorldEditor._selection,
        depth = WorldEditor._depth,
        brush = WorldEditor.GetBrush(),
        sculptStep = WorldEditor._sculptStep,
        useNetwork = useNetwork,
        onResult = resultHandler,
    }
end

local function selectToolFromUI(tool)
    WorldEditor.SelectTool(tool)
end

local function cycleLayerFromUI(kind)
    if not WorldEditor._active then return end
    if not WorldEditor._hit then
        WorldEditor.SetStatus("Aim at terrain.", true)
        return
    end
    local ctx = dispatchContext(Tools.IsRemoteClient())
    Tools.Cycle(kind, ctx)
end

local function undoFromUI()
    if not WorldEditor._active then return end
    local ok, err = Tools.Undo({ onResult = nil })
    if not ok then WorldEditor.SetStatus(err or "Nothing to undo.", true) end
end

local function redoFromUI()
    if not WorldEditor._active then return end
    local ok, err = Tools.Redo({ onResult = nil })
    if not ok then WorldEditor.SetStatus(err or "Nothing to redo.", true) end
end

local function exitFromUI()
    WorldEditor.Disable()
end

local function updateSelectionPreview(effectiveTool)
    local selection = WorldEditor._selection
    if not selection then
        if World.Preview and World.Preview.Clear then World.Preview.Clear() end
        return
    end
    if World.Preview and World.Preview.SetSelection then
        local applied = World.Preview.SetSelection(selection, { mode = Tools.PreviewMode(effectiveTool) })
        if not applied and World.Preview.Clear then World.Preview.Clear() end
    end
end

local function resolveTarget()
    -- Target and selection (read-only on remote clients too).
    local reach = World.Edit.GetReach and World.Edit.GetReach() or WorldEditor._reach
    WorldEditor._reach = reach
    if World.RaycastFromCamera then
        WorldEditor._hit = World.RaycastFromCamera(reach, { includeTerrain = true, includeEntities = false })
    else
        WorldEditor._hit = nil
    end
    WorldEditor._selection = Selection.Resolve(WorldEditor._hit, WorldEditor._depth)
end

local function refreshBrushesIfChanged()
    local revision = Brushes and Brushes.GetRevision and Brushes.GetRevision() or nil
    if revision ~= nil and revision ~= WorldEditor._brushRevision then
        WorldEditor.RefreshBrushes()
    end
end

local function currentTool()
    local faceDown = Input and Input.IsDown and Input.IsDown("edit_face_mode") == true
    local cornerDown = Input and Input.IsDown and Input.IsDown("edit_corner_mode") == true
    return Tools.ResolveEffectiveTool(WorldEditor._tool, faceDown, cornerDown)
end

local function selectPaletteSlot()
    -- Palette quick slots are editor-local while edit mode is active.
    if Input and Input.WasPressed then
        for i = 1, math.min(8, #WorldEditor._brushes) do
            if Input.WasPressed("palette_" .. i) then
                WorldEditor.SetBrushIndex(i)
            end
        end
    end
end

local inputReleases = {}

local function bindStep(action, chord, direction, changeDepth)
    local release = Input.RegisterDefaultBinding(action, chord)
    if release then table.insert(inputReleases, release) end
    table.insert(inputReleases, Input.RegisterPressAction(action, function()
        if not WorldEditor._active or isPaused() or isSuppressed() or isTextInputActive()
            or not hasEditApi() or (Screen and Screen.IsPointerOverUI and Screen.IsPointerOverUI()) then
            return false
        end
        if not changeDepth and Screen and Screen.IsCursorUnlocked and Screen.IsCursorUnlocked() then
            return false
        end

        -- A previous step in this dispatch may have changed the terrain under the ray.
        resolveTarget()
        if not WorldEditor._selection then return changeDepth end
        if changeDepth then
            WorldEditor.SetGridDepth(WorldEditor._depth + direction)
            WorldEditor._selection = Selection.Resolve(WorldEditor._hit, WorldEditor._depth)
            updateSelectionPreview(currentTool())
        else
            refreshBrushesIfChanged()
            selectPaletteSlot()
            local ctx = dispatchContext(Tools.IsRemoteClient())
            ctx.tool = currentTool()
            ctx.scrollDir = direction
            Tools.Run(ctx)
        end
        return true
    end))
end

function WorldEditor.Init(opts)
    if WorldEditor._initialized then
        return WorldEditor
    end
    WorldEditor._initialized = true
    opts = opts or {}

    if opts.tool then WorldEditor.SelectTool(opts.tool) end

    WorldEditor.RefreshBrushes()
    if opts.brushIndex then
        WorldEditor.SetBrushIndex(opts.brushIndex)
    elseif type(opts.brush) == "string" then
        for i, brush in ipairs(WorldEditor._brushes) do
            if brush.label == opts.brush or brush.block == opts.brush then
                WorldEditor.SetBrushIndex(i)
                break
            end
        end
    end

    if World and World.Edit then
        if World.Edit.GetDefaultGridDepth then
            WorldEditor._depth = World.Edit.GetDefaultGridDepth()
        end
        if World.Edit.GetSculptStep then
            WorldEditor._sculptStep = World.Edit.GetSculptStep()
        end
        if World.Edit.GetReach then
            WorldEditor._reach = World.Edit.GetReach()
        end
    end
    if opts.depth then WorldEditor.SetGridDepth(opts.depth) end

    if opts.showUI ~= false then
        WorldEditorUI.Init({
            onSelectTool = selectToolFromUI,
            onCycleCover = function() cycleLayerFromUI("cover") end,
            onCycleEffect = function() cycleLayerFromUI("effect") end,
            onUndo = undoFromUI,
            onRedo = redoFromUI,
            onExit = exitFromUI,
        })
        WorldEditor._uiReady = true
        WorldEditorUI.SetVisible(false)
    end

    if Input and Input.RegisterDefaultBinding and Input.RegisterPressAction then
        bindStep("editor_carve", "MouseWheelUp", 1, false)
        bindStep("editor_place", "MouseWheelDown", -1, false)
        bindStep("editor_depth_up", "Ctrl+MouseWheelUp", 1, true)
        bindStep("editor_depth_down", "Ctrl+MouseWheelDown", -1, true)
    end

    if Tasks and Tasks.on_frame then
        WorldEditor._frameTaskId = Tasks.on_frame(function()
            WorldEditor.Update()
        end)
    end

    return WorldEditor
end

function WorldEditor.Enable()
    if not WorldEditor._initialized then
        WorldEditor.Init()
    end
    if WorldEditor._active then
        return true
    end
    if not hasEditApi() or not World.SetEditMode then
        WorldEditor.SetStatus("Terrain editing is unavailable.", true)
        return false
    end

    WorldEditor._active = true
    WorldEditor._hit = nil
    WorldEditor._selection = nil
    WorldEditor._status = nil
    WorldEditor._statusFrames = 0
    World.SetEditMode(true)
    WorldEditor.RefreshBrushes()
    if World.Preview and World.Preview.Clear then World.Preview.Clear() end
    if WorldEditor._uiReady then WorldEditorUI.SetVisible(true) end
    return true
end

function WorldEditor.Disable()
    if WorldEditor._active then
        WorldEditor._active = false
        WorldEditor._hit = nil
        WorldEditor._selection = nil
        if World.SetEditMode then World.SetEditMode(false) end
        if World.Preview and World.Preview.Clear then World.Preview.Clear() end
    end
    if WorldEditor._uiReady then WorldEditorUI.SetVisible(false) end
    return false
end

function WorldEditor.Toggle()
    if WorldEditor._active then
        return WorldEditor.Disable()
    end
    return WorldEditor.Enable()
end

function WorldEditor.Shutdown()
    for i = #inputReleases, 1, -1 do
        pcall(inputReleases[i])
        inputReleases[i] = nil
    end
    if WorldEditor._frameTaskId and Tasks and Tasks.cancel then
        pcall(Tasks.cancel, WorldEditor._frameTaskId)
    end
    WorldEditor._frameTaskId = nil

    WorldEditor.Disable()
    if WorldEditorUI.Destroy then WorldEditorUI.Destroy() end

    WorldEditor._uiReady = false
    WorldEditor._initialized = false
    WorldEditor._tool = Tools.CARVE_PLACE
    WorldEditor._brushChosen = false
    WorldEditor._brushes = {}
    WorldEditor._brushRevision = nil
    WorldEditor._status = nil
    WorldEditor._statusFrames = 0
end

function WorldEditor.GetState()
    return {
        active = WorldEditor._active,
        tool = WorldEditor._tool,
        depth = WorldEditor._depth,
        brushIndex = WorldEditor._brushIndex,
        brush = WorldEditor.GetBrush(),
        sculptStep = WorldEditor._sculptStep,
    }
end

function WorldEditor.Update()
    if not WorldEditor._initialized then return end

    local paused = isPaused()
    local suppressed = isSuppressed()
    local textInput = isTextInputActive()

    if not paused and not suppressed and not textInput
        and Input and Input.WasPressed and Input.WasPressed("toggle_edit") then
        WorldEditor.Toggle()
    end

    if not WorldEditor._active then
        if WorldEditor._uiReady then WorldEditorUI.SetVisible(false) end
        return
    end

    if paused then
        if WorldEditor._uiReady then WorldEditorUI.SetVisible(false) end
        return
    end
    if WorldEditor._uiReady then
        WorldEditorUI.SetVisible(not suppressed and not textInput)
    end

    if not hasEditApi() then
        WorldEditor.Disable()
        return
    end

    refreshBrushesIfChanged()
    local effectiveTool = currentTool()
    local remote = Tools.IsRemoteClient()
    local localAuthority = World.Edit.IsLocalAuthority and World.Edit.IsLocalAuthority() == true

    if not suppressed and not textInput then selectPaletteSlot() end
    resolveTarget()
    updateSelectionPreview(effectiveTool)

    -- Undo/redo work with a free cursor, matching the previous engine behaviour.
    if not suppressed and not textInput and Input and Input.WasPressed then
        if Input.WasPressed("edit_undo") then
            local ok, err = Tools.Undo({})
            if ok then
                WorldEditor.SetStatus("Undo", false)
            elseif err then
                WorldEditor.SetStatus(err, true)
            end
        elseif Input.WasPressed("edit_redo") then
            local ok, err = Tools.Redo({})
            if ok then
                WorldEditor.SetStatus("Redo", false)
            elseif err then
                WorldEditor.SetStatus(err, true)
            end
        end
    end

    local cursorUnlocked = Screen and Screen.IsCursorUnlocked and Screen.IsCursorUnlocked() == true
    local overUI = Screen and Screen.IsPointerOverUI and Screen.IsPointerOverUI() == true
    local canEdit = WorldEditor._hit ~= nil and WorldEditor._selection ~= nil
        and not cursorUnlocked and not overUI and not suppressed and not textInput

    if canEdit and Input and Input.WasPressed then
        if Input.WasPressed("edit_paint") then
            Tools.Cycle("cover", dispatchContext(remote))
        elseif Input.WasPressed("edit_subdivide") then
            Tools.Cycle("effect", dispatchContext(remote))
        end
    end

    if canEdit and Input and Input.WasPressed then
        local button = nil
        if Input.WasPressed("MouseLeft") then
            button = "left"
        elseif Input.WasPressed("MouseRight") then
            button = "right"
        end
        if button then
            local ctx = dispatchContext(remote)
            ctx.tool = effectiveTool
            ctx.button = button
            Tools.Run(ctx)
        end
    end

    if WorldEditor._uiReady then
        local history = World.Edit.GetHistory and World.Edit.GetHistory() or { undo = 0, redo = 0 }
        local status, statusError = nil, false
        if WorldEditor._statusFrames > 0 then
            status = WorldEditor._status
            statusError = WorldEditor._statusError
            WorldEditor._statusFrames = WorldEditor._statusFrames - 1
        else
            WorldEditor._status = nil
        end

        local brush = WorldEditor.GetBrush()
        local gridSize = World.Edit.GetGridSize and World.Edit.GetGridSize(WorldEditor._depth) or 0
        WorldEditorUI.UpdateView({
            active = true,
            remote = remote,
            selectedTool = WorldEditor._tool,
            effectiveTool = effectiveTool,
            gridSize = gridSize,
            gridDepth = WorldEditor._depth,
            brushLabel = brush.label or brush.block or "Stone",
            sculptStep = WorldEditor._sculptStep,
            undoCount = history.undo or 0,
            redoCount = history.redo or 0,
            undoEnabled = localAuthority and (history.undo or 0) > 0,
            redoEnabled = localAuthority and (history.redo or 0) > 0,
            hints = {
                face = binding("edit_face_mode", "F"),
                corner = binding("edit_corner_mode", "R"),
                cover = binding("edit_paint", "T"),
                effect = binding("edit_subdivide", "G"),
                undo = binding("edit_undo", "Ctrl+Z"),
                redo = binding("edit_redo", "Ctrl+Y"),
                exit = binding("toggle_edit", "F2"),
            },
            target = Selection.Describe(WorldEditor._selection),
            status = status,
            statusIsError = statusError,
        })
    end
end

return WorldEditor
