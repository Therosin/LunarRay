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
public sealed class BaseClassTests
{
    private static LuaState CreateLua()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestPaths.FindScriptsPath()));
        var lua = new LuaState();
        lua.Global.DoString("require 'common'; Class = require 'lib.BaseClass'");
        return lua;
    }

    [TestMethod]
    public void ConstructorsAndVirtualSuper_WorkAcrossMultipleLevels_AndRecoverAfterErrors()
    {
        using var lua = CreateLua();
        lua.Global.DoString("""
            local A=Class 'A' {}
            function A:new(name) self.name=name; self.order='A'; self.items={} end
            function A:say() assert(self.super == nil); return 'A' end
            local B=Class 'B' (A)
            function B:new(name) self.order=self.order..'B' end
            function B:say() return self.super.say(self)..'B' end
            local C=Class 'C' (B)
            function C:new(name) self.order=self.order..'C' end
            local c=C('test')
            local inherited = Class 'Defaults' {health=100}
            local defaults = inherited()
            assert(BindGetter(defaults,'health')()==100)
            assert(BindSetter(defaults,'health')(50) and defaults.health==50)
            assert(inherited.health==100)
            assert(c.order=='ABC' and c:say()=='AB')
            function C:say() return self.super.say(self)..'C' end
            assert(c:say()=='ABC' and c.super==B and C.super==B)
            local D=Class 'D' (C)
            assert(D('deep'):say()=='ABC')
            function A:fail() error('expected failure') end
            function B:fail()
                local ok=pcall(function() self.super.fail(self) end)
                assert(not ok and self.super==A)
                return self.super.say(self)
            end
            assert(c:fail()=='A' and c.super==B)
            assert(Class:ClassOf(c)==C and Class:IsInstanceOf(c,A) and Class:IsInstanceOf(c,C))
            assert(Class:IsSubclassOf(D,A) and Class:Create('C')==C)
            assert(not pcall(function() Class 'C' {} end))
            assert(not pcall(function() c.super=A end))
            assert(not pcall(function() C.super=A end))
            assert(not pcall(function() Class 'Bad' {super=A} end))
            assert(c.items ~= C('other').items)
            C.__chain_new=false
            function C:new(name) self.order='leaf' end
            assert(C('leaf').order=='leaf')
            assert(ServerOnly(BindSelf(c,'say'))()=='ABC')
            assert(ClientOnly(MakeCallable(A))('callable').name=='callable')
            local keys={}; for k,v in pairs(A) do keys[k]=true end
            assert(keys.new and keys.say)
            for key,fn in pairs(B) do
                if key=='say' then assert(fn(c)=='AB') end
            end
            """);
    }

    [TestMethod]
    public void Operators_InheritAndRefreshExistingInstances_WithOverridesAndRemoval()
    {
        using var lua = CreateLua();
        lua.Global.DoString("""
            local A=Class 'A' {__add=function(a,b) return 1 end}
            local B=Class 'B' (A)
            local C=Class 'C' (B)
            local a,b,c=A(),B(),C()
            assert(a+a==1 and b+b==1 and c+c==1, 'initial inheritance')
            local Root=Class 'RightRoot' {__add=function(a,b) return 10 end}
            local Mid=Class 'RightMid' (Root)
            function Mid.__add(a,b)
                local self = type(a)=='table' and a or b
                return self.super.__add(a,b)+1
            end
            local Leaf=Class 'RightLeaf' (Mid)
            assert(1+Leaf()==11 and Leaf()+1==11)
            A.__add=function(a,b) return 2 end
            assert(a+a==2 and b+b==2 and c+c==2, 'replace inherited operator')
            B.__add=function(a,b) return a.super.__add(a,b)+10 end
            assert(b+b==12 and c+c==12, 'override with super')
            A.__add=function(a,b) return 3 end
            assert(a+a==3 and b+b==13 and c+c==13, 'update ancestor under override')
            B.__add=nil
            assert(b+b==3 and c+c==3, 'remove override')
            A.__eq=function(a,b) return a.value==b.value end
            a.value=5; b.value=5; c.value=6
            local b2,c2=B(),C(); b2.value=5; c2.value=7
            assert(b==b2 and not (c==c2), 'inherited equality')
            A.__eq=function(a,b) return true end
            assert(c==c2, 'updated equality')
            A.__add=nil
            assert(not pcall(function() return b+b end), 'remove root operator')
            """);
    }

    [TestMethod]
    public void MethodContexts_AreCoroutineLocal_AndPreserveNilArgumentsAndResults()
    {
        using var lua = CreateLua();
        lua.Global.DoString("""
            local A=Class 'A' {}
            function A:run(...)
                assert(select('#',...)==2)
                coroutine.yield('paused')
                assert(self.super==nil)
                return nil, 'result', nil
            end
            local B=Class 'B' (A)
            function B:run(...) return self.super.run(self,...) end
            local C=Class 'C' (B)
            local c=C()
            local co=coroutine.create(function() return c:run(1,nil) end)
            local ok,value=coroutine.resume(co)
            assert(ok and value=='paused')
            local co2=coroutine.create(function() return c:run(2,nil) end)
            local ok2,value2=coroutine.resume(co2)
            assert(ok2 and value2=='paused')
            -- The suspended A method must not affect lookups from the main coroutine.
            assert(Class.ActiveCallContextCount() == 2)
            assert(c.super==B)
            local function check(...)
                assert(select('#',...)==4)
                local resumed,a,b,d=...
                assert(resumed and a==nil and b=='result' and d==nil)
            end
            check(coroutine.resume(co))
            check(coroutine.resume(co2))
            assert(Class.ActiveCallContextCount() == 0)
            assert(c.super==B)
            -- Completed calls leave no owner context, while the already-tested suspended calls retain theirs.
            for i=1,100 do
                local transient=coroutine.create(function() return c:run(1,nil) end)
                assert(coroutine.resume(transient))
                assert(coroutine.resume(transient))
            end
            assert(Class.ActiveCallContextCount() == 0)
            assert(c.super==B)
            """);
    }

    [TestMethod]
    public void BaseClass_RightHandOperator_ResolvesDeclaringClassSuperWithoutRecursion()
    {
        using var lua = CreateLua();
        lua.Global.DoString("""
            local PlainLeft = Class 'PlainLeft' {}
            local VectorBase = Class 'VectorBase' {}
            function VectorBase:__add(other)
                local vx = type(self) == 'table' and self.x or self
                local vy = type(other) == 'table' and other.x or other
                return vx + vy + 10
            end
            local VectorDerived = Class 'VectorDerived' (VectorBase)
            function VectorDerived:__add(other)
                -- When called as PlainLeft() + VectorDerived(), other.super must resolve VectorBase, not VectorDerived.
                return other.super.__add(self, other) + 1
            end
            local left = PlainLeft()
            left.x = 2
            local right = VectorDerived()
            right.x = 5
            assert((left + right) == 18)
            """);
    }
}
