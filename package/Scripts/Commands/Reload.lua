-- Commands/Reload.lua
local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local ReloadCommand = Command {
    name = "reload",
    summary = "Hot-reload a Lua script or script folder from the scripts VFS",
    usage = "reload [path_or_folder]",
    cheat = true,
    help = "Usage: reload [path_or_folder]\nDefaults to 'Commands'.\nExamples:\n  reload                  (reloads all scripts in Scripts/Commands)\n  reload Commands/Tp.lua  (hot-reloads a single command script)",
    run = function(ctx, args)
        local target = tostring(args:getArg(1) or "Commands")
        if target:lower():sub(-4) == ".lua" then
            Script.ReloadScript(target)
            ctx:Print("Reloaded script: " .. target)
        else
            local res = Script.LoadScriptFolder(target, true)
            ctx:Print("Reloaded folder '" .. target .. "': " .. tostring(res.count or 0) .. " script(s).")
            if res.errors and #res.errors > 0 then
                for i = 1, #res.errors do
                    local e = res.errors[i]
                    ctx:Error("  " .. tostring(e.path) .. ": " .. tostring(e.error))
                end
            end
        end
    end,
}

CommandManager.Register(ReloadCommand)
