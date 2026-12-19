---@diagnostic disable: undefined-field
-- LunarUI.lua | Retained Lua elements, immediate-mode overlay rendering.
-- The host owns root registration, input polling and the overlay draw lifecycle.
local UI = {}
local max, min, floor = math.max, math.min, math.floor
local function copy(t) local r = {}; for k,v in pairs(t or {}) do r[k]=v end; return r end
local function merge(a,b) local r=copy(a); for k,v in pairs(b or {}) do r[k]=v end; return r end
local function array(t) local r={}; for i,v in ipairs(t) do r[i]=v end; return r end
local function clamp(v,a,b) return max(a,min(v,b)) end
local function rect(x,y,w,h) return {x=x,y=y,width=max(0,w),height=max(0,h)} end
local function inset(r,p) return rect(r.x+p.left,r.y+p.top,r.width-p.left-p.right,r.height-p.top-p.bottom) end
local function edges(v)
    if type(v)=='number' then return {left=v,right=v,top=v,bottom=v} end
    v=v or {}; return {left=v.left or v.x or 0,right=v.right or v.x or 0,top=v.top or v.y or 0,bottom=v.bottom or v.y or 0}
end
local function intersect(a,b)
    if not a then return b end; if not b then return a end
    local x,y=max(a.x,b.x),max(a.y,b.y)
    return rect(x,y,min(a.x+a.width,b.x+b.width)-x,min(a.y+a.height,b.y+b.height)-y)
end
local function rectsOverlap(a,b)
    return a.width>0 and a.height>0 and b.width>0 and b.height>0
        and a.x<b.x+b.width and b.x<a.x+a.width and a.y<b.y+b.height and b.y<a.y+a.height
end
local function contains(r,x,y) return r and x>=r.x and y>=r.y and x<r.x+r.width and y<r.y+r.height end
local function resolve(v,available)
    if type(v)=='number' then return v end
    if type(v)=='string' and available then local p=v:match('^([%d%.]+)%%$'); if p then return available*tonumber(p)/100 end end
end
local function bound(v,s,axis,available)
    local cap=axis=='width' and 'Width' or 'Height'
    local lo=max(0,resolve(s['min'..cap],available) or 0)
    local hi=max(lo,resolve(s['max'..cap],available) or math.huge)
    return clamp(v,lo,hi)
end
local function rgba(r,g,b,a) return {r=r,g=g,b=b,a=a or 255} end
UI.Color=rgba
UI.Theme={ text=rgba(235,238,245), muted=rgba(155,167,185), panel=rgba(26,32,43,245),
    border=rgba(72,84,104), control=rgba(44,54,70), hover=rgba(58,72,92),
    active=rgba(37,104,155), accent=rgba(80,166,227), input=rgba(15,20,28) }
local T=UI.Theme
UI._layoutVersion=0
-- Bumped by every mutator that can change intrinsic sizes or the tree shape.
-- Scripts that mutate element.style directly must call UI.InvalidateLayout().
function UI.InvalidateLayout() UI._layoutVersion=UI._layoutVersion+1 end

-- Callable class tables. Override a hook and call YourClass.super.Hook(self, ...) explicitly.
local function class(name,base)
    local c={__name=name,super=base}; c.__index=c
    c.__tostring=function(self) return name..'('..tostring(self.name or '')..')' end
    function c:Extend(childName) return class(childName,self) end
    function c.new(opts) return c(opts) end
    return setmetatable(c,{__index=base,__call=function(cls,opts)
        local self=setmetatable({},cls); self:Init(opts or {}); return self
    end})
end

---@class LunarUIElement
---@field name string?
---@field parent LunarUIElement?
---@field children LunarUIElement[]
---@field style table
---@field bounds table Resolved screen-space rectangle; calculated by layout.
---@field visible boolean
---@field enabled boolean
local Element=class('LunarUIElement')
function Element:Init(o)
    self.name=o.name; self.parent=nil; self.children={}; self._listeners={}
    self.style=merge({direction='column',gap=0,alignItems='stretch',justifyContent='start',
        flexGrow=0,flexShrink=1,position='relative',overflow='visible',fontSize=16,color=T.text},o.style)
    self.visible=o.visible~=false; self.enabled=o.enabled~=false
    self.pointerEvents=o.pointerEvents~=false; self.focusable=o.focusable==true
    self.acceptsChildren=o.acceptsChildren~=false; self.destroyed=false
    -- Opt-in for the host's contextual dismiss intent. Windows enable it by default.
    self.dismissible=o.dismissible==true
    self.bounds=rect(0,0,0,0); self.contentBounds=self.bounds
    self.hovered=false; self.pressed=false; self.focused=false
    for name,fn in pairs(o.events or {}) do self:On(name,fn) end
    for _,child in ipairs(o.children or {}) do self:Add(child) end
end
function Element:IsA(c) local mt=getmetatable(self); while mt do if mt==c then return true end; mt=mt.super end; return false end
-- Only these style keys can change intrinsic sizes / arrangement. Colour, border, zIndex,
-- overflow and similar render-only keys never force a layout pass.
local layoutStyleKeys = {
    width=true,height=true,minWidth=true,minHeight=true,maxWidth=true,maxHeight=true,
    padding=true,margin=true,gap=true,lineGap=true,direction=true,
    alignItems=true,justifyContent=true,alignContent=true,alignSelf=true,
    flexGrow=true,flexShrink=true,flexBasis=true,wrap=true,position=true,
    left=true,top=true,right=true,bottom=true,alignX=true,alignY=true,fontSize=true,
}
function Element:SetStyle(s)
    local layoutChanged=false
    for k,v in pairs(s) do
        if self.style[k]~=v then
            self.style[k]=v
            if layoutStyleKeys[k] or k=='zIndex' then layoutChanged=true end
        end
    end
    if layoutChanged then UI.InvalidateLayout() end
    return self
end
local function expireInactiveDismissCaptures()
    if Screen and Screen.__ExpireInactiveDismissCaptures then Screen.__ExpireInactiveDismissCaptures() end
end
function Element:SetVisible(v)
    if self.visible~=v then
        self.visible=v; UI.InvalidateLayout()
        if not v then expireInactiveDismissCaptures() end
    end
    return self
end
function Element:SetEnabled(v)
    if self.enabled~=v then self.enabled=v; UI.InvalidateLayout() end
    return self
end
function Element:SetPosition(x,y) return self:SetStyle({left=x,top=y}) end
function Element:SetSize(w,h) return self:SetStyle({width=w,height=h}) end
function Element:Get(name)
    -- Names are live properties, so look them up rather than relying on a stale index.
    for _,child in ipairs(self.children) do if child.name==name then return child end end
end
function Element:Find(name)
    if self.name==name then return self end
    for _,child in ipairs(self.children) do local found=child:Find(name); if found then return found end end
