-- Core/Devices/init.lua
-- Optional bundled game-side devices & StarMade/Space Engineers wiring pack.
-- Game authors opt in by calling require("Core.Devices").Init() inside Scripts/main.lua,
-- or omit it completely to build their own device/wiring UX on top of LunarRay's C# primitives.

local WiringTool = require("Core.Devices.WiringTool")

local Devices = {
    _initialized = false,
    _unsubs = {},
    _rangeObserver = nil,
    WiringTool = WiringTool,
}

function Devices.Init(opts)
    if Devices._initialized then
        return Devices
    end
    Devices._initialized = true

    opts = opts or {}
    local actorId = opts.actorId or "player:Player01"
    local reach = opts.reach or 12.0
    local autoHideRange = opts.autoHideRange or 40.0

    WiringTool._defaultReach = reach
    WiringTool._autoHideRange = autoHideRange

    local function gameplayAvailable()
        return not (Screen and Screen.IsCursorUnlocked and Screen.IsCursorUnlocked())
    end

    if Input and Input.RegisterPressAction then
        table.insert(Devices._unsubs, Input.RegisterPressAction("interact", function()
            if not gameplayAvailable() then return false end
            local ok = WiringTool.InteractAtCrosshair(actorId, reach)
            return ok == true
        end))
        table.insert(Devices._unsubs, Input.RegisterPressAction("wire_toggle", function()
            if not gameplayAvailable() then return false end
            local ok = WiringTool.ToggleNetworkAtCrosshair(actorId, reach)
            return ok == true
        end))
        table.insert(Devices._unsubs, Input.RegisterPressAction("wire_select", function()
            if not gameplayAvailable() then return false end
            local ok = WiringTool.SelectSourceAtCrosshair(actorId, reach)
            return ok == true
        end))
        table.insert(Devices._unsubs, Input.RegisterPressAction("wire_connect", function()
            if not gameplayAvailable() then return false end
            local ok = WiringTool.ConnectTargetAtCrosshair(actorId, reach)
            return ok == true
        end))
    end

    -- Contextual range auto-hide watcher (5 Hz via ConditionObserver)
    if Conditions and Conditions.Create then
        local obs = Conditions.Create(200)
        Devices._rangeObserver = obs
        obs:Observe("wire_overlay_out_of_range", function()
            if not Player or not IO or not IO.WireOverlay or not IO.WireOverlay.IsVisible() then
                return false
            end
            return WiringTool.CheckAutoHide(Player.x, Player.y, Player.z, autoHideRange)
        end)
    end

    return Devices
end

function Devices.Shutdown()
    for _, unsub in ipairs(Devices._unsubs) do
        if type(unsub) == "function" then
            pcall(unsub)
        end
    end
    Devices._unsubs = {}
    if Devices._rangeObserver and Devices._rangeObserver.Dispose then
        pcall(function() Devices._rangeObserver:Dispose() end)
    end
    Devices._rangeObserver = nil
    WiringTool.ClearSelection()
    if IO and IO.WireOverlay then
        IO.WireOverlay.Clear()
    end
    Devices._initialized = false
end

return Devices
