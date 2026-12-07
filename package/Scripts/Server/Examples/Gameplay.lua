-- Optional server-side game systems. Load with require("Server.Examples.Gameplay").
-- These schemas belong to this example package; the engine imposes none of them.
local M = {}
local applyingDamage = {}

local function positive(value)
    return type(value) == "number" and value > 0 and value < math.huge
end

function M.Transfer(fromActor, toActor, item, amount)
    if not positive(amount) then return false end
    local event = { fromActor=fromActor, toActor=toActor, item=item, amount=amount }
    if not Server.Dispatch("game.before_transfer", event, true) then return false end
    local ok = PlayerData.Transfer(fromActor, toActor, "inventory", item, amount)
    if ok then Server.Dispatch("game.transferred", event) end
    return ok
end

function M.Damage(actorId, amount, source)
    actorId = PlayerData.NormalizeActorId(actorId)
    if not positive(amount) or applyingDamage[actorId] then return false end
    applyingDamage[actorId] = true
    local ok, result = pcall(function()
        local event = { actorId=actorId, amount=amount, source=source }
        if not Server.Dispatch("game.before_damage", event, true) or not positive(event.amount) then return false end
        local stats = PlayerData.Get(actorId, "stats") or { health=100 }
        if type(stats.health) ~= "number" or stats.health <= 0 then return false end
        stats.health = math.max(0, stats.health - event.amount)
        if not PlayerData.Set(actorId, "stats", stats) then return false end
        event.health = stats.health
        Server.Dispatch("game.damaged", event)
        if stats.health == 0 then Server.Dispatch("game.died", event) end
        return true
    end)
    applyingDamage[actorId] = nil
    if not ok then error(result) end
    return result
end

function M.SetQuestPhase(actorId, questId, phase)
    local quests = PlayerData.Get(actorId, "quests") or {}
    quests[questId] = phase
    local ok = PlayerData.Set(actorId, "quests", quests)
    if ok then Server.Dispatch("game.quest_changed", {actorId=actorId, questId=questId, phase=phase}) end
    return ok
end

return M
