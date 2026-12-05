/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * LunarRay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
 */

using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.Audio;
using LunarRay.Core.Rendering;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class ScissorAndAudioTests
{
    private sealed class RecordingScissorSink : IScissorGpuSink
    {
        public readonly List<ScissorRect> BeginCalls = [];
        public int EndCalls;

        public void BeginScissorMode(int x, int y, int width, int height)
            => BeginCalls.Add(new ScissorRect(x, y, width, height));

        public void EndScissorMode()
            => EndCalls++;
    }

    [TestInitialize]
    public void Setup() => LuaMainThread.MarkMainThread();

    [TestCleanup]
    public void Cleanup() => LuaFSBinder.ClearMountedVFS();

    private static void MountPackageVfs()
    {
        string scriptsPath = TestPaths.FindScriptsPath();
        string assetsPath = Path.Combine(Directory.GetParent(scriptsPath)!.FullName, "Assets");
        LuaFSBinder.ClearMountedVFS();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
    }

    [TestMethod]
    public void ScissorStack_IntersectsDeduplicatesPreventsEmptyLeakAndRespectsCustomRenderTargetViewport()
    {
        var sink = new RecordingScissorSink();
        var stack = new ScissorStack(sink);
        stack.SetViewport(512, 256); // e.g., future 512x256 RenderTexture2D screen target

        // Full-viewport push should elide GPU BeginScissorMode completely (0 batch flushes)
        Assert.IsTrue(stack.Push(0, 0, 512, 256));
        Assert.IsEmpty(sink.BeginCalls, "Full-viewport clip must not trigger a GPU scissor flush.");
        Assert.AreEqual(0, sink.EndCalls);

        // Nested clip clamped against viewport (512x256)
        Assert.IsTrue(stack.Push(100, 50, 500, 300));
        Assert.HasCount(1, sink.BeginCalls);
        Assert.AreEqual(new ScissorRect(100, 50, 412, 206), sink.BeginCalls[0]);

        // Duplicate/wider child clip resolves to identical effective rect => 0 extra GPU flushes
        Assert.IsTrue(stack.Push(80, 40, 600, 400));
        Assert.HasCount(1, sink.BeginCalls, "Unchanged effective clip must not trigger a redundant GPU flush.");

        // Tighter nested clip transitions DIRECTLY to new rect without an intermediate EndScissorMode
        Assert.IsTrue(stack.Push(120, 60, 100, 80));
        Assert.HasCount(2, sink.BeginCalls);
        Assert.AreEqual(new ScissorRect(120, 60, 100, 80), sink.BeginCalls[1]);
        Assert.AreEqual(0, sink.EndCalls, "Direct scissor transition must not issue an intermediate EndScissorMode.");

        // Disjoint empty intersection returns false AND activates zero-area (0,0,0,0) scissor so nothing leaks
        Assert.IsFalse(stack.Push(400, 200, 50, 50));
        Assert.HasCount(3, sink.BeginCalls);
        Assert.AreEqual(ScissorRect.Empty, sink.BeginCalls[2]);
        Assert.IsTrue(stack.IsGpuScissorActive, "Empty clip must keep GPU scissor active at (0,0,0,0) rather than disabling it.");

        // Pop restores parent directly; Reset cleans everything cleanly
        stack.Pop();
        Assert.AreEqual(new ScissorRect(120, 60, 100, 80), stack.ActiveGpuRect);

        stack.Reset();
        Assert.AreEqual(0, stack.Depth);
        Assert.IsFalse(stack.IsGpuScissorActive);
        Assert.AreEqual(1, sink.EndCalls);
    }

    [TestMethod]
    public void LunarUI_CullsOffClipChildrenInsideOverflowHiddenContainer()
    {
        MountPackageVfs();
        using var lua = new LuaState();

        var res = lua.Global.DoString("""
            local UI = require("lib.LunarUI")
            local fillCount = 0
            local textCount = 0
            local clipPushes = 0
            local clipPops = 0

            local draw = {
                fill = function() fillCount = fillCount + 1 end,
                border = function() end,
                text = function() textCount = textCount + 1 end,
                measure = function(s, sz) return #tostring(s or "") * ((sz or 14) * 0.6) end,
                clip = function() clipPushes = clipPushes + 1; return true end,
                unclip = function() clipPops = clipPops + 1 end,
            }

            local root = UI.Panel({
                style = { direction = "column", left = 0, top = 0, width = 200, height = 90, overflow = "hidden", background = UI.Theme.panel },
            })
            -- 10 children x 30px (flexShrink=0) = 300px tall; only first 3 fit inside 90px clipped container
            for i = 1, 10 do
                root:Label({ text = "Row " .. i, style = { width = 200, height = 30, flexShrink = 0, background = UI.Theme.control } })
            end

            local ctx = UI.Context({ renderer = draw })
            ctx:Frame({ root }, { x = 0, y = 0, width = 1280, height = 720 }, {})
            return fillCount, textCount, clipPushes, clipPops
        """);

        // 1 root fill + 3 visible label fills = 4 (7 off-clip labels completely skipped!)
        Assert.AreEqual(4.0, res.Tuple[0].Number, "Off-clip children inside overflow='hidden' container must be culled before drawing.");
        Assert.AreEqual(3.0, res.Tuple[1].Number, "Off-clip labels must skip text drawing.");
        Assert.AreEqual(res.Tuple[2].Number, res.Tuple[3].Number, "Clip pushes and pops must stay balanced.");
    }

    [TestMethod]
    public void LunarUI_PreservesSubViewportClipAndRestoresParentClipOnNonStackingRenderers()
    {
        MountPackageVfs();
        using var lua = new LuaState();

        var res = lua.Global.DoString("""
            local UI = require("lib.LunarUI")
            local log = {}
            local activeClip = nil
            local siblingActiveClip = nil

            -- Non-stacking legacy renderer (unclip clears activeClip)
            local legacyDraw = {
                fill = function() end,
                border = function() end,
                text = function()
                    siblingActiveClip = activeClip
                end,
                measure = function(s, sz) return #tostring(s or "") * ((sz or 14) * 0.6) end,
                clip = function(r)
                    activeClip = { x = r.x, y = r.y, w = r.width, h = r.height }
                    table.insert(log, string.format("clip:%d,%d,%d,%d", r.x, r.y, r.width, r.height))
                    return true
                end,
                unclip = function()
                    activeClip = nil
                    table.insert(log, "unclip")
                end,
            }

            local root = UI.Panel({
                style = { direction = "column", left = 0, top = 0, width = 300, height = 200, overflow = "hidden", background = UI.Theme.panel },
            })
            -- Nested clipped child followed by a sibling label that must still render under the parent clip
            local nested = root:Panel({ style = { width = 100, height = 40, overflow = "hidden" } })
            nested:Label({ text = "Inside", style = { width = 100, height = 20 } })
            root:Label({ text = "Sibling", style = { width = 200, height = 30 } })

            local ctx = UI.Context({ renderer = legacyDraw })
            -- Render into a sub-viewport (50, 40, 220, 120) smaller than full screen
            ctx:Frame({ root }, { x = 50, y = 40, width = 220, height = 120 }, {})

            return log[1], siblingActiveClip ~= nil and siblingActiveClip.w or -1, siblingActiveClip ~= nil and siblingActiveClip.h or -1
        """);

        Assert.AreEqual("clip:50,40,220,120", res.Tuple[0].String, "Context:Render must enforce GPU clipping for sub-viewports.");
        Assert.AreEqual(220.0, res.Tuple[1].Number, 1e-4, "Non-stacking renderer must restore enclosing parent clip width for later siblings.");
        Assert.AreEqual(120.0, res.Tuple[2].Number, 1e-4, "Non-stacking renderer must restore enclosing parent clip height for later siblings.");
    }

    [TestMethod]
    public void AudioManager_SupportsBuses3DSpatialMathVfsPlaybackStreamingFadesAndConsoleCommand()
    {
        MountPackageVfs();
        using var lua = new LuaState();

        var settings = EngineSettings.Default with
        {
            AudioEnabled = true,
            MasterVolume = 0.8f,
            SfxVolume = 0.5f,
            MusicVolume = 0.6f,
        };
        using var audio = new AudioManager(settings);
        audio.BindLua(lua);

        // Bus gain math & master mute precedence
        Assert.AreEqual(0.4f, audio.GetEffectiveBusGain(AudioBus.Sfx), 1e-4f);
        audio.SetMuted(AudioBus.Master, true);
        Assert.AreEqual(0f, audio.GetEffectiveBusGain(AudioBus.Sfx), 1e-4f);
        audio.SetMuted(AudioBus.Master, false);

        // 3D spatial attenuation & stereo pan (facing -Z, up +Y => +X is right => pan < 0.5; -X is left => pan > 0.5)
        var (gainRight, panRight) = AudioManager.ComputeSpatialAudio(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, new Vector3(4f, 0f, 0f), 2f, 20f);
        var (gainLeft, panLeft) = AudioManager.ComputeSpatialAudio(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, new Vector3(-4f, 0f, 0f), 2f, 20f);
        var (gainFar, _) = AudioManager.ComputeSpatialAudio(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY, new Vector3(40f, 0f, 0f), 2f, 20f);

        Assert.IsGreaterThan(0.5f, gainRight);
        Assert.IsLessThan(0.25f, panRight, "Source to listener's right (+X) must pan right (< 0.5 in Raylib).");
        Assert.IsGreaterThan(0.75f, panLeft, "Source to listener's left (-X) must pan left (> 0.5 in Raylib).");
        Assert.AreEqual(0f, gainFar, 1e-5f, "Source beyond maxDistance must attenuate to 0.");

        // VFS audio API, streaming music/ambient channels, fades, and console command
        var res = lua.Global.DoString("""
            local okPreload = Audio.Preload("Audio/ui_click.wav")
            local okMissing = Audio.Preload("Audio/does_not_exist.wav")
            local okPlay = Audio.Play("Audio/switch_click.wav", { volume = 0.8, bus = "sfx" })
            local okPlay3D = Audio.Play3D("Audio/block_place.wav", 3, 1, -2, { volume = 0.7, pitchJitter = 0.05 })
            local okMusic = Audio.PlayMusic("Audio/footstep.wav", { volume = 0.5, fade = 0.5 })
            local okAmb = Audio.PlayAmbient("wind", "Audio/footstep.wav", { volume = 0.4, fade = 0.5 })

            Script.LoadScriptFolder("Commands")
            local CM = require("Core.Command.Manager")
            local hasAudioCmd = CM.Find("audio") ~= nil
            CM.Execute("audio vol music 0.25")
            CM.Execute("audio mute ui on")

            local st = Audio.GetState()
            Audio.StopMusic(0.2)
            Audio.StopAmbient("wind", 0.2)
            return okPreload, okMissing, okPlay, okPlay3D, okMusic, okAmb, hasAudioCmd, st.music, Audio.IsMuted("ui"), st.activeAmbients
        """);

        Assert.IsTrue(res.Tuple[0].Boolean, "Bundled Audio/ui_click.wav must exist in VFS and preload cleanly.");
        Assert.IsFalse(res.Tuple[1].Boolean, "Missing audio path must return false.");
        Assert.IsTrue(res.Tuple[2].Boolean);
        Assert.IsTrue(res.Tuple[3].Boolean);
        Assert.IsTrue(res.Tuple[4].Boolean);
        Assert.IsTrue(res.Tuple[5].Boolean);
        Assert.IsTrue(res.Tuple[6].Boolean);
        Assert.AreEqual(0.25, res.Tuple[7].Number, 1e-4);
        Assert.IsTrue(res.Tuple[8].Boolean);
        Assert.AreEqual(1.0, res.Tuple[9].Number);

        // Advance fades past 0.2s -> both music and ambient channel clean up automatically
        audio.Update(0.15f, Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
        audio.Update(0.15f, Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
        Assert.IsNull(audio.ActiveMusicPath, "Faded-out music track must stop and release.");
        Assert.AreEqual(0, audio.ActiveAmbientCount, "Faded-out ambient channel must stop and release.");
    }
}
