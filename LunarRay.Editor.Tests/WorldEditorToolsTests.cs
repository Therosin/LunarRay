using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class WorldEditorToolsTests
{
    private static Script LoadTools()
    {
        var script = TestLua.LoadModule("Core/WorldEditor/Tools.lua", "Tools");
        script.DoString("""
            calls = {}
            World = { Edit = {
                Carve = function() calls.carve = (calls.carve or 0) + 1; return true end,
                Place = function(_, _, block, resource, cover, effect)
                    calls.place = table.concat({ block or '', resource or '', cover or '', effect or '' }, ':')
                    return true
                end,
                Paint = function(_, _, block, single, resource, cover)
                    calls.paint = tostring(block)..':'..tostring(single)..':'..tostring(resource)..':'..tostring(cover)
                    return true
                end,
                PushFace = function(_, _, delta, block)
                    calls.face = tostring(delta)..':'..tostring(block)
                    return true
                end,
                PushCorner = function(_, _, corner, dx, dy, dz, block)
                    calls.corner = tostring(corner)..':'..tostring(dx)..','..tostring(dy)..','..tostring(dz)..':'..tostring(block)
                    return true
                end,
                CycleCover = function() calls.cover = true; return true end,
                CycleEffect = function() calls.effect = true; return true end,
                Undo = function() calls.undo = true; return true end,
                Redo = function() calls.redo = true; return true end,
            } }
            Net = nil
            """);
        return script;
    }

    [TestMethod]
    public void EffectiveToolUsesHeldModifiersAndRestoresSelection()
    {
        var script = LoadTools();
        script.DoString("""
            assert(Tools.ResolveEffectiveTool('paint', false, false) == 'paint')
            assert(Tools.ResolveEffectiveTool('paint', true, false) == 'face')
            assert(Tools.ResolveEffectiveTool('paint', false, true) == 'corner')
            assert(Tools.ResolveEffectiveTool('paint', true, true) == 'face')
            assert(Tools.ResolveEffectiveTool('nonsense', false, false) == 'carve_place')
            assert(Tools.PreviewMode('face') == 'face')
            assert(Tools.PreviewMode('corner') == 'corner')
            assert(Tools.PreviewMode('paint') == 'default')
            assert(Tools.IsTool('face') and not Tools.IsTool(''))
            """);
    }

    [TestMethod]
    public void LocalDispatchCoversEveryTool()
    {
        var script = LoadTools();
        script.DoString("""
            local hit = {}
            local brush = { block = 'stone', resource = 'copper', cover = 'grass', effect = 'wet' }

            assert(Tools.Run({ tool = 'carve_place', hit = hit, depth = 4, brush = brush, scrollDir = 1 }), 'carve dispatch')
            assert(calls.carve == 1, 'carve call')

            assert(Tools.Run({ tool = 'carve_place', hit = hit, depth = 4, brush = brush, scrollDir = -1 }), 'place dispatch')
            assert(calls.place == 'stone:copper:grass:wet', 'place layers: ' .. tostring(calls.place))

            assert(Tools.Run({ tool = 'paint', hit = hit, depth = 4, brush = brush, button = 'right' }), 'paint right dispatch')
            assert(calls.paint == 'stone:false:copper:grass', 'paint whole: ' .. tostring(calls.paint))

            assert(Tools.Run({ tool = 'paint', hit = hit, depth = 4, brush = brush, button = 'left' }), 'paint left dispatch')
            assert(calls.paint == 'stone:true:nil:nil', 'paint face: ' .. tostring(calls.paint))

            -- LMB/RMB remain the paint controls while another tool is selected.
            assert(Tools.Run({ tool = 'face', hit = hit, depth = 4, brush = { block = 'sand' }, button = 'left' }), 'legacy paint dispatch')
            assert(calls.paint == 'sand:true:nil:nil', 'legacy paint: ' .. tostring(calls.paint))

            assert(Tools.Run({ tool = 'face', hit = hit, depth = 4, brush = brush, scrollDir = 1, sculptStep = 0.125 }), 'face dispatch')
            assert(calls.face:find('-0.125', 1, true) and calls.face:find('stone', 1, true), 'face delta: ' .. tostring(calls.face))

            local selection = { nearestCorner = 'TopLeftFront', faceNormalX = 0, faceNormalY = 1, faceNormalZ = 0 }
            assert(Tools.Run({ tool = 'corner', hit = hit, selection = selection, depth = 4, brush = brush,
                scrollDir = 1, sculptStep = 0.125 }), 'corner dispatch')
            assert(calls.corner:find('TopLeftFront', 1, true), 'corner id: ' .. tostring(calls.corner))
            assert(calls.corner:find('-0.125', 1, true), 'corner delta: ' .. tostring(calls.corner))

            assert(Tools.Cycle('cover', { hit = hit, depth = 4 }), 'cover dispatch')
            assert(calls.cover == true, 'cover call')
            assert(Tools.Cycle('effect', { hit = hit, depth = 4 }), 'effect dispatch')
            assert(calls.effect == true, 'effect call')
            """);
    }

    [TestMethod]
    public void NetworkDispatchNeverFallsBackToLocalMutation()
    {
        var script = LoadTools();
        script.DoString("""
            local hit = {}
            Net = {
                IsClient = function() return true end,
                EditTerrainOp = function(opts, cb)
                    calls.netAction = opts.action
                    calls.netBlock = opts.block
                    calls.netDepth = opts.depth
                    cb(true, nil)
                end,
            }
            assert(Tools.IsRemoteClient() == true)

            assert(Tools.Run({ tool = 'carve_place', hit = hit, depth = 4,
                brush = { block = 'stone' }, scrollDir = 1 }))
            assert(calls.netAction == 'break')
            assert(calls.netDepth == 4)
            assert(calls.carve == nil)

            assert(Tools.Run({ tool = 'paint', hit = hit, depth = 5,
                brush = { block = 'wood' }, button = 'right' }))
            assert(calls.netAction == 'paint')
            assert(calls.netBlock == 'wood')
            assert(calls.carve == nil)

            assert(Tools.Run({ tool = 'face', hit = hit, depth = 4,
                brush = { block = 'stone' }, scrollDir = -1, sculptStep = 0.125 }))
            assert(calls.netAction == 'push_face')
            """);
    }

    [TestMethod]
    public void RemoteHistoryUsesLocalAuthorityFlag()
    {
        var script = LoadTools();
        script.DoString("""
            World.Edit.IsLocalAuthority = function() return false end
            local ok, err = Tools.Undo({})
            assert(ok == false and err ~= nil)
            assert(calls.undo == nil)
            ok, err = Tools.Redo({})
            assert(ok == false and err ~= nil)
            assert(calls.redo == nil)
            """);
    }

    [TestMethod]
    public void MissingNetworkFailsClosed()
    {
        var script = LoadTools();
        script.DoString("""
            local ok, err = Tools.Cycle('cover', { hit = {}, depth = 4, useNetwork = true })
            assert(ok == false)
            assert(type(err) == 'string')
            assert(calls.cover == nil)
            """);
    }
}
