/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */

using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class PauseMenuSessionTests
{
    [TestMethod]
    public void PauseMenu_UsesCurrentSessionToHideSave_AndAvoidSaveRequestsOnRemoteExit()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestPaths.FindScriptsPath()));
        using var lua = new LuaState();
        lua.Global.DoString("""
            local remote = true
            local saveRequests = 0
            local exitSave = nil
            Screen = {AddRoot=function() end, RemoveRoot=function() end,
                OnDraw=function() return function() end end}
            Game = {IsRemoteClient=function() return remote end,
                SaveWorld=function() saveRequests=saveRequests+1; return true end,
                ReturnToMenu=function(save) exitSave=save end}
            local menu = require('GUI.PauseMenu')
            menu.Init()
            menu.SetVisible(true)
            assert(menu._saveButton.visible == false)
            assert(menu._menuButton.text == 'Return to Main Menu')
            menu._menuButton:Emit('Click', {})
            assert(exitSave == false and saveRequests == 0)
            remote = false
            menu.SetVisible(true)
            assert(menu._saveButton.visible == true)
            assert(menu._menuButton.text == 'Save & Return to Main Menu')
            menu._saveButton:Emit('Click', {})
            assert(saveRequests == 1)
            menu._menuButton:Emit('Click', {})
            assert(exitSave == true)
            menu.Destroy()
            """);
    }
}
