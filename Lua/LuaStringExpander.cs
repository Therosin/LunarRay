// LuaStringExpander.cs - native ExpandString() used by Lua scripts
// MIT licence – 2026 Theros

using System.Text;
using MoonSharp.Interpreter;

namespace LunarRay.Lua;

/// <summary>
/// Native implementation of the global <c>ExpandString(template, substitutions)</c>
/// helper. Supports <c>$name</c> and <c>${name}</c> placeholders resolved from a
/// table or a Lua resolver function. Only string and number values are accepted;
/// unresolved placeholders (and <c>${name</c> without a closing brace) are left
/// exactly as written.
/// </summary>
internal static class LuaStringExpander
{
    public static string Expand(Script script, string template, DynValue? substitutions)
    {
        if (string.IsNullOrEmpty(template))
            return template ?? string.Empty;

        int length = template.Length;
        int i = 0;
        var builder = new StringBuilder(length);

        while (i < length)
        {
            char c = template[i];
            if (c == '$')
            {
                bool braced = i + 1 < length && template[i + 1] == '{';
                int keyStart = i + (braced ? 2 : 1);

                if (keyStart < length && IsKeyChar(template[keyStart]))
                {
                    int keyEnd = keyStart + 1;
                    while (keyEnd < length && IsKeyChar(template[keyEnd]))
                        keyEnd++;

                    bool hasClosingBrace = keyEnd < length && template[keyEnd] == '}';
                    string key = template.Substring(keyStart, keyEnd - keyStart);

                    if (braced && !hasClosingBrace)
                    {
                        // "${name" without a matching "}" is preserved verbatim.
                        builder.Append(template, i, keyEnd - i);
                        i = keyEnd;
                        continue;
                    }

                    int originalLength = braced ? keyEnd + 1 - i : keyEnd - i;
                    string original = template.Substring(i, originalLength);
                    builder.Append(Resolve(script, substitutions, key, original));

                    int next = braced ? keyEnd + 1 : keyEnd;
                    if (!braced && hasClosingBrace)
                    {
                        // "$name}" keeps the trailing brace outside the substitution.
                        builder.Append('}');
                        next = keyEnd + 1;
                    }

                    i = next;
                    continue;
                }
            }

            builder.Append(c);
            i++;
        }

        return builder.ToString();
    }

    private static string Resolve(Script script, DynValue? substitutions, string key, string original)
    {
        if (substitutions is null)
            return original;

        DynValue value;
        if (substitutions.Type is DataType.Function or DataType.ClrFunction)
        {
            value = script.Call(substitutions, key);
        }
        else if (substitutions.Type == DataType.Table && substitutions.Table is not null)
        {
            value = substitutions.Table.Get(key);
        }
        else
        {
            return original;
        }

        return value.Type switch
        {
            DataType.String => value.String,
            DataType.Number => value.ToPrintString(),
            _ => original,
        };
    }

    private static bool IsKeyChar(char c)
        => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_';
}
