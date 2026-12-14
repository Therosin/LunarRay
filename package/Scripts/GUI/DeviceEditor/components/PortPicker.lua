-- GUI/DeviceEditor/components/PortPicker.lua
-- Compact LunarUI window for wiring multi-port IO entities.
-- Uses its own Tokens lease bound to Screen.Cursor and Input.Suppress.

local UI = require("lib.LunarUI")

local PortPicker = {
    _window = nil,
    _content = nil,
    _statusLabel = nil,
    _srcId = nil,
    _dstId = nil,
    _actorId = "player:Player01",
    _selectedOut = nil,
}

local gate = require("GUI.Components.Theme").CreateModalGate("port_picker", "PortPicker")

local function findWireBetween(srcId, srcPort, dstId, dstPort)
    local wires = IO and IO.GetWires and IO.GetWires(srcId) or nil
    if not wires or not wires.outgoing then return nil end
    for _, w in ipairs(wires.outgoing) do
        if w.sourcePort == srcPort and w.targetId == dstId and w.targetPort == dstPort then
            return w.id
        end
    end
    return nil
end

function PortPicker.Close()
    if PortPicker._window then
        PortPicker._window:SetVisible(false)
    end
    gate:Release()
    if Screen and Screen.ClearFocus then
        Screen.ClearFocus()
    end
end

function PortPicker.Refresh()
    if not PortPicker._content then return end
    PortPicker._content:Clear(true)

    local src = PortPicker._srcId and Entities and Entities.Get(PortPicker._srcId) or nil
    local dst = PortPicker._dstId and Entities and Entities.Get(PortPicker._dstId) or nil
    if not src or not src:IsValid() or not dst or not dst:IsValid() then
        PortPicker._content:Label({ text = "Entities no longer valid." })
        return
    end

    local srcPorts = IO.GetPorts(src) or { outputs = {} }
    local dstPorts = IO.GetPorts(dst) or { inputs = {} }
    local outs = srcPorts.outputs or {}
    local ins = dstPorts.inputs or {}

    if not PortPicker._selectedOut and #outs > 0 then
        PortPicker._selectedOut = outs[1].name
    end

    local cols = PortPicker._content:Row({
        style = { width = "100%", height = 220, gap = 10, padding = 4 },
    })

    -- Left column: Source Outputs
    local leftCol = cols:Column({
        style = { width = "48%", height = "100%", gap = 4, padding = 6, background = UI.Theme.surface },
    })
    leftCol:Label({ text = "Source: " .. src:GetName(), style = { fontSize = 13, color = UI.Theme.accent } })
    for _, op in ipairs(outs) do
        local isSel = PortPicker._selectedOut == op.name
        local btn = leftCol:Button({
            text = (isSel and "> " or "  ") .. op.name .. " (" .. op.type .. ")",
            style = { width = "100%", height = 28, fontSize = 13 },
        })
        btn:On("Click", function()
            PortPicker._selectedOut = op.name
            PortPicker.Refresh()
        end)
    end

    -- Right column: Target Inputs (click toggles wire with selected output)
    local rightCol = cols:Column({
        style = { width = "48%", height = "100%", gap = 4, padding = 6, background = UI.Theme.surface },
    })
    rightCol:Label({ text = "Target: " .. dst:GetName(), style = { fontSize = 13, color = UI.Theme.accent } })
    for _, ip in ipairs(ins) do
        local wiredId = PortPicker._selectedOut and findWireBetween(src:GetId(), PortPicker._selectedOut, dst:GetId(), ip.name) or nil
        local label = (wiredId and "[WIRED] " or "[  +  ] ") .. ip.name .. " (" .. ip.type .. ")"
        local btn = rightCol:Button({
            text = label,
            style = { width = "100%", height = 28, fontSize = 13 },
        })
        btn:On("Click", function()
            if not PortPicker._selectedOut then return end
            if wiredId then
                local ok, err = IO.DisconnectWire(wiredId, PortPicker._actorId)
                PortPicker._statusLabel:SetText(ok and ("Disconnected " .. PortPicker._selectedOut .. " -> " .. ip.name) or tostring(err))
            else
                local id, err = IO.Connect(src, PortPicker._selectedOut, dst, ip.name, PortPicker._actorId)
                if id then
                    PortPicker._statusLabel:SetText("Connected " .. PortPicker._selectedOut .. " -> " .. ip.name)
                    local net = IO.GetConnectedNetwork(src, PortPicker._actorId)
                    if net and net.entities then IO.WireOverlay.Show(net.entities) end
                else
                    PortPicker._statusLabel:SetText("Error: " .. tostring(err))
                end
            end
            PortPicker.Refresh()
        end)
    end
end

function PortPicker.Open(srcEnt, dstEnt, actorId)
    if not srcEnt or not dstEnt then return end

    PortPicker._srcId = srcEnt:GetId()
    PortPicker._dstId = dstEnt:GetId()
    PortPicker._actorId = actorId or "player:Player01"
    PortPicker._selectedOut = nil

    if not PortPicker._window then
        local sw = (Screen and Screen.GetWidth and Screen.GetWidth()) or 1280
        local sh = (Screen and Screen.GetHeight and Screen.GetHeight()) or 720
        local w, h = 480, 320
        local win = UI.Window({
            title = "IO Port Picker",
            draggable = true,
            resizable = true,
            closeable = true,
            style = {
                position = "absolute",
                left = math.floor((sw - w) / 2),
                top = math.floor((sh - h) / 2),
                width = w,
                height = h,
                minWidth = 380,
                minHeight = 260,
                direction = "column",
                gap = 6,
                padding = 8,
            },
        })
        win:On("Closed", function()
            gate:Release()
            if Screen and Screen.ClearFocus then
                Screen.ClearFocus()
            end
        end)

        PortPicker._content = win:Column({
            style = { width = "100%", flexGrow = 1, minHeight = 120, gap = 4 },
        })

        local footer = win:Row({
            style = { width = "100%", height = 30, gap = 8 },
        })
        PortPicker._statusLabel = footer:Label({
            text = "Select an output, then click a target input to toggle connection.",
            style = { fontSize = 12, color = UI.Theme.muted },
        })

        PortPicker._window = win
        if Screen and Screen.AddRoot then
            Screen.AddRoot(win)
        end
    end

    PortPicker.Refresh()
    PortPicker._window:SetVisible(true)
    gate:Acquire()
end

return PortPicker
