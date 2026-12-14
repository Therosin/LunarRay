-- Devices/WiringTool.lua
-- StarMade-inspired contextual wiring & overlay UX implemented cleanly in Lua
-- on top of LunarRay's generic World.RaycastFromCamera, Access.*, and IO.* primitives.

local WiringTool = {
    _selectedSourceId = nil,
    _defaultReach = 12.0,
    _autoHideRange = 40.0,
}

local function resolveActor(actorId)
    if actorId and actorId ~= "" then return actorId end
    return "player:Player01"
end

function WiringTool.GetSelectedSource()
    if not WiringTool._selectedSourceId then return nil end
    local ent = Entities and Entities.Get(WiringTool._selectedSourceId)
    if not ent or not ent:IsValid() then
        WiringTool._selectedSourceId = nil
        if IO and IO.WireOverlay then IO.WireOverlay.SetSelectedSource(nil) end
        return nil
    end
    return ent
end

function WiringTool.ClearSelection()
    WiringTool._selectedSourceId = nil
    if IO and IO.WireOverlay then
        IO.WireOverlay.SetSelectedSource(nil)
    end
end

function WiringTool.InteractAtCrosshair(actorId, reach)
    if not World or not World.RaycastFromCamera or not Entities then return false, "World raycast unavailable." end
    local hit = World.RaycastFromCamera(reach or WiringTool._defaultReach)
    if not hit or hit.kind ~= "entity" or not hit.entity then
        return false, nil
    end
    if Game and Game.IsRemoteClient and Game.IsRemoteClient() and Net and Net.Interact then
        Net.Interact(hit.entity:GetId(), function(ok, err)
            if not ok and err then print("[Devices] " .. tostring(err)) end
        end)
        return true, "Interaction requested."
    end
    local ok, err = Entities.Interact(hit.entity, resolveActor(actorId))
    if not ok and err then
        print("[Devices] " .. tostring(err))
    end
    return ok, err
end

function WiringTool.ToggleNetworkAtCrosshair(actorId, reach)
    if not World or not World.RaycastFromCamera or not IO then return false, "IO unavailable." end
    local actor = resolveActor(actorId)
    local hit = World.RaycastFromCamera(reach or WiringTool._defaultReach)
    if not hit or hit.kind ~= "entity" or not hit.entity then
        return false, nil
    end
    return WiringTool.ToggleNetworkForEntity(hit.entity, actor)
end

function WiringTool.ToggleNetworkForEntity(entityOrId, actorId)
    if not IO or not IO.WireOverlay then return false, "Wire overlay unavailable." end
    local actor = resolveActor(actorId)
    local ent = type(entityOrId) == "string" and Entities.Get(entityOrId) or entityOrId
    if not ent or not ent:IsValid() or not ent:HasIO() then
        return false, "Target entity has no IO ports."
    end
    if Access and not Access.Can(actor, ent, "inspect") then
        print("[Wiring] Permission denied (inspect) on " .. ent:GetName())
        return false, "Permission denied (inspect)."
    end

    if IO.WireOverlay.Contains(ent) then
        IO.WireOverlay.Clear()
        return true, "hidden"
    end

    local net = IO.GetConnectedNetwork(ent, actor)
    if net and net.entities and #net.entities > 0 then
        IO.WireOverlay.Show(net.entities)
        return true, "shown"
    end

    return false, "No accessible network entities."
end

function WiringTool.CheckAutoHide(x, y, z, maxRange)
    if not IO or not IO.WireOverlay or not IO.WireOverlay.IsVisible() then
        return false
    end
    local limit = maxRange or WiringTool._autoHideRange
    local visible = IO.WireOverlay.GetVisibleEntities()
    if not visible or #visible == 0 then
        IO.WireOverlay.Clear()
        return true
    end
    local dist = IO.GetMinDistanceToNetwork(visible, x, y, z)
    if dist > limit then
        IO.WireOverlay.Clear()
        return true
    end
    return false
end

