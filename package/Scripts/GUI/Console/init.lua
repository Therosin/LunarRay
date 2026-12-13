-- GUI/Console/init.lua
-- Showcase in-game developer/game Console built purely in Lua on top of lib.LunarUI,
-- Screen.*, Tokens.*, Log.OnMessage, Input.*, and Core.Command.Manager.

local UI = require("lib.LunarUI")
local CommandManager = require("Core.Command.Manager")
local ActionBar = require("GUI.Components.ActionBar")

local Console = {
    _initialized = false,
    _window = nil,
    _logBox = nil,
    _input = nil,
    _token = nil,
    _releaseToken = nil,
    _unsubLog = nil,
    _unsubKey = nil,
    _maxLines = 250,
}

local function formatLogLine(level, source, message)
    local tag = (level or "info"):upper()
    if source and source ~= "" and source ~= "LuaState" then
        return "[" .. tag .. "] " .. source .. ": " .. tostring(message or "")
    end
    return "[" .. tag .. "] " .. tostring(message or "")
end

local function releaseConsoleLease()
    if Console._releaseToken then
        local rel = Console._releaseToken
        Console._releaseToken = nil
        rel()
    end
end

function Console.Append(text)
    if not Console._logBox then return end
    Console._logBox:AddText(tostring(text or ""))
    Console._logBox:ScrollToBottom()
end

function Console.Clear()
    if Console._logBox then
        Console._logBox:ClearText()
    end
end

function Console._MakeContext()
    return {
        source = "console",
        Print = function(_, msg) Console.Append(tostring(msg or "")) end,
        Warn = function(_, msg) Console.Append("[WARN] " .. tostring(msg or "")) end,
        Error = function(_, msg) Console.Append("[ERR] " .. tostring(msg or "")) end,
        Clear = function(_) Console.Clear() end,
    }
end

function Console.Execute(rawLine)
    local line = tostring(rawLine or ""):match("^%s*(.-)%s*$")
    if line == "" then return true end
    Console.Append("> " .. line)
    return CommandManager.Execute(line, Console._MakeContext())
end

function Console.IsOpen()
    return Console._window ~= nil and Console._window.visible == true and not Console._window.destroyed
end

function Console.GetToken()
    return Console._token
end

function Console.Open()
    if not Console._initialized then
        Console.Init()
    end
    if not Console._window then return end

    Console._window:SetVisible(true)
    if Console._token and not Console._releaseToken then
        Console._releaseToken = Console._token:Acquire({ owner = "Console", reason = "open" })
    end
    if Console._logBox then
        Console._logBox:ScrollToBottom()
    end
    if Console._input and Screen and Screen.Focus then
        Screen.Focus(Console._input)
    end
end

function Console.Close()
    if not Console._window then
        -- Never leave the cursor/suppress lease behind if the window was torn down first.
        releaseConsoleLease()
        return
    end
    Console._window:SetVisible(false)
    releaseConsoleLease()
    if Screen and Screen.ClearFocus then
        Screen.ClearFocus()
    end
end

function Console.Toggle()
    if Console.IsOpen() then
        Console.Close()
    else
        Console.Open()
    end
end

