--[[
BaseClass.lua — Classic-style OOP (real instances, virtual super) with a registry

Quick start
-----------
local Class = require("lib.BaseClass")

local A = Class "A" { message = "A: Hello" }
function A:new(name) self.name = name end
function A:say() print(self.message, self.name) end

local B = Class "B" (A)
function B:new(name) self.tag = "(B)" end
function B:say() self.super.say(self); print("from B") end

local a = A("alpha")   -- Instance<A>
local b = B("beta")    -- Instance<B> (super.new chained automatically)

Design goals
------------
- Real instances: calling a class returns a fresh table with an instance metatable.
- No self-referential classes: classes don’t point __index at themselves.
- Virtual super: `self.super` is provided via __index (never stored on the table).
- Registry-backed creation:
    * `Class "Name" { members }`            → define root class
    * `Class "Name" (BaseClass)`            → define subclass of BaseClass
  If a class named "Name" already exists and a second argument is provided,
  definition errors (duplicate definition). Lookup is via the non-curried
  API (`BaseClass:Create("Name")`) when needed.

Constructor chaining
--------------------
Instance construction automatically calls `new` from root → … → leaf.
You rarely need `self.super.new(...)` unless you’re doing something nonstandard.

Introspection helpers
---------------------
- `BaseClass:IsClass(x)`      -- true for classes & subclasses
- `BaseClass:IsInstance(x)`   -- true for instances
- `BaseClass:IsSubclassOf(x, base)` -- true if x inherits from base
- `BaseClass:ClassOf(x)`      -- returns the class of an instance (or nil)
- `BaseClass:IsInstanceOf(x, cls)` -- true if instance x is of class/subclass cls
- Aliases: `BaseClass:Of(x)`, `BaseClass:NameOf(x)`

String forms
------------
- `tostring(Class)`     → `Class<A>`
- `tostring(Subclass)`  → `Subclass<B, A, ...>` (full ancestry)
- `tostring(instance)`  → `Instance<A>`  (or `Instance<A#n>` if IDs enabled)

Instance ID toggle
------------------
Per-instance IDs in `tostring` can be enabled without polluting objects:
    `BaseClass.PrintInstanceIds = true`
IDs are stored in a weak side table; instance tables remain clean.

Metamethod forwarding
---------------------
Metamethods defined on a class (e.g. __eq, __add, __len, __concat, bitwise, etc.)
are automatically mirrored into that class’s shared instance metatable so
instances participate in those operators.

Constructor chain caching & opt-out
-----------------------------------
The root→leaf constructor chain is cached per class. To run only the leaf
constructor, set `YourClass.__chain_new = false`.

Error behavior
--------------
- Duplicate definition with a second argument → error("... duplicate definition not allowed")
- Invalid argument types → descriptive errors
- Assigning `super` on classes or instances → errors

Notes
-----
- Class-level lookup falls back up the super chain (useful for constants/defaults).
- Instance metatables are cached per class for performance.
- Class members use private storage: use normal indexing/pairs, not rawget/rawset.
- Mutable defaults are shared; allocate per-instance tables inside new.
- Operators depend on the Lua version; MoonSharp does not implement Lua 5.3 operators.
- MoonSharp applies __eq only to instances sharing a metatable (the same class).
- self.super resolves within the active method; capture it before building deferred closures.
]]
local BaseClass = { KnownClasses = {}, PrintInstanceIds = false }
local InstanceIds = setmetatable({}, { __mode = "k" })
local MainThread = {}
local CallContexts = setmetatable({}, { __mode = "k" })
local unpack_args = table.unpack or unpack
local function pack(...) return { n = select("#", ...), ... } end
local function mt_of(x) return type(x) == "table" and getmetatable(x) or nil end
local function super_of(x)
    local mt = mt_of(x)
    return mt and mt.__super or nil
end
local function is_classlike(x)
    local mt = mt_of(x)
    return type(mt) == "table" and (mt.__kind == "Class" or mt.__kind == "Subclass")
