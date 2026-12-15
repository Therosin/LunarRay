local DeviceEditor = {
    CodeTerminal = require("GUI.DeviceEditor.components.CodeTerminal"),
    PortPicker = require("GUI.DeviceEditor.components.PortPicker"),
}

function DeviceEditor.Destroy()
    for _, editor in ipairs({ DeviceEditor.CodeTerminal, DeviceEditor.PortPicker }) do
        editor.Close()
        if editor._window then
            Screen.RemoveRoot(editor._window)
            editor._window:Destroy()
            editor._window = nil
        end
    end
end

return DeviceEditor
