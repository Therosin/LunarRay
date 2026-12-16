-- Run from the repository root: lua tests/lua/expand_string.lua
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path
require('common')

local function assertEq(actual, expected, label)
    assert(actual == expected, (label or 'ExpandString') .. ': expected ' .. string.format('%q', expected) .. ', got ' .. string.format('%q', actual))
end

-- $name and ${name}
assertEq(ExpandString('Hello $name', { name = 'World' }), 'Hello World')
assertEq(ExpandString('Hello ${name}!', { name = 'World' }), 'Hello World!')
assertEq(ExpandString('${a}${b}${c}', { a = 'A', b = 'B', c = 'C' }), 'ABC')

-- Numbers use tostring
assertEq(ExpandString('$a + $b = ${sum}', { a = 1, b = 2, sum = 3 }), '1 + 2 = 3')
assertEq(ExpandString('speed $speed m/s', { speed = 4.2 }), 'speed 4.2 m/s')

-- Missing keys keep their original text; non string/number values are ignored
assertEq(ExpandString('Hi $name, $missing!', { name = 'A' }), 'Hi A, $missing!')
assertEq(ExpandString('Hi ${missing}!', {}), 'Hi ${missing}!')
assertEq(ExpandString('$flag $tbl', { flag = true, tbl = {} }), '$flag $tbl')

-- Function substitutions
local calls = {}
local function resolver(key)
    calls[#calls + 1] = key
    if key == 'a' then return 'x' elseif key == 'b' then return 2 end
    return nil
end
assertEq(ExpandString('$a-${b}-$missing', resolver), 'x-2-$missing')
assertEq(table.concat(calls, ','), 'a,b,missing')

-- "${" without a closing "}" stays verbatim and does not call the resolver
calls = {}
assertEq(ExpandString('${name', { name = 'X' }), '${name')
assertEq(ExpandString('${name', resolver), '${name')
assertEq(#calls, 0)

-- Trailing "}" on the $name form remains literal
assertEq(ExpandString('$name}', { name = 'X' }), 'X}')
assertEq(ExpandString('$$name', { name = 'X' }), '$X')

print('expand string: ok')