end
function Element:GetChildren() return array(self.children) end
function Element:Add(child)
    assert(not self.destroyed and not self._destroying and self.acceptsChildren,'element cannot accept children')
    assert(type(child)=='table' and child.IsA and child:IsA(Element) and not child.destroyed and not child._destroying,'invalid child')
    local p=self; while p do assert(p~=child,'UI hierarchy cycle'); p=p.parent end
    if child.name then assert(not self:Get(child.name) or self:Get(child.name)==child,'duplicate child name: '..child.name) end
    if child.parent==self then return child end
    if child.parent then child.parent:Remove(child) end
    assert(not child.parent and not child.destroyed and not self.destroyed,'hierarchy changed during removal')
    if child.name then assert(not self:Get(child.name),'duplicate child name') end
    self.children[#self.children+1]=child
    child.parent=self; UI.InvalidateLayout(); expireInactiveDismissCaptures()
    child:Emit('Added',{parent=self}); return child
end
function Element:Remove(child)
    if type(child)=='string' then child=self:Get(child) end
    if not child or child.parent~=self then return nil end
    for i,v in ipairs(self.children) do if v==child then table.remove(self.children,i); break end end
    child.parent=nil; UI.InvalidateLayout(); expireInactiveDismissCaptures()
    child:Emit('Removed',{parent=self}); return child
end
function Element:Clear(destroy)
    for _,child in ipairs(array(self.children)) do
        if child.parent==self then if destroy then child:Destroy() else self:Remove(child) end end
    end
    return self
end
function Element:Destroy()
    if self.destroyed or self._destroying then return end
    self._destroying=true
    if self.parent then self.parent:Remove(self) end
    self:Clear(true); self.destroyed=true; expireInactiveDismissCaptures()
    self:Emit('Destroyed'); self._listeners={}; self._destroying=false
end
-- Event hooks (OnClick etc.) use normal inheritance. Listeners are independent and additive.
function Element:On(name,fn)
    assert(type(fn)=='function','listener must be a function')
    local list=self._listeners[name] or {}; self._listeners[name]=list
    list[#list+1]=fn; return self
end
function Element:Off(name,fn)
    local list=self._listeners[name]; if not list then return self end
    if not fn then self._listeners[name]=nil else for i=#list,1,-1 do if list[i]==fn then table.remove(list,i) end end end
    return self
end
local Event={}; Event.__index=Event
function Event:StopPropagation() self.stopped=true end
function Event:PreventDefault() self.defaultPrevented=true end
function Element:Emit(name,data,bubble)
    local e=setmetatable(copy(data),Event); e.name=name; e.target=self
    local path={self}; if bubble then local p=self.parent; while p do path[#path+1]=p; p=p.parent end end
    for _,node in ipairs(path) do
        if not node.destroyed or name=='Destroyed' then
            e.currentTarget=node
            local hook=node['On'..name]; if hook then hook(node,e) end
            for _,fn in ipairs(array(node._listeners[name] or {})) do fn(node,e) end
        end
        if e.stopped then break end
    end
    if not e.defaultPrevented and not self.destroyed then local action=self['Default'..name]; if action then action(self,e) end end
    return e
end
function Element:OnAdded(e) end
function Element:OnRemoved(e) end
function Element:OnDestroyed(e) end
function Element:OnPointerDown(e) end
function Element:OnPointerUp(e) end
function Element:OnPointerMove(e) end
function Element:OnPointerEnter(e) end
function Element:OnPointerLeave(e) end
function Element:OnClick(e) end
function Element:OnFocus(e) end
function Element:OnBlur(e) end
function Element:OnKeyDown(e) end
function Element:OnTextInput(e) end
function Element:OnWheel(e) end
function Element:MeasureContent(ctx,w,h) return 0,0 end
function Element:Draw(ctx) ctx:Box(self.bounds,self.style) end
function Element:DrawOverlay(ctx) end
-- Contextual dismissal hook. Elements opt in with dismissible=true and override this.
function Element:Dismiss() return false end

---@class LunarUIPanel : LunarUIElement
local Panel=Element:Extend('LunarUIPanel')
function Panel:Init(o) Element.Init(self,o) end
function Panel:Row(o) o=copy(o); o.style=merge(o.style,{direction='row'}); return self:Add(Panel(o)) end
function Panel:Column(o) o=copy(o); o.style=merge(o.style,{direction='column'}); return self:Add(Panel(o)) end
function Panel:Panel(o) return self:Add(Panel(o)) end

-- Layout. A measure pass produces intrinsic sizes; arrange distributes available space.
-- Flex basis is the outer box (excluding margin); width/height include padding.
local measure,arrange
local function childMetrics(child,ctx,w,h,row)
    local s=child.style; local cw,ch=measure(child,ctx,w,h); local m=edges(s.margin)
    local available; if row then available=w else available=h end; local axis=row and 'width' or 'height'
    local basis=bound(resolve(s.flexBasis,available) or (row and cw or ch),s,axis,available)
    return {el=child,s=s,m=m,main=basis,basis=basis,cross=row and ch or cw,
        before=row and m.left or m.top,after=row and m.right or m.bottom,
        crossBefore=row and m.top or m.left,crossAfter=row and m.bottom or m.right}
end
local function linesFor(el,ctx,w,h)
    local s=el.style; local row=s.direction=='row'; local limit; if row then limit=w else limit=h end
    local gap=s.gap or 0; local lines={}; local line={items={},main=0,cross=0}
    for _,child in ipairs(el.children) do
        if child.visible and not child.destroyed and child.style.position~='absolute' then
            local i=childMetrics(child,ctx,w,h,row); local outer=i.main+i.before+i.after
            local extra=#line.items>0 and gap or 0
            if s.wrap and limit and #line.items>0 and line.main+extra+outer>limit then
                lines[#lines+1]=line; line={items={},main=0,cross=0}; extra=0
            end
            line.items[#line.items+1]=i; line.main=line.main+extra+outer
            line.cross=max(line.cross,i.cross+i.crossBefore+i.crossAfter)
        end
    end
    if #line.items>0 then lines[#lines+1]=line end
    return lines,row
end
measure=function(el,ctx,aw,ah,forceW,forceH)
    local s=el.style; local p=edges(s.padding)
    local w=forceW or resolve(s.width,aw); local h=forceH or resolve(s.height,ah)
    local iw=w and max(0,w-p.left-p.right) or nil
    local ih=h and max(0,h-p.top-p.bottom) or nil
    local mw,mh=el:MeasureContent(ctx,iw,ih)
    if not el._isScrollView then
        local lines,row=linesFor(el,ctx,iw,ih); local main,cross=0,0
        for _,line in ipairs(lines) do main=max(main,line.main); cross=cross+line.cross end
        cross=cross+max(0,#lines-1)*(s.lineGap or s.gap or 0)
        mw=max(mw,row and main or cross); mh=max(mh,row and cross or main)
    end
    return bound(w or mw+p.left+p.right,s,'width',aw),bound(h or mh+p.top+p.bottom,s,'height',ah)
end
local function distribute(line,available,gap,row)
    local free=available-line.main; local grow=free>0
    if math.abs(free)<0.001 then return end
    local active=array(line.items); local axis=row and 'width' or 'height'
    -- Reallocate space when items hit min/max bounds.
    for _=1,#line.items+1 do
        local total=0
        for _,i in ipairs(active) do i.weight=max(0,grow and (i.s.flexGrow or 0) or (i.s.flexShrink or 1)*i.basis); total=total+i.weight end
        if total<=0 or math.abs(free)<0.001 then break end
        local rest,used={},0
        for _,i in ipairs(active) do
            local proposed=i.main+free*i.weight/total; local actual=bound(proposed,i.s,axis,available)
            used=used+actual-i.main; i.main=actual
            if math.abs(actual-proposed)<0.001 and i.weight>0 then rest[#rest+1]=i end
        end
        free=free-used; active=rest
    end
    line.main=max(0,#line.items-1)*gap
    for _,i in ipairs(line.items) do line.main=line.main+i.main+i.before+i.after end
end
local function placement(mode,free,count,gap)
    free=max(0,free)
    if mode=='center' then return free/2,gap end
    if mode=='end' or mode=='flex-end' then return free,gap end
    if mode=='space-between' and count>1 then return 0,gap+free/(count-1) end
    if mode=='space-around' and count>0 then return free/(2*count),gap+free/count end
    if mode=='space-evenly' then return free/(count+1),gap+free/(count+1) end
    return 0,gap
end
arrange=function(el,ctx,r)
    el.bounds=r; local s=el.style; local inner=inset(r,edges(s.padding)); el.contentBounds=inner
    local isScroll=el._isScrollView==true
    local layoutInner=isScroll and rect(inner.x,inner.y,max(0,inner.width-8),inner.height) or inner
    local lines,row=linesFor(el,ctx,layoutInner.width,layoutInner.height)
    local mainSize=row and layoutInner.width or layoutInner.height; local crossSize=row and layoutInner.height or layoutInner.width
    local gap=s.gap or 0; local lineGap=s.lineGap or gap
    local totalContentMain=0
    for _,line in ipairs(lines) do
        distribute(line,isScroll and not row and 1e9 or mainSize,gap,row)
        totalContentMain=max(totalContentMain,line.main)
        -- Re-measure auto cross sizes with the allocated main size (e.g. wrapped text).
        line.cross=0
        for _,i in ipairs(line.items) do
            local fw,fh=nil,nil; if row then fw=i.main else fh=i.main end
            local cw,ch=measure(i.el,ctx,layoutInner.width,layoutInner.height,fw,fh)
            i.cross=row and ch or cw; line.cross=max(line.cross,i.cross+i.crossBefore+i.crossAfter)
        end
    end
    local scrollOffsetY=0
    if isScroll and not row then
        el.maxScrollY=max(0,totalContentMain-layoutInner.height)
        el.scrollY=clamp(el.scrollY or 0,0,el.maxScrollY)
        scrollOffsetY=el.scrollY
    end
    if #lines==1 and not s.wrap then lines[1].cross=crossSize end
    local totalCross=max(0,#lines-1)*lineGap
    for _,line in ipairs(lines) do totalCross=totalCross+line.cross end
    if s.alignContent=='stretch' and #lines>0 and crossSize>totalCross then
        local add=(crossSize-totalCross)/#lines; for _,line in ipairs(lines) do line.cross=line.cross+add end; totalCross=crossSize
    end
    local crossCursor,crossGap=placement(s.alignContent,crossSize-totalCross,#lines,lineGap)
    for _,line in ipairs(lines) do
        local cursor,step=placement(s.justifyContent,isScroll and not row and 0 or (mainSize-line.main),#line.items,gap)
        for _,i in ipairs(line.items) do
            local alignment=i.s.alignSelf or s.alignItems; local axis=row and 'height' or 'width'
            local room=max(0,line.cross-i.crossBefore-i.crossAfter); local size=i.cross
            if alignment=='stretch' and resolve(i.s[axis],crossSize)==nil then size=room end
            size=bound(size,i.s,axis,crossSize)
            local offset=i.crossBefore
            if alignment=='center' then offset=offset+(room-size)/2 elseif alignment=='end' or alignment=='flex-end' then offset=offset+room-size end
            local a=cursor+i.before; local b=crossCursor+offset
            local x,y,w,h
            if row then x,y,w,h=layoutInner.x+a,layoutInner.y+b,i.main,size else x,y,w,h=layoutInner.x+b,layoutInner.y+a-scrollOffsetY,size,i.main end
            x=x+(resolve(i.s.left,layoutInner.width) or -(resolve(i.s.right,layoutInner.width) or 0))
            y=y+(resolve(i.s.top,layoutInner.height) or -(resolve(i.s.bottom,layoutInner.height) or 0))
            arrange(i.el,ctx,rect(x,y,w,h)); cursor=cursor+i.before+i.main+i.after+step
        end
        crossCursor=crossCursor+line.cross+crossGap
    end
    for _,child in ipairs(el.children) do
        if child.visible and not child.destroyed and child.style.position=='absolute' then
            local cs=child.style; local w,h=measure(child,ctx,inner.width,inner.height)
            local l,t=resolve(cs.left,inner.width),resolve(cs.top,inner.height)
            local rr,b=resolve(cs.right,inner.width),resolve(cs.bottom,inner.height)
            if l and rr and resolve(cs.width,inner.width)==nil then w=bound(inner.width-l-rr,cs,'width',inner.width) end
            if t and b and resolve(cs.height,inner.height)==nil then h=bound(inner.height-t-b,cs,'height',inner.height) end
            arrange(child,ctx,rect(inner.x+(l or (rr and inner.width-rr-w) or 0),inner.y+(t or (b and inner.height-b-h) or 0),w,h))
        end
    end
end

-- Raylib binding adapter. This is the only place that knows host drawing names.
-- No BeginDrawing/EndDrawing; the host already owns the overlay pass.
-- Calls Screen.Draw with plain numbers & {r,g,b,a} tables to avoid per-draw userdata boxing.
function UI.Raylib(screen,types)
    screen=screen or assert(Screen,'Screen binding unavailable'); types=types or _G
    local d=assert(screen.Draw,'Screen.Draw unavailable')
    if d.Rect then
        return {
            fill=function(r,c) d.Rect(r.x,r.y,r.width,r.height,c) end,
            border=function(r,w,c) d.RectLines(r.x,r.y,r.width,r.height,w,c) end,
            text=function(str,x,y,size,c) d.Text(str,floor(x),floor(y),floor(size),c) end,
            measure=function(str,size) return d.MeasureText(str,floor(size)) end,
            image=d.Texture and function(spec,r,c) d.Texture(spec,r.x,r.y,r.width,r.height,c) end or nil,
            clipStack = (d.PushScissor ~= nil and d.PopScissor ~= nil),
            clip=function(r) local x,y=floor(r.x),floor(r.y); local w,h=max(0,math.ceil(r.x+r.width)-x),max(0,math.ceil(r.y+r.height)-y); if d.PushScissor then return d.PushScissor(x,y,w,h) end; d.BeginScissor(x,y,w,h); return w>0 and h>0 end,
            unclip=function() if d.PopScissor then d.PopScissor() else d.EndScissor() end end,
        }
    end
    local function R(r) return types.Rectangle(r.x,r.y,r.width,r.height) end
    local function C(c) if type(c)=='table' and c.r then return types.Color(c.r,c.g,c.b,c.a or 255) end; return c end
    return {
        fill=function(r,c) d.RectangleRec(R(r),C(c)) end,
        border=function(r,w,c) d.RectangleLinesEx(R(r),w,C(c)) end,
        text=function(str,x,y,size,c) d.Text(str,floor(x),floor(y),floor(size),C(c)) end,
        measure=function(str,size) return d.MeasureText(str,floor(size)) end,
        clip=function(r) local x,y=floor(r.x),floor(r.y); d.BeginScissorMode(x,y,max(0,math.ceil(r.x+r.width)-x),max(0,math.ceil(r.y+r.height)-y)) end,
        unclip=function() d.EndScissorMode() end,
    }
end

local Context=class('LunarUIContext')
function Context:Init(o)
    self.draw=o.renderer or UI.Raylib(o.screen,o.types); self.hover=nil; self.capture=nil; self.focus=nil
    self.mouseX=0; self.mouseY=0; self.down=false; self._clip=nil
    self.dismissCaptures=o.dismissCaptures
    self.suppressFrameText=o.suppressFrameText
    self.isConsoleCloseToggleActive=o.isConsoleCloseToggleActive
end
function Context:Box(r,s)
    if s.background then self.draw.fill(r,s.background) end
    if s.borderColor and (s.borderWidth or 0)>0 then self.draw.border(r,s.borderWidth,s.borderColor) end
end
function Context:Text(str,r,s,align)
    str=tostring(str or ''); local size=s.fontSize or 16; local w=self.draw.measure(str,size)
    local x=r.x; if align=='center' then x=x+(r.width-w)/2 elseif align=='end' then x=x+r.width-w end
    self.draw.text(str,x,r.y+(r.height-size)/2,size,s.color or T.text)
end
function Context:WithClip(r,fn,...)
    local old=self._clip
    local nextClip
    if not old then
        nextClip=r
    elseif r.x>=old.x and r.y>=old.y and r.x+r.width<=old.x+old.width and r.y+r.height<=old.y+old.height then
        nextClip=r
    else
        nextClip=intersect(old,r)
    end
    if nextClip.width<=0 or nextClip.height<=0 then return end
    -- Skip redundant GPU scissor transitions when the effective clip matches the active clip
    if old and old.x==nextClip.x and old.y==nextClip.y and old.width==nextClip.width and old.height==nextClip.height then
        fn(...)
        return
    end
    local stacked = self.draw.clipStack == true
    if not stacked and old then self.draw.unclip() end
    local pushed=self.draw.clip(nextClip)
    self._clip=nextClip
    local ok,err
    if pushed~=false then
        ok,err=pcall(fn,...)
    else
        ok=true
    end
    self.draw.unclip(); self._clip=old
    if not stacked and old then self.draw.clip(old) end
    if not ok then error(err,0) end
end
function Context:Layout(roots,viewport)
    for _,root in ipairs(roots) do
        assert(root:IsA(Panel) and not root.parent,'screen roots must be detached LunarUIPanels')
        if root.visible and not root.destroyed then
            local s=root.style; local w,h=measure(root,self,viewport.width,viewport.height)
            local l,t=resolve(s.left,viewport.width),resolve(s.top,viewport.height)
            local rr,b=resolve(s.right,viewport.width),resolve(s.bottom,viewport.height)
            if l and rr and resolve(s.width,viewport.width)==nil then w=bound(viewport.width-l-rr,s,'width',viewport.width) end
            if t and b and resolve(s.height,viewport.height)==nil then h=bound(viewport.height-t-b,s,'height',viewport.height) end
            local rx
            if l~=nil then rx=viewport.x+l
            elseif rr~=nil then rx=viewport.x+viewport.width-rr-w
            elseif s.alignX=='center' then rx=viewport.x+math.floor((viewport.width-w)*0.5)
            elseif s.alignX=='right' or s.alignX=='end' then rx=viewport.x+viewport.width-w
            else rx=viewport.x end
            local ry
            if t~=nil then ry=viewport.y+t
            elseif b~=nil then ry=viewport.y+viewport.height-b-h
            elseif s.alignY=='center' then ry=viewport.y+math.floor((viewport.height-h)*0.5)
            elseif s.alignY=='bottom' or s.alignY=='end' then ry=viewport.y+viewport.height-h
            else ry=viewport.y end
            arrange(root,self,rect(rx,ry,w,h))
        end
    end
end
local function sortedChildren(el)
    local children=el.children
    local count=#children
    if count<=1 then return children end
    local version=UI._layoutVersion
    if el._sortedVersion==version and el._sortedCount==count then return el._sortedList end
    local list={}
    for i=1,count do list[i]=children[i] end
    -- Stable insertion sort by zIndex; children counts are small and this
    -- avoids per-frame decorated tables and table.sort comparator closures.
    for i=2,count do
        local value=list[i]
        local valueZ=value.style.zIndex or 0
        local j=i-1
        while j>=1 do
            local other=list[j]
            if (other.style.zIndex or 0)<=valueZ then break end
            list[j+1]=other
            j=j-1
        end
        list[j+1]=value
    end
    el._sortedVersion=version
    el._sortedCount=count
    el._sortedList=list
    return list
end
function Context:_SortedRoots(roots)
    local count=#roots
    if count<=1 then return roots end
    local version=UI._layoutVersion
    local cache=self._rootOrderCache
    if cache and cache.version==version and cache.count==count then
        local source=cache.source
        local same=true
        for i=1,count do if source[i]~=roots[i] then same=false; break end end
        if same then return cache.list end
    end
    local source={}
    local list={}
    for i=1,count do local el=roots[i]; source[i]=el; list[i]=el end
    for i=2,count do
        local value=list[i]
        local valueZ=value.style.zIndex or 0
        local j=i-1
        while j>=1 do
            local other=list[j]
            if (other.style.zIndex or 0)<=valueZ then break end
            list[j+1]=other
            j=j-1
        end
        list[j+1]=value
    end
    self._rootOrderCache={version=version,count=count,source=source,list=list}
    return list
end
-- Dismissal is contextual: close exactly one topmost visible dismissible layer.
-- Traversal mirrors draw order (roots by zIndex, children after their parent), so the
-- last dismissible element found is the one the user perceives as topmost. This also
-- handles nested dialogs and leaves non-dismissible screens (main menu, loading, pause
-- fallback) untouched.
local function collectDismissible(el,out)
    if not el or el.destroyed or not el.visible or not el.enabled then return end
    if el.dismissible and el.Dismiss then out[#out+1]=el end
    local children=sortedChildren(el)
    for i=1,#children do collectDismissible(children[i],out) end
end
function Context:DismissTop(roots)
    local ordered=self:_SortedRoots(roots); local candidates={}
    for i=1,#ordered do collectDismissible(ordered[i],candidates) end
    -- Draw order puts later candidates on top; try topmost first. Dismiss returns true
    -- when it handled the intent (a Window does even if Closing vetoes the close). A
    -- dismissible element whose Dismiss is a no-op returns false and falls through
    -- instead of swallowing every future dismiss press.
    for i=#candidates,1,-1 do
        if candidates[i]:Dismiss()==true then return true end
    end
    return false
end
-- Captures (e.g. key-rebind listening) own the intent before any layer is closed.
function Context:TryDismissCaptures()
    return self.dismissCaptures ~= nil and self.dismissCaptures() == true
end
local function hit(el,x,y,clip)
    if not el.visible or not el.enabled or el.destroyed or (clip and not contains(clip,x,y)) then return end
    local nextClip=el.style.overflow=='hidden' and intersect(clip,el.contentBounds) or clip
    local children=sortedChildren(el)
    for i=#children,1,-1 do local found=hit(children[i],x,y,nextClip); if found then return found end end
    if el.pointerEvents and contains(el.bounds,x,y) then return el end
end
function Context:HitTest(roots,x,y,viewport)
    local ordered=self:_SortedRoots(roots)
    for i=#ordered,1,-1 do local el=hit(ordered[i],x,y,viewport); if el then return el end end
end
local function active(el,roots)
    if not el then return false end
    while el do
        if el.destroyed or not el.visible or not el.enabled then return false end
        if not el.parent then for _,root in ipairs(roots) do if root==el then return true end end; return false end
        el=el.parent
    end
end
function Context:SetFocus(el)
    if self.focus==el then return end
    local old=self.focus; self.focus=nil
    if old then old.focused=false; old:Emit('Blur',{context=self}) end
    if el and not el.destroyed then self.focus=el; el.focused=true; el:Emit('Focus',{context=self}) end
end
function Context:CancelPointer()
    local data={x=self.mouseX,y=self.mouseY,dx=0,dy=0,context=self}
    if self.capture then
        local captured=self.capture; self.capture=nil
        captured.pressed=false
        if not captured.destroyed then captured:Emit('PointerCancel',data) end
    end
    if self.hover then
        local hovered=self.hover; self.hover=nil
        hovered.hovered=false
        if not hovered.destroyed then hovered:Emit('PointerLeave',data) end
    end
    self.down=false
end
local function primaryKey(key)
    return key and (key:match('([^+]+)$') or key):lower()
end

function Context:Update(roots,viewport,input)
    input=input or {}
    self.viewport=viewport
    if self.focus and not active(self.focus,roots) then self:SetFocus(nil) end
    if self.capture and not active(self.capture,roots) then self.capture.pressed=false; self.capture:Emit('PointerCancel',{x=self.mouseX,y=self.mouseY,dx=0,dy=0,context=self}); self.capture=nil end

    -- Contextual dismissal is part of this same input pass. A mouse dismiss is resolved
    -- before hit-testing so it cannot press the layer it closes. Key dismiss is resolved
    -- after pointer focus updates and before text/keys so the current focus is authoritative.
    local dismiss=input.dismiss
    local pointerDismiss=dismiss and dismiss.pressed==true and dismiss.pointer==true
    local dismissHandled=false
    local dismissReserved=false
    local pointerBlocked=false
    if pointerDismiss then
        if self:TryDismissCaptures() or self:DismissTop(roots) then
            dismissHandled=true; dismissReserved=true; pointerBlocked=true
            self:CancelPointer()
        end
    end

    local target=nil
    local wheelOwned=false
    local pointerPress=false
    if pointerBlocked or input.pointerActive==false then
        self:CancelPointer()
    else
        local x,y=input.x or self.mouseX,input.y or self.mouseY
        local down=input.down; if down==nil then down=self.down end
        local pressed=input.pressed; if pressed==nil then pressed=down and not self.down end
        local released=input.released; if released==nil then released=not down and self.down end
        local data={x=x,y=y,dx=x-self.mouseX,dy=y-self.mouseY,context=self}
        self.mouseX,self.mouseY,self.down=x,y,down
        target=self:HitTest(roots,x,y,viewport)
        if self.hover~=target then
            if self.hover then self.hover.hovered=false; self.hover:Emit('PointerLeave',data) end
            self.hover=target; if target then target.hovered=true; target:Emit('PointerEnter',data) end
        end
        if pressed then
            local f=target; while f and not f.focusable do f=f.parent end
            self:SetFocus(f)
            if active(target,roots) then
                self.capture=target; target.pressed=true; target:Emit('PointerDown',data,true)
                pointerPress=true
            end
        end
        local moving=self.capture or target
        if active(moving,roots) and (data.dx~=0 or data.dy~=0) then moving:Emit('PointerMove',data,true) end
        if released then
            local captured=self.capture; self.capture=nil
            if captured then
                captured.pressed=false
                if active(captured,roots) then
                    local e=captured:Emit('PointerUp',data,true)
                    if not e.defaultPrevented and target==captured and active(captured,roots) then captured:Emit('Click',data,true) end
                end
            end
        end
        -- Wheel events bubble from the live hit target. Pointer capture only routes
        -- drag/release, and reaching a scroll limit does not pass input to gameplay.
        wheelOwned=active(target,roots) and true or false
        if wheelOwned and input.wheel and input.wheel~=0 then target:Emit('Wheel',merge(data,{delta=input.wheel}),true) end
    end

    local suppressKey=nil
    if dismiss and dismiss.pressed==true and not pointerDismiss then
        local editing=active(self.focus,roots) and self.focus.capturesTextInput==true
        if dismiss.wheel and wheelOwned then
            dismissReserved=true
        elseif self:TryDismissCaptures() then
            dismissHandled=true; dismissReserved=true; suppressKey=dismiss.key
        elseif editing and dismiss.protectText==true then
            dismissReserved=true
        else
            if self:DismissTop(roots) then dismissHandled=true; dismissReserved=true end
            -- The chord belongs to the dismiss intent even when no layer consumed it;
            -- the engine may pause/resume afterward. Do not also send it to a field.
            suppressKey=dismiss.key
        end
    end
    local suppressText=(suppressKey~=nil and dismiss.printable==true)
        or (self.suppressFrameText and self.suppressFrameText())
    local text=input.text
    if not suppressText and text and text~='' and active(self.focus,roots) then
        local graveReserved=dismissReserved and primaryKey(dismiss.key)=='grave'
        if input.consoleToggleGrave and not graveReserved and self.isConsoleCloseToggleActive
            and self.isConsoleCloseToggleActive() then
            -- Drop one character produced by Grave; keep the rest of the text queue.
            text=text:gsub('[`~]','',1)
        end
        if text~='' then self.focus:Emit('TextInput',{text=text,context=self},true) end
    end
    suppressKey=primaryKey(suppressKey)
    for _,key in ipairs(input.keys or {}) do
        if suppressKey~=nil and primaryKey(key)==suppressKey then
            -- The dismiss intent owns this key this frame.
        elseif active(self.focus,roots) then
            self.focus:Emit('KeyDown',{key=key,context=self},true)
        end
    end
    if self.focus and not active(self.focus,roots) then self:SetFocus(nil) end
    if self.capture and not active(self.capture,roots) then self.capture.pressed=false; self.capture:Emit('PointerCancel',{x=self.mouseX,y=self.mouseY,dx=0,dy=0,context=self}); self.capture=nil end
    local hasFocus=active(self.focus,roots)
    return {
        pointer=target~=nil or self.capture~=nil,
        pointerPress=pointerPress,
        keyboard=hasFocus,
        textInput=hasFocus and self.focus.capturesTextInput==true,
        wheelOwned=wheelOwned,
        wheelConsumed=wheelOwned and input.wheel~=nil and input.wheel~=0,
        dismiss=dismissHandled,
        dismissReserved=dismissReserved
    }
end
local render
local function renderChildren(el,ctx)
    local children=sortedChildren(el)
    for i=1,#children do
        local child=children[i]
        if child.parent==el then render(child,ctx) end
    end
end
render=function(el,ctx)
    if el.destroyed or not el.visible then return end
    local style=el.style
    local clip=ctx._clip
    local culled=false
    if clip and el.bounds then
        culled=not rectsOverlap(clip,el.bounds)
        -- Entire subtree is guaranteed invisible if this element is a leaf or clips its children
        if culled and (#el.children==0 or style.overflow=='hidden') then
            return
        end
    end
    if not culled then el:Draw(ctx) end
    if style.overflow=='hidden' then ctx:WithClip(el.contentBounds,renderChildren,el,ctx) else renderChildren(el,ctx) end
    if not culled then el:DrawOverlay(ctx) end
end
local function renderRoots(roots,ctx)
    local ordered=ctx:_SortedRoots(roots)
    for i=1,#ordered do render(ordered[i],ctx) end
end
function Context:Render(roots,viewport)
    -- Always clip to the requested viewport (C# ScissorStack elides full-viewport flushes automatically,
    -- while sub-viewports remain strictly GPU-clipped).
    self:WithClip(viewport,renderRoots,roots,self)
end
function Context:EnsureLayout(roots,viewport)
    -- Layout depends on the viewport and the identity and order of every root.
    local w,h,count=viewport.width,viewport.height,#roots
    local vx,vy=viewport.x or 0,viewport.y or 0
    local previous=self._layoutRoots
    local stale=self._layoutVer~=UI._layoutVersion or self._layoutW~=w
        or self._layoutH~=h or self._layoutX~=vx or self._layoutY~=vy
        or not previous or #previous~=count
    if not stale then
        for i=1,count do
            if previous[i]~=roots[i] then stale=true; break end
        end
    end
    if stale then
        local resized = self._layoutW ~= nil and (self._layoutW ~= w or self._layoutH ~= h)
        if resized then
            local evt = { width = w, height = h, prevWidth = self._layoutW, prevHeight = self._layoutH }
            for i=1,count do
                local r = roots[i]
                if r and not r.destroyed and r.Emit then r:Emit('ViewportResize', evt) end
            end
        end
        self:Layout(roots,viewport)
        self._layoutVer,self._layoutW,self._layoutH=UI._layoutVersion,w,h
        self._layoutX,self._layoutY=vx,vy
        local snapshot={}
        for i=1,count do snapshot[i]=roots[i] end
        self._layoutRoots=snapshot
    end
end
function Context:Input(roots,viewport,input)
    self:EnsureLayout(roots,viewport)
    local consumed=self:Update(roots,viewport,input)
    self:EnsureLayout(roots,viewport)
    return consumed
end
function Context:Frame(roots,viewport,input)
    local consumed=self:Input(roots,viewport,input)
    self:Render(roots,viewport)
    return consumed
end
UI.Context=Context

-- Built-in widgets. All share the same lifecycle, style, layout and events.
local function controlOptions(o,style,leaf,focus)
    o=copy(o); o.style=merge(style,o.style)
    if leaf then o.acceptsChildren=false end
    if o.focusable==nil then o.focusable=focus or false end
    return o
end
local function controlStyle() return {height=30,padding={x=8,y=4},background=T.control,borderColor=T.border,borderWidth=1,overflow='hidden'} end
local function textMeasure(self,ctx) return ctx.draw.measure(self.text or '',self.style.fontSize),self.style.fontSize+2 end
local function paintControl(self,ctx)
    local s=copy(self.style)
    if self.enabled then
        if self.pressed then s.background=s.activeBackground or T.active
        elseif self.hovered then s.background=s.hoverBackground or T.hover end
    end
    if self.focused then s.borderColor=s.focusColor or T.accent end
    ctx:Box(self.bounds,s)
end

---@class LunarUI.Label : LunarUIPanel
local Label=Panel:Extend('LunarUILabel')
function Label:Init(o)
    o=controlOptions(o,{},true); if o.pointerEvents==nil then o.pointerEvents=false end
    Panel.Init(self,o); self.text=o.text or ''; self.align=o.align or 'start'
end
function Label:SetText(v)
    v=tostring(v or '')
    if self.text~=v then
        self.text=v
        if not (self.style.width~=nil and self.style.height~=nil) then UI.InvalidateLayout() end
    end
    return self
end
Label.MeasureContent=textMeasure
function Label:Draw(ctx) Panel.Draw(self,ctx); ctx:Text(self.text,self.contentBounds,self.style,self.align) end

---@class LunarUI.Button : LunarUIPanel
local Button=Panel:Extend('LunarUIButton')
function Button:Init(o) Panel.Init(self,controlOptions(o,controlStyle(),false,true)); self.text=o.text or '' end
Button.SetText=Label.SetText; Button.MeasureContent=textMeasure
function Button:Draw(ctx) paintControl(self,ctx); if self.text~='' then ctx:Text(self.text,self.contentBounds,self.style,'center') end end
function Button:DefaultKeyDown(e) if e.key=='Enter' or e.key=='Space' then self:Emit('Click',{context=e.context,keyboard=true},true) end end

---@class LunarUI.Toggle : LunarUIPanel
local Toggle=Panel:Extend('LunarUIToggle')
function Toggle:Init(o) Panel.Init(self,controlOptions(o,controlStyle(),true,true)); self.text=o.text or ''; self.value=o.value==true end
Toggle.SetText=Label.SetText
function Toggle:MeasureContent(ctx) local w,h=textMeasure(self,ctx); return w+26,h end
function Toggle:SetValue(v,silent)
    v=not not v; local old=self.value; self.value=v
    if old~=v and not silent then self:Emit('Change',{value=v,previous=old}) end; return self
end
function Toggle:DefaultClick(e) self:SetValue(not self.value) end
Toggle.DefaultKeyDown=Button.DefaultKeyDown
function Toggle:Draw(ctx)
    paintControl(self,ctx); local r=self.contentBounds; local n=min(18,r.height,r.width); local box=rect(r.x,r.y+(r.height-n)/2,n,n)
    ctx:Box(box,{background=self.value and T.accent or T.input,borderColor=T.border,borderWidth=1})
    if self.value then ctx:Text('x',box,{fontSize=min(16,n),color=T.input},'center') end
    ctx:Text(self.text,rect(r.x+n+8,r.y,r.width-n-8,r.height),self.style)
end

---@class LunarUI.Slider : LunarUIPanel
local Slider=Panel:Extend('LunarUISlider')
function Slider:Init(o)
    Panel.Init(self,controlOptions(o,controlStyle(),true,true)); self.min=o.min or 0; self.max=o.max or 1
    assert(self.max>=self.min,'slider max must be >= min'); self.step=o.step or 0; self.value=self.min; self:SetValue(o.value or self.min,true)
end
function Slider:MeasureContent(ctx) return 120,20 end
function Slider:SetValue(v,silent)
    if self.step>0 then v=self.min+floor((v-self.min)/self.step+0.5)*self.step end
    local old=self.value; self.value=clamp(v,self.min,self.max)
    if old~=self.value and not silent then self:Emit('Change',{value=self.value,previous=old}) end; return self
end
function Slider:_FromPointer(e)
    local r=self.contentBounds; local f=clamp((e.x-r.x)/max(1,r.width),0,1); self:SetValue(self.min+f*(self.max-self.min))
end
function Slider:DefaultPointerDown(e) self:_FromPointer(e) end
function Slider:DefaultPointerMove(e) if self.pressed then self:_FromPointer(e) end end
function Slider:DefaultKeyDown(e)
    local step=self.step>0 and self.step or (self.max-self.min)/100
    if e.key=='Left' or e.key=='Down' then self:SetValue(self.value-step) elseif e.key=='Right' or e.key=='Up' then self:SetValue(self.value+step) end
end
function Slider:Draw(ctx)
    paintControl(self,ctx); local r=self.contentBounds; local f=(self.value-self.min)/max(0.000001,self.max-self.min)
    local track=rect(r.x,r.y+r.height/2-2,r.width,4); ctx.draw.fill(track,T.input)
    ctx.draw.fill(rect(track.x,track.y,track.width*f,track.height),T.accent)
    ctx.draw.fill(rect(clamp(r.x+r.width*f-4,r.x,max(r.x,r.x+r.width-8)),r.y,min(8,r.width),r.height),T.accent)
end

---@class LunarUI.Input : LunarUIPanel
local Input=Panel:Extend('LunarUIInput')
local function previousChar(s,p)
    if p<=0 then return 0 end
    local i=p; while i>1 and s:byte(i)>=128 and s:byte(i)<192 do i=i-1 end; return i-1
end
local function nextChar(s,p)
    if p>=#s then return #s end
    local i=p+2; while i<=#s and s:byte(i)>=128 and s:byte(i)<192 do i=i+1 end; return i-1
end
function Input:Init(o)
    local defaults=controlStyle(); defaults.background=T.input
    Panel.Init(self,controlOptions(o,defaults,true,true)); self.capturesTextInput=true; self.text=tostring(o.text or ''); self.placeholder=o.placeholder or ''
    self.cursor=#self.text; self.history={}; self.historyEnabled=o.historyEnabled==true; self.historyLimit=o.historyLimit or 10; self.historyIndex=nil; self._scrollX=0
end
function Input:MeasureContent(ctx) return 120,self.style.fontSize+4 end
function Input:SetText(v,silent)
    local old=self.text; self.text=tostring(v or ''); self.cursor=#self.text
    if self.text~=old and not silent then self:Emit('Change',{value=self.text,previous=old}) end; return self
end
function Input:_Edit(text,cursor)
    local old=self.text; self.text=text; self.cursor=cursor
    if old~=text then self:Emit('Change',{value=text,previous=old}) end
end
function Input:DefaultTextInput(e)
    local s=e.text:gsub('[\r\n]',''); local p=clamp(self.cursor,0,#self.text)
    self:_Edit(self.text:sub(1,p)..s..self.text:sub(p+1),p+#s)
end
function Input:DefaultPointerDown(e)
    local r=self.contentBounds; local x=e.x-r.x+self._scrollX; local p=0
    while p<#self.text do local n=nextChar(self.text,p); if x<(e.context.draw.measure(self.text:sub(1,p),self.style.fontSize)+e.context.draw.measure(self.text:sub(1,n),self.style.fontSize))/2 then break end; p=n end
    self.cursor=p
end
function Input:Submit()
    if self.historyEnabled and self.text~='' and self.history[#self.history]~=self.text then
        self.history[#self.history+1]=self.text; while #self.history>max(0,self.historyLimit) do table.remove(self.history,1) end
    end
    self.historyIndex=nil; self:Emit('Submit',{value=self.text}); return self
end
function Input:DefaultKeyDown(e)
    local k,p=e.key,clamp(self.cursor,0,#self.text)
    if k=='Left' then self.cursor=previousChar(self.text,p)
    elseif k=='Right' then self.cursor=nextChar(self.text,p)
    elseif k=='Home' then self.cursor=0 elseif k=='End' then self.cursor=#self.text
    elseif k=='Backspace' and p>0 then local q=previousChar(self.text,p); self:_Edit(self.text:sub(1,q)..self.text:sub(p+1),q)
    elseif k=='Delete' and p<#self.text then self:_Edit(self.text:sub(1,p)..self.text:sub(nextChar(self.text,p)+1),p)
    elseif k=='Enter' then self:Submit()
    elseif k=='Escape' then e.context:SetFocus(nil)
    elseif self.historyEnabled and #self.history>0 and (k=='Up' or k=='Down') then
        if not self.historyIndex then self._historyDraft=self.text; self.historyIndex=#self.history+1 end
        self.historyIndex=clamp(self.historyIndex+(k=='Up' and -1 or 1),1,#self.history+1)
        self:SetText(self.history[self.historyIndex] or self._historyDraft or '')
        self:Emit(k=='Up' and 'HistoryPrevious' or 'HistoryNext',{value=self.text})
    end
end
function Input:Draw(ctx)
    paintControl(self,ctx); local r=self.contentBounds; local size=self.style.fontSize
    self.cursor=clamp(self.cursor,0,#self.text)
    local caret=ctx.draw.measure(self.text:sub(1,self.cursor),size)
    if self.focused then self._scrollX=clamp(self._scrollX,max(0,caret-r.width+2),max(0,caret)) else self._scrollX=0 end
    ctx:WithClip(r,function()
        local s=self.style; local value=self.text
        if value=='' and not self.focused then value=self.placeholder; s=merge(s,{color=T.muted}) end
        ctx:Text(value,rect(r.x-self._scrollX,r.y,r.width+self._scrollX,r.height),s)
        if self.focused then ctx.draw.fill(rect(r.x+caret-self._scrollX,r.y+(r.height-size)/2,1,size),T.accent) end
    end)
end

-- Read-only log / multiline text view with wrapping and wheel scrolling.
---@class LunarUI.TextBox : LunarUIPanel
local TextBox=Panel:Extend('LunarUITextBox')
local function splitLines(text)
    local r={}; for line in (tostring(text or '')..'\n'):gmatch('(.-)\n') do r[#r+1]=line end; return r
end
function TextBox:Init(o)
    local s=controlStyle(); s.height=100; s.background=T.input
    Panel.Init(self,controlOptions(o,s,true,false)); self.lines=splitLines(o.text); self.wordWrap=o.wordWrap~=false; self.scroll=0; self._bottom=false; self._rev=1; self._wrapCache=nil; self.maxLines=o.maxLines
    if self.maxLines then self:TrimLines(self.maxLines) end
end
function TextBox:MeasureContent(ctx) return 120,self.style.fontSize+4 end
function TextBox:TrimLines(maxLines)
    local limit=tonumber(maxLines)
    if not limit or limit<0 then return self end
    limit=floor(limit)
    local overflow=#self.lines-limit
    if overflow>0 then
        for _=1,overflow do table.remove(self.lines,1) end
        self._rev=self._rev+1
    end
    return self
end
function TextBox:SetMaxLines(maxLines)
    self.maxLines=maxLines
    if maxLines then self:TrimLines(maxLines) end
    return self
end
function TextBox:SetText(text) self.lines=splitLines(text); self.scroll=0; self._bottom=false; self._rev=self._rev+1; if self.maxLines then self:TrimLines(self.maxLines) end; return self end
function TextBox:AddText(...) for _,text in ipairs({...}) do for _,line in ipairs(splitLines(text)) do self.lines[#self.lines+1]=line end end; self._rev=self._rev+1; if self.maxLines then self:TrimLines(self.maxLines) end; return self end
function TextBox:ClearText() self.lines={}; self.scroll=0; self._bottom=false; self._rev=self._rev+1; return self end
function TextBox:SetWordWrap(v) if self.wordWrap~=v then self.wordWrap=v; self._rev=self._rev+1 end; return self end
function TextBox:ScrollToBottom() self._bottom=true; return self end
function TextBox:ScrollToTop() self._bottom=false; self.scroll=0; return self end
function TextBox:DefaultWheel(e) self._bottom=false; self.scroll=max(0,self.scroll-e.delta*(self.style.fontSize+4)*3) end
function TextBox:_VisualLines(ctx,width)
    if not self.wordWrap then return self.lines end
    local size=self.style.fontSize; local wKey=floor(width)
    local cache=self._wrapCache
    if cache and cache.rev==self._rev and cache.width==wKey and cache.size==size then return cache.lines end
    local result={}
    for _,line in ipairs(self.lines) do
        if line=='' then result[#result+1]='' else
            local start=0
            while start<#line do
                local p=start; local space=nil
                while p<#line do
                    local n=nextChar(line,p); if p>start and ctx.draw.measure(line:sub(start+1,n),size)>width then break end
                    if line:sub(p+1,n)==' ' then space=n end; p=n
                end
                if p<#line and space and space>start then p=space end
                result[#result+1]=line:sub(start+1,p); start=p
            end
        end
    end
    self._wrapCache={rev=self._rev,width=wKey,size=size,lines=result}
    return result
end
function TextBox:Draw(ctx)
    Panel.Draw(self,ctx); local r=self.contentBounds; local lines=self:_VisualLines(ctx,r.width); local h=self.style.fontSize+4
    local limit=max(0,#lines*h-r.height); if self._bottom then self.scroll=limit else self.scroll=clamp(self.scroll,0,limit) end
    ctx:WithClip(r,function()
        local first=floor(self.scroll/h)+1; local last=min(#lines,math.ceil((self.scroll+r.height)/h))
        for i=first,last do ctx:Text(lines[i],rect(r.x,r.y+(i-1)*h-self.scroll,r.width,h),self.style) end
    end)
end

-- A decorated panel is a Window, not a requirement for using a Panel.
---@class LunarUI.Window : LunarUIPanel
local Window=Panel:Extend('LunarUIWindow')
function Window:Init(o)
    local titleHeight=o.titleHeight or 26; local s=merge({width=320,height=240,background=T.panel,borderColor=T.border,borderWidth=1,overflow='hidden'},o.style)
    local p=edges(s.padding or 8); p.top=p.top+titleHeight; if o.resizable~=false then p.bottom=max(p.bottom,12); p.right=max(p.right,12) end; s.padding=p
    o=copy(o); o.style=s; Panel.Init(self,o)
    self.title=o.title or self.name or 'Window'; self.titleHeight=titleHeight; self.draggable=o.draggable~=false
    self.resizable=o.resizable~=false; self.closeable=o.closeable~=false; self._gesture=nil
    -- A Window is a floating layer, so the contextual dismiss intent closes it by default.
    self.dismissible=o.dismissible~=false
end
function Window:_TitleRect() local r=self.bounds; return rect(r.x,r.y,r.width,self.titleHeight) end
function Window:_CloseRect() local r=self:_TitleRect(); return rect(r.x+r.width-self.titleHeight,r.y,self.titleHeight,self.titleHeight) end
function Window:_ResizeRect() local r=self.bounds; return rect(r.x+r.width-12,r.y+r.height-12,12,12) end
local _windowZ=0
function Window:DefaultPointerDown(e)
    _windowZ=_windowZ+1
    local z=max(self.style.zIndex or 0,_windowZ)
    if self.style.zIndex~=z then self.style.zIndex=z; UI.InvalidateLayout() end
    local r=self.bounds
    if self.closeable and contains(self:_CloseRect(),e.x,e.y) then self._gesture='close'; return end
    if self.resizable and contains(self:_ResizeRect(),e.x,e.y) then self._gesture='resize'
    elseif self.draggable and contains(self:_TitleRect(),e.x,e.y) then self._gesture='drag' end
    if self._gesture then self._start={x=e.x,y=e.y,w=r.width,h=r.height,left=r.x,top=r.y} end
end
function Window:DefaultPointerMove(e)
    local g,a=self._gesture,self._start; if not self.pressed or not a then return end
    if g=='resize' then self:SetSize(max(resolve(self.style.minWidth,e.context.viewport.width) or 100,a.w+e.x-a.x),max(resolve(self.style.minHeight,e.context.viewport.height) or 60,a.h+e.y-a.y))
    elseif g=='drag' then
        -- Nested windows must be absolute-positioned to drag independently of flow.
        local origin=self.parent and self.parent.contentBounds or e.context.viewport
        if self.parent then self:SetStyle({position='absolute'}) end
        local nx=a.left-origin.x+e.x-a.x
        local ny=a.top-origin.y+e.y-a.y
        local keep=max(self.titleHeight,32)
        nx=clamp(nx,min(0,origin.width-a.w),max(0,origin.width-keep))
        ny=clamp(ny,0,max(0,origin.height-keep))
        self:SetPosition(nx,ny)
    end
end
function Window:DefaultPointerUp(e)
    local g=self._gesture; self._gesture=nil; self._start=nil
    if g=='resize' then self:Emit('Resized',{bounds=self.bounds,context=e.context})
    elseif g=='drag' then self:Emit('Dragged',{bounds=self.bounds,context=e.context})
    elseif g=='close' and contains(self:_CloseRect(),e.x,e.y) then self:Close() end
end
function Window:DefaultPointerCancel(e) self._gesture=nil; self._start=nil end
function Window:_CloseWithLifecycle(reason)
    local e=self:Emit('Closing',{reason=reason or 'close'})
    if e.defaultPrevented then return false end
    self:SetVisible(false); self:Emit('Closed'); return true
end
function Window:Close(reason)
    self:_CloseWithLifecycle(reason=='dismiss' and 'dismiss' or 'close')
    return self
end
-- closeable controls the title-bar X; dismissible controls the contextual dismiss
-- intent (Windows default to true). Overriding Close still receives reason='dismiss'.
function Window:Dismiss()
    if self.destroyed or not self.visible or self.dismissible==false then return false end
    self:Close('dismiss')
    return true
end
function Window:Draw(ctx)
    Panel.Draw(self,ctx); local r=self:_TitleRect(); ctx.draw.fill(r,T.control)
    ctx:Text(self.title,rect(r.x+8,r.y,r.width-16-(self.closeable and self.titleHeight or 0),r.height),self.style)
end
function Window:DrawOverlay(ctx)
    if self.closeable then ctx:Text('x',self:_CloseRect(),self.style,'center') end
    if self.resizable then ctx.draw.fill(self:_ResizeRect(),T.border) end
end

-- Editable multi-line code / text area with cursor navigation, indentation, scrolling, and clipboard paste.
---@class LunarUI.TextArea : LunarUIPanel
local TextArea=Panel:Extend('LunarUITextArea')
function TextArea:Init(o)
    local defaults=controlStyle(); defaults.height=160; defaults.background=T.input
    Panel.Init(self,controlOptions(o,defaults,true,true))
    self.capturesTextInput=true
    self.lines=splitLines(tostring(o.text or ''):gsub('\r\n','\n'):gsub('\r','\n'))
    if #self.lines==0 then self.lines={''} end
    self.row=#self.lines; self.col=#self.lines[self.row]
    self.scroll=0; self._revealCaret=false; self.showLineNumbers=o.showLineNumbers~=false; self.tabSpaces=o.tabSpaces or 2
end
function TextArea:MeasureContent(ctx) return 200,(self.style.fontSize+4)*4 end
function TextArea:GetText() return table.concat(self.lines,'\n') end
function TextArea:SetText(v,silent)
    local old=self:GetText()
    local normalized=tostring(v or ''):gsub('\r\n','\n'):gsub('\r','\n')
    self.lines=splitLines(normalized)
    if #self.lines==0 then self.lines={''} end
    self.row=clamp(self.row or 1,1,#self.lines)
    self.col=clamp(self.col or 0,0,#self.lines[self.row])
    self.scroll=0; self._revealCaret=false
    local nextText=self:GetText()
    if nextText~=old and not silent then self:Emit('Change',{value=nextText,previous=old}) end
    return self
end
function TextArea:_ClampCursor()
    if #self.lines==0 then self.lines={''} end
    self.row=clamp(self.row,1,#self.lines)
    self.col=clamp(self.col,0,#self.lines[self.row])
end
function TextArea:_InsertText(str)
    if not str or str=='' then return end
    self:_ClampCursor()
    local old=self:GetText()
    local clean=tostring(str):gsub('\r\n','\n'):gsub('\r','\n')
    local parts=splitLines(clean)
    local cur=self.lines[self.row]
    local before=cur:sub(1,self.col)
    local after=cur:sub(self.col+1)
    if #parts<=1 then
        local ins=parts[1] or ''
        self.lines[self.row]=before..ins..after
        self.col=self.col+#ins
    else
        self.lines[self.row]=before..parts[1]
        for i=2,#parts-1 do
            table.insert(self.lines,self.row+i-1,parts[i])
        end
        local last=parts[#parts]
        table.insert(self.lines,self.row+#parts-1,last..after)
        self.row=self.row+#parts-1
        self.col=#last
    end
    self._revealCaret=true
    local nextText=self:GetText()
    if nextText~=old then self:Emit('Change',{value=nextText,previous=old}) end
end
function TextArea:DefaultTextInput(e)
    self:_InsertText(e.text)
end
function TextArea:DefaultWheel(e)
    local lh=self.style.fontSize+4
    local maxScroll=max(0,#self.lines*lh-self.contentBounds.height)
    self.scroll=clamp(self.scroll-e.delta*lh*3,0,maxScroll)
    self._revealCaret=false
end
function TextArea:DefaultPointerDown(e)
    local r=self.contentBounds; local lh=self.style.fontSize+4
    local gutter=self.showLineNumbers and 34 or 0
    local clickedRow=clamp(floor((e.y-r.y+self.scroll)/lh)+1,1,#self.lines)
    self.row=clickedRow
    local line=self.lines[self.row]
    local x=max(0,e.x-(r.x+gutter)); local p=0
    while p<#line do
        local n=nextChar(line,p)
        if x<(e.context.draw.measure(line:sub(1,p),self.style.fontSize)+e.context.draw.measure(line:sub(1,n),self.style.fontSize))/2 then break end
        p=n
    end
    self.col=p
    self._revealCaret=true
end
function TextArea:DefaultKeyDown(e)
    self:_ClampCursor()
    local k=e.key; local line=self.lines[self.row]
    if k=='Left' then
        if self.col>0 then self.col=previousChar(line,self.col)
        elseif self.row>1 then self.row=self.row-1; self.col=#self.lines[self.row] end
        self._revealCaret=true
    elseif k=='Right' then
        if self.col<#line then self.col=nextChar(line,self.col)
        elseif self.row<#self.lines then self.row=self.row+1; self.col=0 end
        self._revealCaret=true
    elseif k=='Up' then
        if self.row>1 then self.row=self.row-1; self.col=min(self.col,#self.lines[self.row]) end
        self._revealCaret=true
    elseif k=='Down' then
        if self.row<#self.lines then self.row=self.row+1; self.col=min(self.col,#self.lines[self.row]) end
        self._revealCaret=true
    elseif k=='Home' then self.col=0; self._revealCaret=true
    elseif k=='End' then self.col=#line; self._revealCaret=true
    elseif k=='Enter' then self:_InsertText('\n')
    elseif k=='Tab' then self:_InsertText(string.rep(' ',max(1,self.tabSpaces)))
    elseif k=='Backspace' then
        if self.col>0 then
            local old=self:GetText(); local q=previousChar(line,self.col)
            self.lines[self.row]=line:sub(1,q)..line:sub(self.col+1); self.col=q
            self._revealCaret=true
            self:Emit('Change',{value=self:GetText(),previous=old})
        elseif self.row>1 then
            local old=self:GetText(); local prev=self.lines[self.row-1]
            self.lines[self.row-1]=prev..line; table.remove(self.lines,self.row)
            self.row=self.row-1; self.col=#prev
            self._revealCaret=true
            self:Emit('Change',{value=self:GetText(),previous=old})
        end
    elseif k=='Delete' then
        if self.col<#line then
            local old=self:GetText()
            self.lines[self.row]=line:sub(1,self.col)..line:sub(nextChar(line,self.col)+1)
            self._revealCaret=true
            self:Emit('Change',{value=self:GetText(),previous=old})
        elseif self.row<#self.lines then
            local old=self:GetText()
            self.lines[self.row]=line..self.lines[self.row+1]; table.remove(self.lines,self.row+1)
            self._revealCaret=true
            self:Emit('Change',{value=self:GetText(),previous=old})
        end
    elseif k=='Ctrl+V' then
        if Screen and Screen.GetClipboard then self:_InsertText(Screen.GetClipboard()) end
    elseif k=='Ctrl+C' then
        if Screen and Screen.SetClipboard then Screen.SetClipboard(self:GetText()) end
    elseif k=='Escape' then e.context:SetFocus(nil)
    end
end
function TextArea:Draw(ctx)
    paintControl(self,ctx); self:_ClampCursor()
    local r=self.contentBounds; local size=self.style.fontSize; local lh=size+4
    local gutter=self.showLineNumbers and 34 or 0
    local maxScroll=max(0,#self.lines*lh-r.height)
    if self.focused and self._revealCaret then
        local cy=(self.row-1)*lh
        if cy<self.scroll then self.scroll=cy
        elseif cy+lh>self.scroll+r.height then self.scroll=cy+lh-r.height end
        self._revealCaret=false
    end
    self.scroll=clamp(self.scroll,0,maxScroll)
    ctx:WithClip(r,function()
        if gutter>0 then ctx.draw.fill(rect(r.x,r.y,gutter-4,r.height),T.surface) end
        local y=r.y-self.scroll
        for i=1,#self.lines do
            if y+lh>=r.y and y<=r.y+r.height then
                if self.focused and i==self.row then ctx.draw.fill(rect(r.x+gutter,y,max(0,r.width-gutter),lh),T.hover) end
                if gutter>0 then ctx:Text(tostring(i),rect(r.x+2,y,gutter-8,lh),merge(self.style,{color=T.muted})) end
                ctx:Text(self.lines[i],rect(r.x+gutter,y,max(0,r.width-gutter),lh),self.style)
                if self.focused and i==self.row then
                    local caret=ctx.draw.measure(self.lines[i]:sub(1,self.col),size)
                    ctx.draw.fill(rect(r.x+gutter+caret,y+2,1,size),T.accent)
                end
            end
            y=y+lh
        end
    end)
end

-- Vertical scrollable container with clipped children, wheel scrolling, and scrollbar overlay.
---@class LunarUI.ScrollView : LunarUIPanel
local ScrollView=Panel:Extend('LunarUIScrollView')
function ScrollView:Init(o)
    o=controlOptions(o,{direction='column',overflow='hidden',gap=4,padding=4},false,false)
    Panel.Init(self,o)
    self._isScrollView=true
    self.scrollY=0
    self.maxScrollY=0
    self.scrollSpeed=o.scrollSpeed or 34
end
function ScrollView:ScrollToTop() self.scrollY=0; UI.InvalidateLayout(); return self end
function ScrollView:ScrollToBottom() self.scrollY=self.maxScrollY; UI.InvalidateLayout(); return self end
function ScrollView:OnWheel(e)
    if self.maxScrollY<=0 then return end
    local nextY=clamp((self.scrollY or 0)-e.delta*self.scrollSpeed,0,self.maxScrollY)
    if nextY~=self.scrollY then
        self.scrollY=nextY
        UI.InvalidateLayout()
        e:StopPropagation()
    end
end
function ScrollView:DrawOverlay(ctx)
    if (self.maxScrollY or 0)<=0 then return end
    local r=self.contentBounds
    if r.height<=8 or r.width<=10 then return end
    local trackW=6
    local trackX=r.x+r.width-trackW
    ctx.draw.fill(rect(trackX,r.y,trackW,r.height),T.input)
    local totalH=r.height+self.maxScrollY
    local thumbH=max(20,floor(r.height*(r.height/max(1,totalH))))
    local ratio=clamp(self.scrollY/max(1,self.maxScrollY),0,1)
    local thumbY=r.y+floor((r.height-thumbH)*ratio)
    ctx.draw.fill(rect(trackX,thumbY,trackW,thumbH),T.accent)
end

---@class LunarUI.Image : LunarUIElement
local Image=Element:Extend('LunarUIImage')
function Image:Init(o)
    o=copy(o); o.acceptsChildren=false; if o.pointerEvents==nil then o.pointerEvents=false end
    Element.Init(self,o)
    self.texture=o.texture or ''
    self.tint=o.tint
end
function Image:SetTexture(tex) self.texture=tex or ''; return self end
function Image:SetTint(c) self.tint=c; return self end
function Image:Draw(ctx)
    ctx:Box(self.bounds,self.style)
    if self.texture~='' and ctx.draw.image then
        ctx.draw.image(self.texture,self.contentBounds,self.tint or rgba(255,255,255,255))
    end
end

UI.Element=Element; UI.Panel=Panel; UI.Label=Label; UI.Image=Image; UI.Button=Button; UI.Toggle=Toggle; UI.Slider=Slider; UI.Input=Input; UI.TextBox=TextBox; UI.TextArea=TextArea; UI.Window=Window; UI.ScrollView=ScrollView
UI.LunarUIElement=Element; UI.LunarUIPanel=Panel
for name,widget in pairs({Label=Label,Image=Image,Button=Button,Toggle=Toggle,Slider=Slider,Input=Input,TextBox=TextBox,TextArea=TextArea,Window=Window,ScrollView=ScrollView}) do
    local cls=widget; Panel[name]=function(self,opts) return self:Add(cls(opts)) end
end
return UI
