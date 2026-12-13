-- GUI/DeviceEditor/CodeTerminal.lua
-- Space Engineers-inspired Programmable Block code editor window built in Lua with LunarUI.TextArea.
-- Acquires its own Tokens lease bound to Screen.Cursor and Input.Suppress.

local UI = require("lib.LunarUI")
local Inspect = require("lib.Inspect")
local ActionBar = require("GUI.Components.ActionBar")

local CodeTerminal = {
    _window = nil,
    _headerLabel = nil,
    _portsLabel = nil,
    _editor = nil,
    _logBox = nil,
    _memHeader = nil,
    _memKeysScroll = nil,
    _memValHeader = nil,
    _memValueBox = nil,
    _selectedMemKey = nil,
    _token = nil,
    _release = nil,
    _entityId = nil,
    _vmId = nil,
    _dismissArmed = false,
}

local TERMINAL_TITLE = "Programmable Block Terminal"

local function discardHint()
    local chord = Input and Input.GetBinding and Input.GetBinding("ui_dismiss")
    return TERMINAL_TITLE .. " — unsaved changes (press " .. tostring(chord or "Esc") .. " again to discard)"
end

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

local function normalizeNewlines(text)
    return (tostring(text or ""):gsub("\r\n", "\n"):gsub("\r", "\n"))
end

local function hasUnsavedChanges()
    local editor = CodeTerminal._editor
    if not editor then return false end
    local vm = getActiveVm()
    -- TextArea stores LF; VM sources may still use CRLF and are not edits.
    return normalizeNewlines(editor:GetText()) ~= normalizeNewlines(vm and vm:GetSource())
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

local function selectMemoryKey(vm, key)
    CodeTerminal._selectedMemKey = key
    if CodeTerminal._memValHeader then
        CodeTerminal._memValHeader:SetText(key and ("Value: " .. key) or "Value")
    end
    if not CodeTerminal._memValueBox then return end
    if not vm or not key or not vm.GetMemoryValue then
        CodeTerminal._memValueBox:SetText("")
        return
    end
    local val = vm:GetMemoryValue(key)
    local text = (val == nil) and "nil" or (type(val) == "table" and Inspect(val) or tostring(val))
    CodeTerminal._memValueBox:SetText(text)
    CodeTerminal._memValueBox:ScrollToTop()
end

