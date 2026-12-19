using LunarRay.Core.Persistence;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class HotbarGuiPagingTests
{
    [TestMethod]
    public void IndicatorRefreshesAndCleansUpWithoutChangingTheSlotStrip()
    {
        using var lua = CoreGameplaySystemsTests.CreateHostLua();
        new PlayerDataStore().BindLua(lua);
        lua.Global.DoString("""
            local roots = {}
            Screen = {
                AddRoot = function(root) roots[root] = true end,
                RemoveRoot = function(root) roots[root] = nil end,
            }
            local UI = require('lib.LunarUI')
            local bar = require('Core.Hotbar')
            local hotbar = require('GUI.Hotbar')
            local session = require('Core.Session')
            local containers = require('Core.Containers')
            local owned = 7
            containers.Count = function(_, _) return owned end
            local actor = 'player:One'
            local ctx = UI.Context({renderer = {measure = function(text, size) return #text * size / 2 end}})
            local function layout(root)
                ctx:Layout({root}, {x = 0, y = 0, width = 1280, height = 720})
            end
            local function resolve(id) return {id = id, name = 'Item ' .. id, shortLabel = id} end

            assert(bar.GetPageCount(actor) == 1)
            hotbar.SetMode('play')
            hotbar.Init(actor, resolve)
            local root = hotbar.GetRoot()
            local label = root:Find('hotbar_page_label')
            local title = root:Find('hotbar_active_label')
            local mode = root:Find('hotbar_mode_label')
            local grid = root:Find('hotbar_slots_grid')
            assert(roots[root] and label and not label.visible and label.text == '1 / 1')
            assert(mode.text == 'PLAY' and not mode.pointerEvents)
            assert(not label.pointerEvents and grid:GetSlotCount() == 9)
            layout(root)
            assert(mode.bounds.x + mode.bounds.width == root.contentBounds.x + root.contentBounds.width)
            assert(math.abs(title.bounds.x + title.bounds.width / 2 - (root.bounds.x + root.bounds.width / 2)) < 0.01)
            local hiddenHeight = root.bounds.height
            local bottom = grid.bounds.y + grid.bounds.height
            bar.SetSlot(actor, 4, 'stone')
            bar.Select(actor, 4)
            assert(grid:GetSlot(4)._selected and not grid:GetSlot(1)._selected)
            assert(grid:GetSlot(4):GetSlotData().item.id == 'stone')
            assert(grid:GetSlot(4):GetSlotData().count == 7 and title.text == 'Item stone')
            owned = 8
            session.Dispatch('game.container.changed')
            assert(grid:GetSlot(4):GetSlotData().count == 8)

            bar.Init({pageCount = 3})
            assert(label.visible and label.text == '1 / 3')
            layout(root)
            assert(root.bounds.height == hiddenHeight + 18)
            assert(grid.bounds.y + grid.bounds.height == bottom)
            assert(label.bounds.x == root.contentBounds.x and label.bounds.width == root.contentBounds.width)
            assert(label.bounds.y + label.bounds.height <= grid.bounds.y)
            bar.SetPage(actor, 2)
            assert(label.text == '2 / 3' and grid:GetSlot(4):GetSlotData().item == nil)
            bar.SetSlot(actor, 2, 'wood')
            bar.Select(actor, 2)
            assert(grid:GetSlot(2)._selected and title.text == 'Item wood')
            bar.SetProfile(actor, 'build')
            assert(label.text == '1 / 3' and mode.text == 'PLAY' and grid:GetSlot(1)._selected and title.text == '')
            hotbar.SetMode('build')
            assert(mode.text == 'BUILD')
            bar.SetPage(actor, 3)
            assert(label.text == '3 / 3')
            bar.SetProfile(actor, 'default')
            assert(label.text == '2 / 3' and mode.text == 'BUILD' and grid:GetSlot(2)._selected)
            assert(grid:GetSlot(2):GetSlotData().item.id == 'wood')
            bar.Init({pageCount = 2})
            assert(label.text == '2 / 2' and label.visible)
            bar.Init({pageCount = 1})
            assert(label.text == '1 / 1' and not label.visible)
            layout(root)
            assert(root.bounds.height == hiddenHeight)
            assert(grid:GetSlot(4)._selected and title.text == 'Item stone')
            bar.Init({pageCount = 3})
            assert(label.text == '2 / 3' and label.visible)

            local unsub = hotbar._unsubHotbar
            local sub = hotbar._subContainer
            assert(unsub and session._handlers[sub])
            hotbar.Init(actor, resolve)
            assert(hotbar.GetRoot() == root and hotbar._unsubHotbar == unsub and hotbar._subContainer == sub)
            hotbar.Destroy()
            assert(root.destroyed and not roots[root] and hotbar.GetRoot() == nil)
            assert(hotbar._pageLabel == nil and hotbar._modeLabel == nil and hotbar._unsubHotbar == nil and session._handlers[sub] == nil)
            bar.SetPage(actor, 1)
            bar.Init({pageCount = 1})
            hotbar.Init(actor, resolve)
            local fresh = hotbar.GetRoot()
            assert(fresh ~= root and not fresh:Find('hotbar_page_label').visible)
            bar.Init({pageCount = 3})
            assert(fresh:Find('hotbar_page_label').text == '1 / 3' and fresh:Find('hotbar_page_label').visible)
            hotbar.Destroy()
            hotbar.SetMode(nil)
            bar.Shutdown()
            """);
    }
}
