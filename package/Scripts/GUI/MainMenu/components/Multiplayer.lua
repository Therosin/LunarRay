local Theme = require("GUI.Components.Theme")

local function parseHostPort(raw)
    local text = tostring(raw or ""):match("^%s*(.-)%s*$")
    if text == "" then return "127.0.0.1", 27015 end
    local h, p = text:match("^([^:]+):(%d+)$")
    if h and p then
        return h, math.max(1, math.min(65535, tonumber(p) or 27015))
    end
    return text, 27015
end

return function(root, inputText)
    root:Label({
        text = "Multiplayer",
        align = "center",
        style = { width = "100%", height = 18, fontSize = 12, color = Theme.Colors.muted },
    })

    local serverRow = root:Row({ style = { width = "100%", height = 30, gap = 8 } })
    serverRow:Label({
        text = "Server:",
        style = { width = 58, height = 26, fontSize = 13, color = Theme.Colors.text },
    })
    local address = serverRow:Input({
        text = "127.0.0.1:27015",
        placeholder = "127.0.0.1:27015",
        style = { flexGrow = 1, height = 28 },
    })

    local nameRow = root:Row({ style = { width = "100%", height = 30, gap = 8 } })
    nameRow:Label({
        text = "Name:",
        style = { width = 58, height = 26, fontSize = 13, color = Theme.Colors.text },
    })
    local player = nameRow:Input({
        text = "Player",
        placeholder = "Player",
        style = { flexGrow = 1, height = 28 },
    })

    local joinBtn = root:Button({
        text = "Join Server",
        style = { width = "100%", height = 34, borderColor = Theme.Colors.accent },
    })
    joinBtn:On("Click", function()
        local host, port = parseHostPort(address and address.text)
        local pname = inputText(player, "Player")
        if Game and Game.ConnectServer then
            Game.ConnectServer({ host = host, port = port, player_name = pname })
        end
    end)

end
