-- Run from repository root: lua tests/lua/texture_mode_input.lua
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path

package.loaded['GUI.TextureModeHud'] = {
    Init = function() end,
    SetVisible = function() end,
    UpdateView = function() end,
}

local keys, handlers = {}, {}
Input = {
    GetRawKeyState = function(key) return keys[key] end,
    RegisterDefaultBinding = function() end,
    RegisterPressAction = function(action, handler)
        handlers[action] = handler
        return function() handlers[action] = nil end
    end,
}
World = { IsEditMode = function() return false end }
Assets = { List = function()
    return {
        'Textures/A/one.png', 'Textures/A/two.png',
        'Textures/B/one.png', 'Textures/B/two.png',
        'Textures/C/one.png',
    }
end }

local mode = require('Core.Build.TextureMode')
mode.Init()
mode.SetActive(true)

local function reset()
    keys = {}
    assert(mode.SelectTextureInLibrary('Textures/B/two.png'))
end

local function check(folder, texture, label)
    assert(mode.GetCurrentFolderName() == folder, label .. ': incorrect folder')
    assert(mode.GetCurrentTexture() == texture, label .. ': incorrect texture')
    assert(mode._brush.texture == texture, label .. ': incorrect brush texture')
end

reset()
assert(handlers.texture_mode_texture_prev())
assert(mode.Update())
check('Textures/B', 'Textures/B/one.png', 'wheel up')

reset()
assert(handlers.texture_mode_texture_next())
assert(mode.Update())
check('Textures/B', 'Textures/B/one.png', 'wheel down wraps')

reset()
assert(handlers.texture_mode_folder_prev())
assert(mode.Update())
check('Textures/A', 'Textures/A/one.png', 'shift wheel up')

reset()
assert(handlers.texture_mode_folder_next())
assert(mode.Update())
check('Textures/C', 'Textures/C/one.png', 'shift wheel down')

for _, key in ipairs({ 'LeftBracket', 'RightBracket' }) do
    reset()
    keys[key] = { wasPressedThisFrame = true, isDown = true }
    assert(mode.Update())
    check('Textures/B', 'Textures/B/two.png', key)
end

print('texture mode wheel and bracket input: ok')
