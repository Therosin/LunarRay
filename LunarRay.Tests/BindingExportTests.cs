using System.Reflection;
using System.Text.Json;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Tests;

[TestClass]
public sealed class BindingExportTests
{
    private static void Export(string format, string scope, string path)
    {
        var type = typeof(LuaState).Assembly.GetType("LunarRay.Bindings", throwOnError: true)!;
        var method = type.GetMethod("TryHandleCli", BindingFlags.Public | BindingFlags.Static)!;
        Assert.IsTrue((bool)method.Invoke(null, [new[] { "--lua-bindings", format, "--binding-scope", scope, "--out", path }])!);
        Assert.IsTrue(File.Exists(path), "The exporter did not create the requested file.");
    }

    [TestMethod]
    public void JsonExport_IncludesHostFunctionsAndUserdata_ButNotSandboxFunctions()
    {
        string path = Path.Combine(Path.GetTempPath(), $"lunarray-{Guid.NewGuid():N}.json");
        try
        {
            Export("json", "host", path);
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var groups = json.RootElement.GetProperty("groups").EnumerateArray().ToArray();
            var functions = groups.SelectMany(g => g.GetProperty("functions").EnumerateArray()).ToArray();
            Assert.IsTrue(functions.Any(f => f.GetProperty("name").GetString() == "Entities.Spawn"));
            foreach (string name in new[] { "Server.On", "Server.GetPlayerByPeer", "Server.RegisterCommand", "Net.EditTerrain", "PlayerData.Transfer", "Game.IsRemoteClient", "ServerOnly", "ClientOnly" })
                Assert.IsTrue(functions.Any(f => f.GetProperty("name").GetString() == name), $"Missing exported binding {name}");
            Assert.IsFalse(functions.Any(f => f.GetProperty("name").GetString() == "io.read"));
            Assert.IsTrue(groups.SelectMany(g => g.GetProperty("types").EnumerateArray())
                .Any(t => t.GetProperty("name").GetString() == "EntityLuaHandle"
                    && t.GetProperty("members").EnumerateArray().Any(m => m.GetProperty("name").GetString() == "GetPosition"
                        && m.GetProperty("type").GetString() == "number, number, number")));
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public void LuaLsExport_IsParseableAndKeepsSandboxScopeSeparate()
    {
        string path = Path.Combine(Path.GetTempPath(), $"lunarray-{Guid.NewGuid():N}.lua");
        try
        {
            Export("luals", "sandbox", path);
            string text = File.ReadAllText(path);
            StringAssert.Contains(text, "function io.read(port) end");
            Assert.IsFalse(text.Contains("function Entities.Spawn", StringComparison.Ordinal));
            _ = new Script().LoadString(text);
        }
        finally { File.Delete(path); }
    }
}