end
local function is_instance(x)
    local mt = mt_of(x)
    return type(mt) == "table" and mt.__kind == "Instance"
end

local function is_instance_of_class(x, target_cls)
    if not is_instance(x) then return false end
    local c = mt_of(x).__class
    while c do
        if c == target_cls then return true end
        c = super_of(c)
    end
    return false
end

local META_FORWARD = {
    __eq=true, __lt=true, __le=true,
    __add=true, __sub=true, __mul=true, __div=true, __mod=true, __pow=true, __unm=true,
    __len=true, __concat=true,
    __idiv=true, __band=true, __bor=true, __bxor=true, __bnot=true, __shl=true, __shr=true,
    __pairs=true, __ipairs=true,
}

local function current_context(create)
    local thread = coroutine.running() or MainThread
    local context = CallContexts[thread]
    if not context and create then context = {depth=0}; CallContexts[thread] = context end
    return context, thread
end

-- Track the declaring class for the duration of a method, including nested calls/yields.
local function invoke(owner, fn, operator, ...)
    local lhs = select(1, ...)
    local rhs = operator and select('#', ...) >= 2 and select(2, ...) or nil
    local track_lhs = is_instance(lhs) and (not operator or is_instance_of_class(lhs, owner))
    local track_rhs = operator and not rawequal(lhs, rhs) and is_instance_of_class(rhs, owner)
    if not track_lhs and not track_rhs then
        if is_instance(lhs) and not operator then track_lhs = true
        else return fn(...) end
    end
    local context, thread = current_context(true)
    context.depth = context.depth + 1
    local prev_lhs = track_lhs and context[lhs] or nil
    local prev_rhs = track_rhs and context[rhs] or nil
    if track_lhs then context[lhs] = owner end
    if track_rhs then context[rhs] = owner end
    local result = pack(pcall(fn, ...))
    if track_lhs then context[lhs] = prev_lhs end
    if track_rhs then context[rhs] = prev_rhs end
    context.depth = context.depth - 1
    if context.depth == 0 then CallContexts[thread] = nil end
    if not result[1] then error(result[2], 0) end
    return unpack_args(result, 2, result.n)
end

local function lookup(cls, key)
    while cls do
        local mt = getmetatable(cls)
        local value = mt.__members[key]
        if value ~= nil then return value, cls end
        cls = mt.__super
    end
    return nil
end

-- One wrapper per declaring class/member keeps inherited __eq handlers identical.
local function resolve(cls, key)
    local value, owner = lookup(cls, key)
    if type(value) ~= "function" then return value end
    local cache = getmetatable(owner).__methods
    local entry = cache[key]
    if not entry or entry.value ~= value then
        entry = { value=value, wrapper=function(...) return invoke(owner, value, META_FORWARD[key], ...) end }
        cache[key] = entry
    end
    return entry.wrapper
end

local function refresh_operators(cls)
    local mt = getmetatable(cls)
    if mt.__inst_meta then
        for key in pairs(META_FORWARD) do mt.__inst_meta[key] = resolve(cls, key) end
    end
    for child in pairs(mt.__children) do refresh_operators(child) end
end

local function make_instance_meta(cls)
    local class_name = getmetatable(cls).__type
    return {
        __type=class_name, __kind="Instance", __class=cls,
        __tostring=function(instance)
            local id = BaseClass.PrintInstanceIds and InstanceIds[instance]
            if id then return string.format("Instance<%s#%d>", class_name, id) end
            return string.format("Instance<%s>", class_name)
        end,
        __index=function(instance, key)
            if key == "super" then
                local context = current_context()
                return super_of((context and context[instance]) or cls)
            end
            return resolve(cls, key)
        end,
        __newindex=function(instance, key, value)
            if key == "super" then error("Cannot set 'super' on an instance", 2) end
            rawset(instance, key, value)
        end,
    }
end

