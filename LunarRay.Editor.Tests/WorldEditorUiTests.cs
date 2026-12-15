using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class WorldEditorUiTests
{
    [TestMethod]
    public void PanelLaysOutDrawsAndRoutesToolClicks()
    {
        var script = TestLua.CreateScript();
        script.DoString("""
            selectedTool = nil
            local UI = require('lib.LunarUI')
            local UIWorldEditor = require('GUI.WorldEditor')
            UIWorldEditor.Init({
                onSelectTool = function(tool) selectedTool = tool end,
                onCycleCover = function() end,
                onCycleEffect = function() end,
                onUndo = function() end,
                onRedo = function() end,
                onExit = function() end,
            })
            UIWorldEditor.SetVisible(true)
            UIWorldEditor.UpdateView({
                active = true, remote = false,
                selectedTool = 'carve_place', effectiveTool = 'face',
                gridSize = 1, gridDepth = 4,
                brushLabel = 'stone', sculptStep = 0.125,
                undoCount = 2, redoCount = 0,
                undoEnabled = true, redoEnabled = false,
                hints = { face = 'F', corner = 'R', cover = 'T', effect = 'G',
                    undo = 'Ctrl+Z', redo = 'Ctrl+Y', exit = 'B' },
                target = 'stone+copper [grass]  |  face top',
                status = nil, statusIsError = false,
            })

            local draw = {
                fill = function() end,
                border = function() end,
                text = function() end,
                measure = function(s, size) return #tostring(s) * (size or 12) * 0.5, size or 12 end,
                image = function() end,
                clip = function() return true end,
                unclip = function() end,
                clipStack = true,
            }
            local ctx = UI.Context({ renderer = draw })
            local roots = { UIWorldEditor.GetRoot() }
            local viewport = { x = 0, y = 0, width = 1280, height = 720 }
            local idle = { pointerActive = false, x = 0, y = 0, down = false,
                pressed = false, released = false, wheel = 0, keys = {}, text = '' }
            local consumed = ctx:Frame(roots, viewport, idle)
            assert(consumed and consumed.pointer == false)

            local root = roots[1]
            assert(root:Find('world_editor_footer_grid').text == 'Grid 1m (d4)')
            assert(root:Find('world_editor_footer_brush').text == 'Brush Stone')
            assert(root:Find('world_editor_footer_step').text == 'Step 0.125m')
            assert(root:Find('world_editor_hint_face').text == 'F')
            assert(root:Find('world_editor_hint_corner').text == 'R')
            assert(root:Find('world_editor_status').text == 'stone+copper [grass]  |  face top')

            local card = root:Find('world_editor_tool_face')
            assert(card and card.bounds and card.bounds.width > 0 and card.bounds.height > 0)
            local x = card.bounds.x + card.bounds.width * 0.5
            local y = card.bounds.y + card.bounds.height * 0.5

            ctx:Frame(roots, viewport, { pointerActive = true, x = x, y = y,
                down = true, pressed = true, released = false, wheel = 0, keys = {}, text = '' })
            ctx:Frame(roots, viewport, { pointerActive = true, x = x, y = y,
                down = false, pressed = false, released = true, wheel = 0, keys = {}, text = '' })
            assert(selectedTool == 'face', 'tool card click must select the tool, got ' .. tostring(selectedTool))

            UIWorldEditor.UpdateView({
                active = true, selectedTool = 'paint', effectiveTool = 'paint',
                gridSize = 0.125, gridDepth = 7, brushLabel = 'stone+copper', sculptStep = 0.125,
                undoCount = 0, redoCount = 0, undoEnabled = false, redoEnabled = false,
                hints = {}, target = nil, status = 'Out of reach', statusIsError = true,
            })
            ctx:Frame(roots, viewport, idle)
            assert(root:Find('world_editor_footer_grid').text == 'Grid 0.125m (d7)')
            assert(root:Find('world_editor_footer_brush').text == 'Brush Stone+copper')
            assert(root:Find('world_editor_footer_step').text == 'Step 0.125m')
            assert(root:Find('world_editor_status').text == 'Out of reach')

            UIWorldEditor.Destroy()
            assert(UIWorldEditor.GetRoot() == nil)
            """);
    }
}
