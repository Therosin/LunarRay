using LunarRay.FileSystem;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class LuaExpandStringTests
{
    [TestInitialize]
    public void Setup()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestLua.ScriptsRoot));
    }

    [TestMethod]
    public void NativeExpandStringMatchesLuaPlaceholderSemantics()
    {
        using var lua = new LuaState();
        lua.Global.DoString("""
            -- $name and ${name}
            assert(ExpandString("Hello $name", { name = "World" }) == "Hello World")
            assert(ExpandString("Hello ${name}!", { name = "World" }) == "Hello World!")
            assert(ExpandString("${a}${b}${c}", { a = "A", b = "B", c = "C" }) == "ABC")

            -- Numbers use tostring
            assert(ExpandString("$a + $b = ${sum}", { a = 1, b = 2, sum = 3 }) == "1 + 2 = 3")
            assert(ExpandString("speed $speed m/s", { speed = 4.2 }) == "speed 4.2 m/s")

            -- Missing keys keep their original text; non string/number values are ignored
            assert(ExpandString("Hi $name, $missing!", { name = "A" }) == "Hi A, $missing!")
            assert(ExpandString("Hi ${missing}!", {}) == "Hi ${missing}!")
            assert(ExpandString("$flag $tbl", { flag = true, tbl = {} }) == "$flag $tbl")

            -- Function substitutions call back into Lua per key
            local calls = {}
            local function resolver(key)
                calls[#calls + 1] = key
                if key == "a" then return "x" elseif key == "b" then return 2 end
                return nil
            end
            assert(ExpandString("$a-${b}-$missing", resolver) == "x-2-$missing")
            assert(table.concat(calls, ",") == "a,b,missing")

            -- "${" without a closing "}" is preserved and does not call the resolver
            calls = {}
            assert(ExpandString("${name", { name = "X" }) == "${name")
            assert(ExpandString("${name", resolver) == "${name")
            assert(#calls == 0)

            -- Trailing "}" on the $name form remains literal
            assert(ExpandString("$name}", { name = "X" }) == "X}")
            assert(ExpandString("$$name", { name = "X" }) == "$X")
            """);
    }

    [TestMethod]
    public void NativeExpandStringIsNotReplacedByCommonLuaFallback()
    {
        using var lua = new LuaState();
        Assert.AreEqual(DataType.ClrFunction, lua.Global.GetValue("ExpandString").Type,
            "ExpandString should be registered natively before scripts load.");

        lua.Global.DoString("require 'common'");

        Assert.AreEqual(DataType.ClrFunction, lua.Global.GetValue("ExpandString").Type,
            "common.lua must not override the native ExpandString global.");
        Assert.AreEqual("Hello World", lua.Global.DoString("return ExpandString('Hello $name', { name = 'World' })").String);
    }

    [TestMethod]
    public void PlayerModeLabelUsesExpandStringAndKeepsChangeCache()
    {
        using var lua = new LuaState();
        lua.Global.DoString(TestLua.ReadScript("Core/Player.lua"));
        lua.Global.DoString("""
            local player = {
                x = 0, y = 0, z = 0, vx = 0, vy = 0, vz = 0,
                yaw = 0, pitch = 0,
                radius = 0.34, height = 1.75, eye_height = 1.56,
                walk_speed = 4.7, sprint_multiplier = 1.2,
                ground_accel = 10.0, ground_friction = 5.2,
                air_accel = 12.0, air_wish_ratio = 0.35,
                bhop_max_speed = 1.6, bhop_forward_gain = 0.10,
                fly_speed = 14.0, jump_height = 1.45, gravity = 24.0, step_height = 1.05,
                stamina = 100, stamina_max = 100, stamina_regen = 14,
                move_speed_scale = 1.0, jump_height_scale = 1.0,
                is_grounded = true, is_in_fluid = false, is_head_in_fluid = false,
                submersion = 0, fluid_id = "", fluid_viscosity = 1, fluid_damage = 0,
                hit_wall = false, hit_ceiling = false,
                is_flying = false, is_crouching = false, is_sprinting = false,
                mode_label = "Standing",
            }
            function player:log() end
            function player:move_noclip(dx, dy, dz) self.x = self.x + dx; self.y = self.y + dy; self.z = self.z + dz end
            function player:move_and_slide(dt) self.x = self.x + self.vx * dt; self.z = self.z + self.vz * dt; self.is_grounded = true end
            local input = {
                forward = 1, strafe = 0,
                jump_down = false, jump_pressed = false, crouch_down = false,
                sprint_down = false, fly_toggle_pressed = false,
                mouse_dx = 0, mouse_dy = 0, mouse_sensitivity = 0.0024,
                invert_y = false, captured = true, edit_mode = false,
            }
            on_init(player)
            for _ = 1, 120 do on_update(player, input, 1 / 60) end
            assert(player.mode_label:match("^Walking %d+%.%d m/s$"), "unexpected label: " .. tostring(player.mode_label))
            """);
    }
}
