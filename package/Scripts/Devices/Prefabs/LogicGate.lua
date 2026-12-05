-- Devices/Prefabs/LogicGate.lua
-- Shared flyweight script for logic_and, logic_or, logic_not, and logic_xor.

local function evaluate(ent)
    local kind = ent:GetPrefabId()
    if kind == "logic_not" then
        return not (ent:GetInput("in") == true)
    end

    local vals = ent:GetInputValues("in")
    local count = #vals
    if kind == "logic_and" then
        if count == 0 then return false end
        for i = 1, count do
            if vals[i] ~= true then return false end
        end
        return true
    elseif kind == "logic_or" then
        for i = 1, count do
            if vals[i] == true then return true end
        end
        return false
    elseif kind == "logic_xor" then
        local ones = 0
        for i = 1, count do
            if vals[i] == true then ones = ones + 1 end
        end
        return (ones % 2) == 1
    end
    return false
end

local function syncGate(ctx)
    local out = evaluate(ctx.entity)
    ctx.state.out = out
    ctx.entity:SetOutput("out", out)
    ctx.entity:SetEmissive(out)
end

function on_spawn(ctx)
    syncGate(ctx)
end

function on_input_changed(ctx)
    syncGate(ctx)
end
