using MoonSharp.Interpreter;
using LunarRay.Assets;
using LunarRay.Core.World;
using LunarRay.Exceptions;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class LuaRuntimeTests
{
    private readonly List<string> _tempRoots = new();

    [TestInitialize]
    public void Setup()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.ClearMountedVFS();
        AssetLoader.SetVFS("assets");
    }

    [TestCleanup]
    public void Cleanup()
    {
        LuaFSBinder.ClearMountedVFS();
        AssetLoader.SetVFS("assets");
        foreach (var root in _tempRoots)
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    public void ExecuteAndCallFunction_InNamespace_Works()
    {
        using var lua = new LuaState();
        lua.Execute("function add(a,b) return a+b end", "math");

        int result = lua.CallFunction<int>("add", "math", 20, 22);

        Assert.AreEqual(42, result);
    }

    [TestMethod]
    public void Namespaces_AreIsolated()
    {
        using var lua = new LuaState();
        lua.Execute("value = 10", "alpha");
        lua.Execute("value = 30", "beta");

        int alpha = lua.GetNamespace("alpha").GetValueOrDefault("value", -1);
        int beta = lua.GetNamespace("beta").GetValueOrDefault("value", -1);

        Assert.AreEqual(10, alpha);
        Assert.AreEqual(30, beta);
    }

    [TestMethod]
    public void SharedContext_IsVisibleAcrossNamespaces()
    {
        using var lua = new LuaState();
        lua.Execute("context.answer = 42", "writer");

        int answer = lua.Execute<int>("return context.answer", "reader");

        Assert.AreEqual(42, answer);
    }

    [TestMethod]
    public void RegisterFunction_DottedName_IsCallableFromLua()
    {
        using var lua = new LuaState();
        lua.RegisterFunction("Game.Math.Mul", new Func<int, int, int>((a, b) => a * b));

        int result = lua.Execute<int>("return Game.Math.Mul(6, 7)");

        Assert.AreEqual(42, result);
    }

    [TestMethod]
    public void CallMethod_PassesSelfTable()
    {
        using var lua = new LuaState();
        lua.Execute(@"
            Player = { hp = 5 }
            function Player:heal(v)
                self.hp = self.hp + v
                return self.hp
            end
        ");

        int hp = lua.CallMethod<int>("Player.heal", "global", 7);

        Assert.AreEqual(12, hp);
        Assert.AreEqual(12, lua.Execute<int>("return Player.hp"));
    }

    [TestMethod]
    public void MissingFunction_ThrowsTypedException()
    {
        using var lua = new LuaState();

        Assert.Throws<LuaFunctionNotFoundException>(() => lua.CallFunction("does_not_exist"));
    }

    [TestMethod]
    public void Execute_SyntaxError_ThrowsTypedException()
    {
        using var lua = new LuaState();

        Assert.Throws<LuaScriptSyntaxErrorException>(() => lua.Execute("function bad("));
    }

    [TestMethod]
    public void LoadFile_MissingFile_ThrowsTypedException()
    {
        using var lua = new LuaState();
        string missing = Path.Combine(CreateTempRoot(), "missing.lua");

        Assert.Throws<LuaScriptErrorException>(() => lua.LoadFile(missing));
    }

    [TestMethod]
    public void LuaScriptContainer_SupportsNestedValuesAndFunctionCalls()
    {
        var vm = new Script();
        var shared = new Table(vm);
        var container = LuaScriptContainer.FromString(@"
            util = {}
            function util.double(x) return x * 2 end
        ", vm, shared, moduleName: "TestModule");

        container.SetValue("util.value", 21);
        int doubled = container.CallFunction<int>("util.double", container.GetValue<int>("util.value"));

        Assert.AreEqual(42, doubled);
    }

    [TestMethod]
    public void AssetLoaderBinder_ExposesAssetsApiToLua()
    {
        string root = CreateTempRoot();
        File.WriteAllText(Path.Combine(root, "hello.txt"), "lunar");
        File.WriteAllText(Path.Combine(root, "data.json"), "{ \"n\": 7, \"label\": \"ok\" }");

        LuaFSBinder.MountVFS(new VirtualFileSystem("assets_test", root));
        AssetLoader.SetVFS("assets_test");

        using var lua = new LuaState();
        Assert.IsTrue(AssetLoader.BindLua(lua));

        string text = lua.Execute<string>("return Assets.ReadAllText('hello.txt')");
        int n = lua.Execute<int>("local d = Assets.LoadJson('data.json'); return d.n");
        string label = lua.Execute<string>("local d = Assets.LoadJson('data.json'); return d.label");

        Assert.AreEqual("lunar", text);
        Assert.AreEqual(7, n);
        Assert.AreEqual("ok", label);
    }

    [TestMethod]
    public void BiomeLuaBinder_UsesConfiguredProvider()
    {
        using var lua = new LuaState();
        BiomeLuaBinder.SetProvider(new FixedBiomeProvider("Islands"));
        Assert.IsTrue(BiomeLuaBinder.BindLua(lua));

        string biome = lua.Execute<string>("return World.Biomes.GetAt(123.4, -9.1)");

        Assert.AreEqual("Islands", biome);
    }

    private string CreateTempRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "LunarRayTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        _tempRoots.Add(root);
        return root;
    }

    private sealed class FixedBiomeProvider : IBiomeProvider
    {
        private readonly string _biome;

        public FixedBiomeProvider(string biome)
        {
            _biome = biome;
        }

        public string GetBiomeAt(float worldX, float worldZ) => _biome;
    }
}