function WiringTool.SelectSourceAtCrosshair(actorId, reach)
    if not World or not World.RaycastFromCamera then return false, "World raycast unavailable." end
    local actor = resolveActor(actorId)
    local hit = World.RaycastFromCamera(reach or WiringTool._defaultReach)
    if not hit or hit.kind ~= "entity" or not hit.entity then
        WiringTool.ClearSelection()
        return true, "cleared"
    end

    local ent = hit.entity
    if not ent:HasIO() then
        return false, "Target entity has no IO ports."
    end
    if Access and not Access.Can(actor, ent, "configure") then
        print("[Wiring] Permission denied (configure) on " .. ent:GetName())
        return false, "Permission denied (configure)."
    end

    WiringTool._selectedSourceId = ent:GetId()
    if IO and IO.WireOverlay then
        IO.WireOverlay.SetSelectedSource(ent)
    end
    print(string.format("[Wiring] Selected source: %s (%s)", ent:GetName(), ent:GetId()))
    return true, ent:GetId()
end

local function findWireBetween(srcId, srcPort, dstId, dstPort)
    local wires = IO.GetWires(srcId)
    if not wires or not wires.outgoing then return nil end
    for _, w in ipairs(wires.outgoing) do
        if w.sourcePort == srcPort and w.targetId == dstId and w.targetPort == dstPort then
            return w.id
        end
    end
    return nil
end

function WiringTool.ConnectTargetAtCrosshair(actorId, reach)
    local actor = resolveActor(actorId)
    local src = WiringTool.GetSelectedSource()
    if not src then
        print("[Wiring] No source selected (aim at an IO device and press wire_select first).")
        return false, "No source selected."
    end

    local hit = World and World.RaycastFromCamera and World.RaycastFromCamera(reach or WiringTool._defaultReach)
    if not hit or hit.kind ~= "entity" or not hit.entity then
        return false, "No target entity."
    end

    local dst = hit.entity
    if not dst:HasIO() then
        return false, "Target entity has no IO ports."
    end
    if Access and not Access.Can(actor, dst, "configure") then
        print("[Wiring] Permission denied (configure) on " .. dst:GetName())
        return false, "Permission denied (configure)."
    end

    local srcPorts = IO.GetPorts(src)
    local dstPorts = IO.GetPorts(dst)
    local outs = srcPorts and srcPorts.outputs or {}
    local ins = dstPorts and dstPorts.inputs or {}
    if #outs == 0 or #ins == 0 then
        return false, "Source has no outputs or target has no inputs."
    end

    -- Single-output -> Single-input fast StarMade toggle
    if #outs == 1 and #ins == 1 then
        local sp, dp = outs[1].name, ins[1].name
        local existingWireId = findWireBetween(src:GetId(), sp, dst:GetId(), dp)
        if existingWireId then
            local ok, err = IO.DisconnectWire(existingWireId, actor)
            if ok then
                print(string.format("[Wiring] Disconnected %s.%s -> %s.%s", src:GetName(), sp, dst:GetName(), dp))
                if IO.WireOverlay.IsVisible() then
                    local net = IO.GetConnectedNetwork(src, actor)
                    IO.WireOverlay.Show(net.entities)
                end
            end
            return ok, err
        else
            local wireId, err = IO.Connect(src, sp, dst, dp, actor)
            if wireId then
                print(string.format("[Wiring] Connected %s.%s -> %s.%s (%s)", src:GetName(), sp, dst:GetName(), dp, wireId))
                local net = IO.GetConnectedNetwork(src, actor)
                IO.WireOverlay.Show(net.entities)
                return true, wireId
            end
            print("[Wiring] " .. tostring(err))
            return false, err
        end
    end

    -- Multi-port device: open LunarUI PortPicker window
    local ok, editors = pcall(require, "GUI.DeviceEditor")
    local picker = ok and editors.PortPicker
    if ok and picker and picker.Open then
        picker.Open(src, dst, actor)
        return true, "picker"
    end
    return false, "PortPicker GUI unavailable."
end

return WiringTool