local function refreshMemoryInspector(vm)
    if not CodeTerminal._memKeysScroll then return end
    local keys = (vm and vm.GetMemoryKeys) and (vm:GetMemoryKeys() or {}) or {}

    if CodeTerminal._memHeader then
        CodeTerminal._memHeader:SetText(string.format("Memory (%d)", #keys))
    end

    local hasSelected = false
    if CodeTerminal._selectedMemKey then
        for _, k in ipairs(keys) do
            if k == CodeTerminal._selectedMemKey then
                hasSelected = true
                break
            end
        end
    end
    if not hasSelected then
        CodeTerminal._selectedMemKey = keys[1]
    end

    CodeTerminal._memKeysScroll:Clear(true)
    if #keys == 0 then
        CodeTerminal._memKeysScroll:Label({
            text = "(no memory set)",
            style = { width = "100%", height = 22, fontSize = 11, color = UI.Theme.muted },
        })
        selectMemoryKey(vm, nil)
        return
    end

    for _, key in ipairs(keys) do
        local k = key
        local isSel = (k == CodeTerminal._selectedMemKey)
        local btn = CodeTerminal._memKeysScroll:Button({
            text = k,
            style = {
                width = "100%",
                height = 24,
                fontSize = 12,
                background = isSel and UI.Theme.active or UI.Theme.control,
                borderColor = isSel and UI.Theme.accent or UI.Theme.border,
            },
        })
        btn:On("Click", function()
            CodeTerminal._selectedMemKey = k
            refreshMemoryInspector(getActiveVm())
        end)
    end

    selectMemoryKey(vm, CodeTerminal._selectedMemKey)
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
    refreshMemoryInspector(vm)
end

function CodeTerminal.Close()
    CodeTerminal._dismissArmed = false
    if CodeTerminal._window then
        CodeTerminal._window.title = TERMINAL_TITLE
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
        local w, h = 900, 520
        local win = UI.Window({
            title = TERMINAL_TITLE,
            draggable = true,
            resizable = true,
            closeable = true,
            style = {
                position = "absolute",
                left = math.floor((sw - w) / 2),
                top = math.floor((sh - h) / 2),
                width = w,
                height = h,
                minWidth = 680,
                minHeight = 380,
                direction = "column",
                gap = 6,
                padding = 8,
            },
        })
        win:On("Closing", function(_, e)
            -- A contextual dismiss must not silently discard editor changes. The first
            -- press warns in the title and consumes the intent; a second press discards.
            -- Explicit Close/X (reason='close') keeps its original close semantics.
            if e.reason ~= "dismiss" or not hasUnsavedChanges() then
                CodeTerminal._dismissArmed = false
                return
            end
            if CodeTerminal._dismissArmed then
                CodeTerminal._dismissArmed = false
                return
            end
            CodeTerminal._dismissArmed = true
            win.title = discardHint()
            e:PreventDefault()
        end)
        win:On("Closed", function()
            CodeTerminal._dismissArmed = false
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

        local mainRow = win:Row({
            name = "code_terminal_main",
            style = { width = "100%", flexGrow = 1, minHeight = 260, gap = 8 },
        })

        local leftCol = mainRow:Column({
            name = "code_terminal_left",
            style = { flexGrow = 1, height = "100%", gap = 6 },
        })

        CodeTerminal._editor = leftCol:TextArea({
            text = "",
            showLineNumbers = true,
            style = { width = "100%", flexGrow = 1, minHeight = 140, fontSize = 13 },
        })
        CodeTerminal._editor:On("Change", function()
            CodeTerminal._dismissArmed = false
            if win and not win.destroyed then win.title = TERMINAL_TITLE end
        end)

        local bar = ActionBar.Create({
            name = "code_terminal_toolbar",
            items = {
                {
                    text = "Save & Compile",
                    onClick = function()
                        local vm = getActiveVm()
                        if vm and CodeTerminal._editor then
                            vm:Load(CodeTerminal._editor:GetText())
                            CodeTerminal._dismissArmed = false
                            if CodeTerminal._window then CodeTerminal._window.title = TERMINAL_TITLE end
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
        leftCol:Add(bar)

        CodeTerminal._logBox = leftCol:TextBox({
            text = "",
            maxLines = 200,
            style = { width = "100%", height = 115, fontSize = 12 },
        })

        local memCol = mainRow:Column({
            name = "code_terminal_memory",
            style = {
                width = 250,
                height = "100%",
                gap = 5,
                padding = 6,
                background = UI.Theme.surface,
                borderColor = UI.Theme.border,
                borderWidth = 1,
            },
        })

        CodeTerminal._memHeader = memCol:Label({
            text = "Memory (0)",
            style = { width = "100%", height = 18, fontSize = 12, color = UI.Theme.accent },
        })

        CodeTerminal._memKeysScroll = memCol:ScrollView({
            name = "code_terminal_mem_keys",
            style = {
                width = "100%",
                flexGrow = 1,
                minHeight = 90,
                gap = 3,
                padding = 3,
                background = UI.Theme.input,
            },
        })

        CodeTerminal._memValHeader = memCol:Label({
            text = "Value",
            style = { width = "100%", height = 16, fontSize = 11, color = UI.Theme.muted },
        })

        CodeTerminal._memValueBox = memCol:TextBox({
            name = "code_terminal_mem_value",
            text = "",
            wordWrap = true,
            maxLines = 400,
            style = { width = "100%", flexGrow = 1, minHeight = 110, fontSize = 12 },
        })

        CodeTerminal._window = win
        if Screen and Screen.AddRoot then
            Screen.AddRoot(win)
        end
    end

    CodeTerminal._dismissArmed = false
    CodeTerminal._window.title = TERMINAL_TITLE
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
