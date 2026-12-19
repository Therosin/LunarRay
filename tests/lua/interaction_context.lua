-- Run from the repository root: lua tests/lua/interaction_context.lua
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path

local Context = require('Core.InteractionContext')

-- Explicit initialization is required.
assert(not pcall(Context.GetActive), 'GetActive before Init must fail')
Context.Init()
assert(Context.GetActive() == nil, 'active context starts nil')
assert(Context.List() and #Context.List() == 0, 'no contexts registered initially')

-- Registration does not activate.
assert(Context.Register('Play'))
assert(Context.Register('Play'), 'duplicate registration is idempotent')
assert(Context.IsRegistered('Play'))
assert(not Context.IsActive('Play'))
assert(Context.GetActive() == nil)
local listed = Context.List()
assert(#listed == 1 and listed[1] == 'Play', 'List preserves registration order')

assert(Context.Register('Build'))
assert(#Context.List() == 2)

-- Switching to an unregistered context fails.
assert(not Context.Switch('Missing'))
assert(Context.GetActive() == nil)

-- Switching activates and notifies once.
local events = {}
local unsub = Context.OnChanged(function(previous, current)
    table.insert(events, { previous = previous, current = current })
end)
assert(Context.Switch('Play'))
assert(Context.GetActive() == 'Play')
assert(Context.IsActive('Play'))
assert(not Context.IsActive('Build'))
assert(#events == 1, 'expected one change notification')
assert(events[1].previous == nil and events[1].current == 'Play', 'first switch reports nil -> Play')

-- Switching to the already active context succeeds without another notification.
assert(Context.Switch('Play'))
assert(#events == 1, 'same-context switch must not notify')

-- Switching to another registered context notifies with previous/current.
assert(Context.Switch('Build'))
assert(Context.GetActive() == 'Build')
assert(#events == 2)
assert(events[2].previous == 'Play' and events[2].current == 'Build')

-- Unregistering the active context is rejected.
assert(not Context.Unregister('Build'), 'active context cannot be unregistered')
assert(Context.IsRegistered('Build'))
assert(Context.Unregister('Missing') == false, 'unknown context cannot be unregistered')
assert(Context.Unregister('Play'), 'inactive context can be unregistered')
assert(not Context.IsRegistered('Play'))
assert(#Context.List() == 1 and Context.List()[1] == 'Build')

-- Subscription removal during notification does not skip listeners.
local order = {}
local unsubA, unsubB
unsubA = Context.OnChanged(function()
    table.insert(order, 'A')
    if unsubB then unsubB() end
end)
unsubB = Context.OnChanged(function()
    table.insert(order, 'B')
end)
Context.Register('Play')
Context.Switch('Play')
assert(order[1] == 'A' and order[2] == 'B', 'listener snapshot must include B even though A unsubscribed it')
unsubA()
unsubB()

-- Listener failures are reported, not fatal.
local boomUnsub = Context.OnChanged(function() error('boom') end)
local ok = pcall(function()
    Context.Switch('Build')
end)
boomUnsub()
assert(ok, 'listener failure must not propagate from Switch')

-- Repeated Init preserves state and subscriptions.
Context.Init()
Context.Register('Play')
Context.Register('Build')
local repeatedCalls = 0
local repeatedUnsub = Context.OnChanged(function() repeatedCalls = repeatedCalls + 1 end)
Context.Switch('Play')
assert(repeatedCalls == 1)
Context.Init()
assert(Context.GetActive() == 'Play', 'repeated Init must preserve active context')
assert(Context.IsRegistered('Build'), 'repeated Init must preserve registered contexts')
Context.Switch('Build')
assert(repeatedCalls == 2, 'repeated Init must preserve subscriptions')
repeatedUnsub()

-- Shutdown clears state and subscriptions.
local shutdownEvents = 0
Context.OnChanged(function() shutdownEvents = shutdownEvents + 1 end)
Context.Shutdown()
assert(not Context._initialized)
-- After shutdown, methods require reinitialization.
assert(not pcall(Context.GetActive), 'GetActive after Shutdown must fail until Init')
Context.Init()
assert(Context.GetActive() == nil)
assert(#Context.List() == 0)
assert(shutdownEvents == 0, 'Shutdown must not notify listeners')

-- Unsubscribe idempotence.
Context.Init()
Context.Register('Play')
local calls = 0
local unsub2 = Context.OnChanged(function() calls = calls + 1 end)
unsub2()
unsub2()
Context.Switch('Play')
assert(calls == 0, 'unsubscribed listener must not be called')

print('Core.InteractionContext: ok')
