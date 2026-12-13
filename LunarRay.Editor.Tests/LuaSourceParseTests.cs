using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class LuaSourceParseTests
{
    [TestMethod]
    [DataRow("Core/WorldEditor/init.lua")]
    [DataRow("Core/WorldEditor/Selection.lua")]
    [DataRow("Core/WorldEditor/Tools.lua")]
    [DataRow("GUI/WorldEditor.lua")]
    [DataRow("Core/Build/init.lua")]
    [DataRow("Core/Build/GridBuilder.lua")]
    [DataRow("Core/Build/Catalog.lua")]
    [DataRow("Core/BuildSystem.lua")]
    [DataRow("Core/InventorySystem.lua")]
    [DataRow("Core/HotbarSystem.lua")]
    [DataRow("GUI/Inventory.lua")]
    [DataRow("GUI/BuildCatalog.lua")]
    [DataRow("GUI/Hotbar.lua")]
    [DataRow("GUI/Console/init.lua")]
    [DataRow("GUI/SettingsMenu.lua")]
    [DataRow("GUI/PauseMenu.lua")]
    [DataRow("GUI/DeviceEditor/CodeTerminal.lua")]
    [DataRow("lib/LunarUI.lua")]
    [DataRow("Core/Devices/init.lua")]
    [DataRow("Core/Player.lua")]
    [DataRow("GUI/MainMenu.lua")]
    [DataRow("init.lua")]
    [DataRow("main.lua")]
    public void ModifiedLuaSourcesParse(string relativePath)
    {
        string source = TestLua.ReadScript(relativePath);
        var script = new Script();
        script.LoadString(source);
    }
}
