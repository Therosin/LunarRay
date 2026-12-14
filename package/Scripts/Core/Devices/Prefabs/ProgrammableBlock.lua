-- Devices/Prefabs/ProgrammableBlock.lua
-- Flyweight programmable computer block backed by an isolated RestrictedLuaInstance (Sandbox.*).

local DEFAULT_PROGRAM = [[
-- Programmable Block (isolated Lua sandbox)
-- Available APIs:
--   io.read(port), io.readAll(port), io.write(port, val), io.ports()
--   io.subscribe(ch), io.unsubscribe(ch), io.publish(ch, payload)
--   memory.get(k), memory.set(k, v), print(...), clock()

function on_input(port, value)
    print("Input " .. tostring(port) .. " = " .. tostring(value))
    if port == "in1" then
        io.write("out1", value)
    end
end

function on_message(channel, payload, sender)
    print("Msg [" .. tostring(channel) .. "] from " .. tostring(sender))
end

function main()
    print("Program ready.")
end
]]

local function syncStatusVisual(ent, vm)
    if not vm or not vm:IsValid() then return end
    local status = vm:GetStatus()
    if status == "error" then
        ent:SetColor(215, 72, 72, 255)
        ent:SetEmissive(true)
    elseif status == "running" or status == "yielded" then
        ent:SetColor(78, 210, 180, 255)
        ent:SetEmissive(true)
    else
        ent:SetColor(66, 96, 134, 255)
        ent:SetEmissive(false)
    end
end

function on_spawn(ctx)
    if not Sandbox then return end
    local vmId = "pb_" .. ctx.entity:GetId()
    local vm = Sandbox.Create({
        id = vmId,
        ownerEntityId = ctx.entity:GetId(),
        instructionsPerSlice = 5000,
        maxInstructions = 25000,
        maxMemoryEntries = 128,
        maxLogLines = 200,
        cooperative = false,
    })
    vm:AttachEntityIO(ctx.entity)
    vm:Load(DEFAULT_PROGRAM)
    ctx.state.vmId = vmId
    syncStatusVisual(ctx.entity, vm)
end

function on_input_changed(ctx)
    if not Sandbox or not ctx.state.vmId then return end
    local vm = Sandbox.Get(ctx.state.vmId)
    if not vm then return end
    if ctx.port == "trigger" and ctx.value == true then
        vm:Call("main")
    end
    syncStatusVisual(ctx.entity, vm)
end

function on_interact(ctx)
    local actor = ctx.actor or "player:Player01"
    if Access and not Access.Can(actor, ctx.entity, "program") then
        print("[ProgrammableBlock] Permission denied (program) for " .. tostring(actor))
        return
    end
    local ok, editors = pcall(require, "GUI.DeviceEditor")
    local terminal = ok and editors.CodeTerminal
    if ok and terminal and terminal.Open then
        terminal.Open(ctx.entity)
    end
end

function on_destroy(ctx)
    if Sandbox and ctx.state.vmId then
        Sandbox.Destroy(ctx.state.vmId)
        ctx.state.vmId = nil
    end
end