local function make_class_meta(cls, name, parent, members)
    return {
        __type=name or "Anonymous", __kind=parent and "Subclass" or "Class", __super=parent,
        __members=members, __methods={}, __children=setmetatable({}, {__mode="k"}),
        __tostring=function(self)
            if not parent then return string.format("Class<%s>", name or "Anonymous") end
            local names, c = {}, self
            while c do
                names[#names+1] = getmetatable(c).__type
                c = super_of(c)
            end
            return "Subclass<" .. table.concat(names, ", ") .. ">"
        end,
        __index=function(_, key)
            if key == "super" then return parent end
            return resolve(cls, key)
        end,
        __newindex=function(_, key, value)
            if key == "super" then error("Cannot set 'super' on a class", 2) end
            members[key] = value
            getmetatable(cls).__methods[key] = nil
            if META_FORWARD[key] then refresh_operators(cls) end
        end,
        __pairs=function()
            return function(_, key)
                local next_key = next(members, key)
                if next_key == nil then return nil end
                return next_key, resolve(cls, next_key)
            end, cls, nil
        end,
        __call=function(self, ...)
            local mt = getmetatable(self)
            if not mt.__inst_meta then
                mt.__inst_meta = make_instance_meta(self)
                refresh_operators(self)
            end
            local instance = setmetatable({}, mt.__inst_meta)
            if BaseClass.PrintInstanceIds then
                mt.__next_id = (mt.__next_id or 0) + 1
                InstanceIds[instance] = mt.__next_id
            end
            if not mt.__ctor_chain then
                local chain, c = {}, self
                while c do chain[#chain+1] = c; c = super_of(c) end
                mt.__ctor_chain = chain
            end
            local chain = mt.__ctor_chain
            if mt.__members.__chain_new == false then
                local fn = mt.__members.new
                if fn then invoke(self, fn, false, instance, ...) end
            else
                for i = #chain, 1, -1 do
                    local fn = getmetatable(chain[i]).__members.new
                    if fn then invoke(chain[i], fn, false, instance, ...) end
                end
            end
            return instance
        end,
    }
end

function BaseClass:Create(name, base_or_members)
    if name ~= nil and type(name) ~= "string" then error("Class name must be a string", 2) end
    local existing = name and self.KnownClasses[name]
    if existing then
        if base_or_members ~= nil then error(("Class '%s' already exists; duplicate definition not allowed"):format(name), 2) end
        return existing
    end
    local parent, members = nil, {}
    if is_classlike(base_or_members) then parent = base_or_members
    elseif type(base_or_members) == "table" then
        for key, value in pairs(base_or_members) do
            if key == "super" then error("Cannot set 'super' on a class", 2) end
            members[key] = value
        end
    elseif base_or_members ~= nil then error("Second argument must be a class or a table of members", 2) end
    local cls = {}
    setmetatable(cls, make_class_meta(cls, name, parent, members))
    if parent then getmetatable(parent).__children[cls] = true end
    if name then self.KnownClasses[name] = cls end
    return cls
end

function BaseClass:IsClass(x) return is_classlike(x) end
function BaseClass:IsInstance(x) return is_instance(x) end
function BaseClass:IsSubclassOf(x, base)
    if not is_classlike(x) or not is_classlike(base) then return false end
    while x do
        if x == base then return true end
        x = super_of(x)
    end
    return false
end
function BaseClass:ClassOf(x)
    local mt = mt_of(x)
    return is_instance(x) and mt.__class or nil
end
function BaseClass:IsInstanceOf(x, cls)
    local c = self:ClassOf(x)
    while c do
        if c == cls then return true end
        c = super_of(c)
    end
    return false
end
function BaseClass:Of(x) return self:ClassOf(x) end
function BaseClass:NameOf(x)
    local mt = mt_of(x)
    if is_classlike(x) or is_instance(x) then return mt.__type end
end
function BaseClass.ActiveCallContextCount()
    local count = 0
    for _ in pairs(CallContexts) do count = count + 1 end
    return count
end
return setmetatable(BaseClass, {
    __call=function(self, name)
        if type(name) ~= "string" then error("First argument must be a class name (string)", 2) end
        return function(base_or_members) return self:Create(name, base_or_members) end
    end,
})
