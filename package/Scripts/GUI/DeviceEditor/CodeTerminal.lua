-- GUI/DeviceEditor/CodeTerminal.lua
-- Space Engineers-inspired Programmable Block code editor window built in Lua with LunarUI.TextArea.
-- Acquires its own Tokens lease bound to Screen.Cursor and Input.Suppress.

local UI = require("lib.LunarUI")
local ActionBar = require("GUI.Components.ActionBar")

local CodeTerminal = {
    _window = nil,
    _headerLabel = nil,
    _portsLabel = nil,
    _editor = nil,
    _logBox = nil,
    _token = nil,
    _release = nil,
    _entityId = nil,
    _vmId = nil,
}

local function releaseLease()
    if CodeTerminal._release then
        local rel = CodeTerminal._release
        CodeTerminal._release = nil
        rel()
    end
end

local function ensureToken()
    if not CodeTerminal._token and Tokens and Tokens.Create then
        CodeTerminal._token = Tokens.Create("code_terminal", { description = "Programmable Block Code Terminal" })
        if Screen and Screen.Cursor and Screen.Cursor.BindToken then
            Screen.Cursor.BindToken(CodeTerminal._token)
        end
        if Input and Input.Suppress and Input.Suppress.BindToken then
            Input.Suppress.BindToken(CodeTerminal._token)
        end
    end
end

local function getActiveVm()
    if not CodeTerminal._vmId or not Sandbox then return nil end
    return Sandbox.Get(CodeTerminal._vmId)
end

local function formatPortsSummary(ent)
    if not ent or not ent:IsValid() or not IO or not IO.GetPorts then
        return "Ports: <unavailable>"
    end
    local p = IO.GetPorts(ent) or {}
    local ins, outs = {}, {}
    for _, ip in ipairs(p.inputs or {}) do
        table.insert(ins, ip.name .. "=" .. tostring(ip.value))
    end
    for _, op in ipairs(p.outputs or {}) do
        table.insert(outs, op.name .. "=" .. tostring(op.value))
    end
    return "IN[" .. table.concat(ins, ", ") .. "]  OUT[" .. table.concat(outs, ", ") .. "]"
end

function CodeTerminal.RefreshState()
    local ent = CodeTerminal._entityId and Entities and Entities.Get(CodeTerminal._entityId) or nil
    local vm = getActiveVm()
    if CodeTerminal._headerLabel then
        local status = vm and vm:GetStatus() or "missing"
        local err = vm and vm:GetLastError() or nil
        local label = string.format("%s (%s)  |  Status: %s",
            ent and ent:GetName() or "?",
            tostring(CodeTerminal._entityId or "?"),
            status:upper())
        if err and err ~= "" then
            label = label .. " — " .. err
        end
        CodeTerminal._headerLabel:SetText(label)
    end
    if CodeTerminal._portsLabel then
        CodeTerminal._portsLabel:SetText(formatPortsSummary(ent))
    end
    if CodeTerminal._logBox and vm then
        local logs = vm:GetLogs() or {}
        CodeTerminal._logBox:SetText(table.concat(logs, "\n"))
        CodeTerminal._logBox:ScrollToBottom()
    end
end

function CodeTerminal.Close()
    if CodeTerminal._window then
        CodeTerminal._window:SetVisible(false)
    end
    releaseLease()
    if Screen and Screen.ClearFocus then
        Screen.ClearFocus()
    end
end

function CodeTerminal.Open(entity)
    if not entity or not entity:IsValid() then return end
    ensureToken()

    local state = entity:GetState()
    local vmId = state and state.vmId or ("pb_" .. entity:GetId())
    CodeTerminal._entityId = entity:GetId()
    CodeTerminal._vmId = vmId

    if not CodeTerminal._window then
        local sw = (Screen and Screen.GetWidth and Screen.GetWidth()) or 1280
        local sh = (Screen and Screen.GetHeight and Screen.GetHeight()) or 720
        local w, h = 680, 500
        local win = UI.Window({
            title = "Programmable Block Terminal",
            draggable = true,
            resizable = true,
            closeable = true,
            style = {
                position = "absolute",
                left = math.floor((sw - w) / 2),
                top = math.floor((sh - h) / 2),
                width = w,
                height = h,
                minWidth = 520,
                minHeight = 380,
                direction = "column",
                gap = 6,
                padding = 8,
            },
        })
        win:On("Closed", function()
            releaseLease()
            if Screen and Screen.ClearFocus then
                Screen.ClearFocus()
            end
        end)

        CodeTerminal._headerLabel = win:Label({
            text = "",
            style = { fontSize = 13, color = UI.Theme.accent },
        })

        CodeTerminal._portsLabel = win:Label({
            text = "",
            style = { fontSize = 12, color = UI.Theme.muted },
        })

        CodeTerminal._editor = win:TextArea({
            text = "",
            showLineNumbers = true,
            style = { width = "100%", height = 240, fontSize = 13 },
        })

        local bar = ActionBar.Create({
            name = "code_terminal_toolbar",
            items = {
                {
                    text = "Save & Compile",
                    onClick = function()
                        local vm = getActiveVm()
                        if vm and CodeTerminal._editor then
                            vm:Load(CodeTerminal._editor:GetText())
                            CodeTerminal.RefreshState()
                        end
                    end,
                },
                {
                    text = "Run main()",
                    onClick = function()
                        local vm = getActiveVm()
                        if vm then
                            vm:Call("main")
                            CodeTerminal.RefreshState()
                        end
                    end,
                },
                {
                    text = "Refresh",
                    onClick = function()
                        CodeTerminal.RefreshState()
                    end,
                },
                {
                    text = "Clear Log",
                    onClick = function()
                        local vm = getActiveVm()
                        if vm then
                            vm:ClearLogs()
                            CodeTerminal.RefreshState()
                        end
                    end,
                },
                {
                    text = "Reset Mem",
                    onClick = function()
                        local vm = getActiveVm()
                        if vm then
                            vm:ClearMemory()
                            CodeTerminal.RefreshState()
                        end
                    end,
                },
                {
                    text = "Close",
                    onClick = function()
                        CodeTerminal.Close()
                    end,
                },
            },
        })
        win:Add(bar)

        CodeTerminal._logBox = win:TextBox({
            text = "",
            maxLines = 200,
            style = { width = "100%", height = 115, fontSize = 12 },
        })

        CodeTerminal._window = win
        if Screen and Screen.AddRoot then
            Screen.AddRoot(win)
        end
    end

    local vm = getActiveVm()
    if CodeTerminal._editor and vm then
        CodeTerminal._editor:SetText(vm:GetSource() or "", true)
    end
    CodeTerminal.RefreshState()
    CodeTerminal._window:SetVisible(true)

    if CodeTerminal._token and not CodeTerminal._release then
        CodeTerminal._release = CodeTerminal._token:Acquire({ owner = "CodeTerminal", reason = "open" })
    end
    if CodeTerminal._editor and Screen and Screen.Focus then
        Screen.Focus(CodeTerminal._editor)
    end
end

return CodeTerminal