--- Builds and registers the Console LunarUI window, binds its LeaseToken to Screen.Cursor,
--- and binds `toggle_console` (` / ~).
--- @param opts? table { visible?, bindKey?, maxLines?, width?, height? }
function Console.Init(opts)
    opts = opts or {}
    if Console._initialized and Console._window and not Console._window.destroyed then
        return Console
    end

    Console._maxLines = opts.maxLines or 250
    local screenW = (Screen and Screen.GetWidth and Screen.GetWidth()) or 1280
    local screenH = (Screen and Screen.GetHeight and Screen.GetHeight()) or 720
    local winW = math.min(opts.width or 680, math.max(360, screenW - 40))
    local winH = math.min(opts.height or 360, math.max(220, screenH - 80))

    -- Generic lease token: bound to Screen.Cursor so opening the Console keeps the cursor
    -- unlocked across titlebar drags, button clicks, and scrolling without fighting Alt or other
    -- windows, and to Input.Suppress so gameplay handlers stop even when the log pane has focus.
    if Tokens and Tokens.Create then
        Console._token = Tokens.Create("console", { description = "Developer console interaction" })
        if Screen and Screen.Cursor and Screen.Cursor.BindToken then
            Screen.Cursor.BindToken(Console._token)
        end
        if Input and Input.Suppress and Input.Suppress.BindToken then
            Input.Suppress.BindToken(Console._token)
        end
    end

    local win = UI.Window({
        name = "lunar_console",
        title = "LunarRay Console  [` to toggle | Esc to close]",
        visible = opts.visible == true,
        style = {
            left = math.floor((screenW - winW) * 0.5),
            top = math.max(20, screenH - winH - 48),
            width = winW,
            height = winH,
            minWidth = 340,
            minHeight = 200,
            gap = 6,
            zIndex = 100,
        },
        events = {
            Closed = function()
                releaseConsoleLease()
                if Screen and Screen.ClearFocus then
                    Screen.ClearFocus()
                end
            end,
        },
    })

    -- Reusable quick-action bar (GUI/Components/ActionBar.lua)
    win:Add(ActionBar.Create({
        name = "console_toolbar",
        items = {
            { text = "Help", onClick = function() Console.Execute("help") end },
            { text = "Pos", onClick = function() Console.Execute("pos") end },
            { text = "Dist", onClick = function() Console.Execute("dist") end },
            { text = "Reload Cmds", minWidth = 96, onClick = function() Console.Execute("reload Commands") end },
            { text = "Clear", onClick = function() Console.Clear() end },
        },
    }))

    local logBox = win:TextBox({
        name = "console_log",
        text = "LunarRay Console ready. Type 'help' to list commands.",
        wordWrap = true,
        maxLines = Console._maxLines,
        style = {
            flexGrow = 1,
            minHeight = 80,
            fontSize = 14,
            padding = { x = 8, y = 6 },
        },
    })

    local inputRow = win:Row({
        name = "console_input_row",
        style = {
            height = 30,
            gap = 6,
            alignItems = "stretch",
        },
    })

    local cmdInput = inputRow:Input({
        name = "console_input",
        placeholder = "Enter command (help, pos, tp 0 120 0, fly, dist 16, lua 2+2)...",
        historyEnabled = true,
        historyLimit = 50,
        style = {
            flexGrow = 1,
            height = 30,
            fontSize = 15,
        },
        events = {
            Submit = function(self, e)
                local text = e.value or ""
                self:SetText("", true)
                Console.Execute(text)
            end,
            -- Escape is the local close path; the action system owns the toggle.
            KeyDown = function(_, e)
                if e.key == "Escape" then
                    Console.Close()
                end
            end,
        },
    })

    inputRow:Button({
        name = "console_run",
        text = "Run",
        style = {
            width = 64,
            height = 30,
            fontSize = 15,
        },
        events = {
            Click = function()
                cmdInput:Submit()
                if Screen and Screen.Focus then
                    Screen.Focus(cmdInput)
                end
            end,
        },
    })

    Console._window = win
    Console._logBox = logBox
    Console._input = cmdInput
    Console._initialized = true

    if opts.visible == true and Console._token and not Console._releaseToken then
        Console._releaseToken = Console._token:Acquire({ owner = "Console", reason = "open" })
    end

    if Screen and Screen.AddRoot then
        Screen.AddRoot(win)
    end

    if Log and Log.OnMessage then
        Console._unsubLog = Log.OnMessage(function(level, source, message)
            Console.Append(formatLogLine(level, source, message))
        end)
    end

    if opts.bindKey ~= false and Input and Input.RegisterPressAction then
        Console._unsubKey = Input.RegisterPressAction("toggle_console", function()
            -- Closing must work even though the focused command field suppresses gameplay
            -- actions; opening is still refused while any other text field holds that gate,
            -- so typing '`' in a code terminal cannot open the console over it.
            if Console.IsOpen() then
                Console.Close()
                return true
            end
            if Input.Suppress and Input.Suppress.IsActive and Input.Suppress.IsActive() then return false end
            Console.Open()
            return true
        end, 100, { suppressible = false })
    end

    return Console
end

function Console.Destroy()
    releaseConsoleLease()
    if Console._unsubLog then Console._unsubLog(); Console._unsubLog = nil end
    if Console._unsubKey then Console._unsubKey(); Console._unsubKey = nil end
    if Console._window then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(Console._window) end
        Console._window:Destroy()
        Console._window = nil
    end
    Console._logBox = nil
    Console._input = nil
    Console._initialized = false
end

return Console
