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
    [DataRow("main.lua")]
    public void ModifiedLuaSourcesParse(string relativePath)
    {
        string source = TestLua.ReadScript(relativePath);
        var script = new Script();
        script.LoadString(source);
    }
}
