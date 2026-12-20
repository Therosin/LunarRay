using System.Linq;
using LunarRay;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LunarRay.Editor.Tests;

[LuaTableSchema("FixtureParent", "Fixture schema referencing another declared schema.")]
[LuaTableField("child", "FixtureChild", Optional = true, Nullable = true, Description = "Nested value.")]
internal static class FixtureParentSchema { }

[LuaTableSchema("FixtureChild", "Fixture child schema.")]
[LuaTableField("value", "number", Description = "A number.")]
internal static class FixtureChildSchema { }

[LuaTableSchema("DuplicateFixture", "First conflicting declaration.")]
[LuaTableField("value", "number")]
internal static class DuplicateFixtureA { }

[LuaTableSchema("DuplicateFixture", "Second conflicting declaration.")]
[LuaTableField("value", "string")]
internal static class DuplicateFixtureB { }

[LuaTableSchema("DuplicateFieldFixture", "Schema with a repeated field.")]
[LuaTableField("dup", "number")]
[LuaTableField("dup", "string")]
internal static class DuplicateFieldFixtureSchema { }

[LuaTableSchema("UnresolvedFixture", "Schema with a dangling type name.")]
[LuaTableField("missing", "MissingFixtureType")]
internal static class UnresolvedFixtureSchema { }

[LuaTableSchema("LowercaseRefFixture", "Schema with a misspelled lowercase type reference.")]
[LuaTableField("value", "raycastOptions")]
internal static class LowercaseRefFixtureSchema { }

[LuaTableSchema("EscapedLiteralFixture", "Quoted literals with escapes are values, not type names.")]
[LuaTableField("mode", "'it\\'s OK'|'fine'")]
internal static class EscapedLiteralFixtureSchema { }

[LuaTableSchema("NullableLiteralFixture", "Nullable union containing a quoted |nil.")]
[LuaTableField("mode", "'allow|nil'|'deny'", Nullable = true)]
internal static class NullableLiteralFixtureSchema { }

[LuaTableSchema("BlankNullableFixture", "Nullable field with a missing type.")]
[LuaTableField("broken", "", Nullable = true)]
internal static class BlankNullableFixtureSchema { }

[LuaTableSchema("CollisionFixtureUserdata", "Schema whose name collides with a userdata type.")]
[LuaTableField("value", "number")]
internal static class CollisionFixtureSchema { }

internal sealed class CollisionFixtureUserdata { }

internal static class CollisionFixtureHost
{
    [LuaBindingGroup("Fixture collision")]
    [LuaBindingType(typeof(CollisionFixtureUserdata))]
    public static void BindLua() { }
}

[LuaTableSchema("InheritedFixture", "Declared once on the base marker.")]
[LuaTableField("value", "number")]
internal class InheritedFixtureBaseSchema { }

internal sealed class InheritedFixtureSubSchema : InheritedFixtureBaseSchema { }

internal sealed class MemberReferenceFixture
{
    [LuaMember("Valid schema reference.", Returns = "FixtureChild")]
    public object? Child { get; set; }

    [LuaMember("Unresolved schema reference.", Returns = "MissingMemberSchema")]
    public object? Missing { get; set; }

    [LuaMember("Unresolved parameter schema.", Parameters = "opts?:MissingParameterSchema|nil")]
    public void SetOptions(object? opts = null) { }
}

internal static class MemberReferenceFixtureHost
{
    [LuaBindingGroup("Fixture member references")]
    [LuaBindingType(typeof(MemberReferenceFixture))]
    public static void BindLua() { }
}

[TestClass]
public sealed class BindingSchemaTests
{
    [TestMethod]
    public void CompositeMaterialsExposeTypedHostBindings()
    {
        var catalog = Bindings.Collect("host");
        Assert.AreEqual(0, catalog.Diagnostics.Length, string.Join(", ", catalog.Diagnostics));
        var group = catalog.Groups.Single(g => g.Title == "Composite materials");
        var create = group.Functions.Single(f => f.Name == "Materials.Create");
        Assert.AreEqual("CompositeMaterialOptions", create.Parameters.Single().Type);
        Assert.AreEqual("LuaCompositeMaterial", create.Returns);
        var key = group.Functions.Single(f => f.Name == "Materials.LayeredKey");
        Assert.AreEqual("LayeredMaterialOptions", key.Parameters[0].Type);
        Assert.IsTrue(key.Parameters[1].Optional);
        StringAssert.Contains(key.Parameters[1].Type, "'sides'");
        var options = catalog.Schemas.Single(s => s.Name == "CompositeMaterialOptions");
        Assert.AreEqual("albedo", options.Fields.Single(f => !f.Optional).Name);
        Assert.AreEqual("CompositeMaterialTint", options.Fields.Single(f => f.Name == "tint").Type);
        var tint = catalog.Schemas.Single(s => s.Name == "CompositeMaterialTint");
        CollectionAssert.AreEquivalent(new[] { "r", "g", "b", "a" }, tint.Fields.Select(f => f.Name).ToArray());
        Assert.IsTrue(tint.Fields.All(f => f.Optional && f.Type == "integer"));
        var layers = catalog.Schemas.Single(s => s.Name == "LayeredMaterialOptions");
        Assert.AreEqual("block", layers.Fields.Single(f => !f.Optional).Name);
        var material = group.Types.Single(t => t.Name == "LuaCompositeMaterial");
        foreach (var channel in new[] { "Normal", "Specular", "Emissive" })
            Assert.AreEqual("string|nil", material.Members.Single(m => m.Name == channel).Type);
        var lua = Bindings.LuaLs(catalog);
        StringAssert.Contains(lua, "---@param options CompositeMaterialOptions");
        StringAssert.Contains(lua, "---@param activeMaterial? LuaCompositeMaterial|nil");
        StringAssert.Contains(lua, "function LuaCompositeMaterial:WithChannel(channel, asset) end");
        Assert.IsFalse(Bindings.Collect("sandbox").Groups.Any(g => g.Title == group.Title));
    }

    [TestMethod]
    public void AnimationAndEquipmentAreDiscoverableInJsonAndLuaLs()
    {
        var catalog = Bindings.Collect("host");
        Assert.AreEqual(0, catalog.Diagnostics.Length, string.Join("; ", catalog.Diagnostics));
        var group = catalog.Groups.Single(g => g.Title == "Animation and entity equipment");
        var constructor = group.Functions.Single(f => f.Name == "Animation");
        Assert.AreEqual("LuaAnimationBuilder", constructor.Returns);
        var builder = group.Types.Single(t => t.Name == "LuaAnimationBuilder");
        foreach (string name in new[] { "Tween", "tween", "translateY", "parallel", "run", "call" })
            Assert.IsTrue(builder.Members.Any(m => m.Name == name && m.Kind == "method"), name);
        Assert.IsFalse(builder.Members.Any(m => m.Name is "Build" or "Invoke"));
        var tween = builder.Members.Single(m => m.Name == "tween");
        Assert.AreEqual("AnimationTweenOptions|number|nil", tween.Parameters.Single().Type);
        Assert.IsTrue(tween.Parameters.Single().Optional);
        var call = builder.Members.Single(m => m.Kind == "operator" && m.Name == "call");
        Assert.AreEqual("AnimationPlayback", call.Type);
        CollectionAssert.AreEqual(new[] { "targetOrCtx", "opts" }, call.Parameters.Select(p => p.Name).ToArray());
        Assert.AreEqual("EntityScriptContext|EntityLuaHandle|PointLightLuaHandle|table", call.Parameters[0].Type);
        Assert.AreEqual("AnimationRunOptions|nil", call.Parameters[1].Type);
        Assert.AreEqual("fun(builder:LuaAnimationBuilder)", builder.Members.Single(m => m.Name == "parallel").Parameters.Single().Type);
        foreach (string name in new[] { "AnimationPlayback", "EntityAnimationHandle", "EntityEquipmentLuaHandle" })
            Assert.IsTrue(group.Types.Any(t => t.Name == name), name);
        var equipment = group.Types.Single(t => t.Name == "EntityEquipmentLuaHandle");
        Assert.AreEqual("EquipmentSocketOptions|nil", equipment.Members.Single(m => m.Name == "equip").Parameters.Last().Type);
        Assert.AreEqual("string|nil", equipment.Members.Single(m => m.Name == "getEquipped").Type);
        var entity = catalog.Groups.SelectMany(g => g.Types).Single(t => t.Name == "EntityLuaHandle");
        Assert.AreEqual("EntityAnimationHandle", entity.Members.Single(m => m.Name == "Animation").Type);
        Assert.AreEqual("EntityEquipmentLuaHandle", entity.Members.Single(m => m.Name == "Equipment").Type);
        Assert.IsTrue(catalog.Schemas.Any(s => s.Name == "AnimationClipOptions" && s.Fields.Any(f => f.Name == "wait")));
        Assert.IsTrue(catalog.Schemas.Any(s => s.Name == "EquipmentSocketOptions" && s.Fields.Any(f => f.Name == "offset")));

        string lua = Bindings.LuaLs(catalog);
        StringAssert.Contains(lua, "function Animation() end");
        StringAssert.Contains(lua, "---@overload fun(targetOrCtx:EntityScriptContext|EntityLuaHandle|PointLightLuaHandle|table, opts?:AnimationRunOptions|nil):AnimationPlayback");
        StringAssert.Contains(lua, "---@class AnimationTweenOptions");
        StringAssert.Contains(lua, "---@class EntityEquipmentLuaHandle");
        StringAssert.Contains(lua, "function LuaAnimationBuilder:tween(opts) end");
        StringAssert.Contains(lua, "function EntityAnimationHandle:play(stateOrClip, opts) end");
        _ = new MoonSharp.Interpreter.Script().LoadString(lua);
        using var json = System.Text.Json.JsonDocument.Parse(Bindings.ToJson(catalog));
        var groupJson = json.RootElement.GetProperty("groups").EnumerateArray()
            .Single(g => g.GetProperty("title").GetString() == "Animation and entity equipment");
        var builderJson = groupJson.GetProperty("types").EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == "LuaAnimationBuilder");
        Assert.IsTrue(builderJson.GetProperty("members").EnumerateArray().Any(m =>
            m.GetProperty("kind").GetString() == "operator" && m.GetProperty("type").GetString() == "AnimationPlayback"));
        Assert.IsTrue(json.RootElement.GetProperty("schemas").EnumerateArray().Any(s =>
            s.GetProperty("name").GetString() == "EquipmentSocketOptions"));
        Assert.IsFalse(Bindings.Collect("sandbox").Groups.SelectMany(g => g.Functions).Any(f => f.Name == "Animation"));
    }

    [TestMethod]
    public void AnimationSchemasDistinguishCompleteValuesFromPartialOptions()
    {
        var catalog = Bindings.Collect("host");
        var types = catalog.Groups.Single(g => g.Title == "Animation and entity equipment").Types;
        var builder = types.Single(t => t.Name == "LuaAnimationBuilder");
        var schemas = catalog.Schemas.ToDictionary(s => s.Name);
        string[] Fields(string name) => schemas[name].Fields.Select(f => f.Name + (f.Optional ? "?" : "")).ToArray();

        CollectionAssert.AreEquivalent(new[] { "x", "y", "z" }, Fields("AnimationVector3"));
        CollectionAssert.AreEquivalent(new[] { "r", "g", "b", "a?" }, Fields("AnimationPropertyColor"));
        CollectionAssert.AreEquivalent(new[] { "x?", "y?", "z?" }, Fields("EquipmentVector3"));
        CollectionAssert.AreEquivalent(new[] { "r?", "g?", "b?", "a?" }, Fields("AnimationColor"));
        CollectionAssert.AreEquivalent(new[] { "duration?", "easing?" }, Fields("AnimationTweenOptions"));
        CollectionAssert.AreEquivalent(new[] { "duration?", "easing?", "relative?" }, Fields("AnimationPropertyOptions"));
        CollectionAssert.AreEquivalent(new[] { "loop?", "speed?", "blend?" }, Fields("AnimationPlayOptions"));
        CollectionAssert.AreEquivalent(new[] { "loop?", "speed?", "blend?", "wait?" }, Fields("AnimationClipOptions"));
        var property = builder.Members.Single(m => m.Name == "property");
        Assert.AreEqual("number|AnimationVector3|AnimationPropertyColor|number[]", property.Parameters[1].Type);
        Assert.AreEqual("AnimationPropertyOptions|number|nil", property.Parameters[2].Type);
        Assert.AreEqual("AnimationColor|number[]|number", builder.Members.Single(m => m.Name == "colorTo").Parameters[0].Type);
        var skeletal = types.Single(t => t.Name == "EntityAnimationHandle");
        Assert.IsTrue(skeletal.Members.Single(m => m.Name == "setBoneMap").Parameters.Single().Optional);
        foreach (string method in new[] { "Play", "play", "PlayClip", "playClip" })
            Assert.AreEqual("AnimationPlayOptions|nil", skeletal.Members.Single(m => m.Name == method).Parameters.Last().Type);
    }

    [TestMethod]
    public void AnimationMemberMetadataMatchesTheRuntimeParameterNames()
    {
        foreach (var type in new[]
        {
            typeof(LunarRay.Core.Animation.LuaAnimationBuilder),
            typeof(LunarRay.Core.Animation.EntityAnimationHandle),
            typeof(LunarRay.Core.Animation.EntityEquipmentLuaHandle),
        })
        {
            foreach (var method in type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly))
            {
                var metadata = Attribute.GetCustomAttribute(method, typeof(LuaMemberAttribute)) as LuaMemberAttribute;
                if (metadata?.Parameters is null) continue;
                var declared = metadata.Parameters.Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .Select(part => part.Split(':', 2)[0].TrimEnd('?')).ToArray();
                var actual = method.GetParameters().Select(parameter => parameter.Name).ToArray();
                CollectionAssert.AreEqual(actual, declared, $"{type.Name}.{method.Name}");
            }
        }
    }

    [TestMethod]
    public void RaycastBindingsUseDeclaredSchemas()
    {
        var catalog = Bindings.Collect("host");
        Assert.AreEqual(0, catalog.Diagnostics.Length, string.Join("; ", catalog.Diagnostics));

        var options = catalog.Schemas.Single(s => s.Name == "RaycastOptions");
        CollectionAssert.AreEquivalent(new[] { "includeTerrain", "includeEntities" },
            options.Fields.Select(f => f.Name).ToArray());
        Assert.IsTrue(options.Fields.All(f => f.Optional));

        var hit = catalog.Schemas.Single(s => s.Name == "RaycastHit");
        Assert.AreEqual("'terrain'|'entity'", hit.Fields.Single(f => f.Name == "kind").Type);
        Assert.AreEqual("EntityLuaHandle|nil", hit.Fields.Single(f => f.Name == "entity").Type);
        Assert.IsTrue(hit.Fields.Single(f => f.Name == "entity").Optional);
        Assert.AreEqual("integer[]", hit.Fields.Single(f => f.Name == "path").Type);

        foreach (string name in new[] { "World.Raycast", "World.RaycastFromCamera" })
        {
            var entry = catalog.Groups.SelectMany(g => g.Functions).Single(e => e.Name == name);
            Assert.AreEqual("RaycastHit|nil", entry.Returns);
            Assert.AreEqual("RaycastOptions|nil", entry.Parameters.Single(p => p.Name == "opts").Type);
        }
    }

    [TestMethod]
    public void LuaLsExportsSchemasAndTypedRaycastSignatures()
    {
        string lua = Bindings.LuaLs(Bindings.Collect("host"));
        StringAssert.Contains(lua, "---@class RaycastOptions");
        StringAssert.Contains(lua, "---@field includeTerrain? boolean");
        StringAssert.Contains(lua, "---@class RaycastHit");
        StringAssert.Contains(lua, "---@field kind 'terrain'|'entity'");
        StringAssert.Contains(lua, "---@field entity? EntityLuaHandle|nil");
        StringAssert.Contains(lua, "---@param opts? RaycastOptions|nil");
        StringAssert.Contains(lua, "---@return RaycastHit|nil");
    }

    [TestMethod]
    public void JsonExportsSchemasAndVersion()
    {
        string json = Bindings.ToJson(Bindings.Collect("host"));
        StringAssert.Contains(json, "\"schemaVersion\": 2");
        StringAssert.Contains(json, "\"schemas\"");
        StringAssert.Contains(json, "\"RaycastHit\"");
        StringAssert.Contains(json, "\"includeEntities\"");
        StringAssert.Contains(json, "\"type\": \"EntityLuaHandle|nil\"");
    }

    [TestMethod]
    public void DynamicValuesRemainAny()
    {
        var catalog = Bindings.Collect("host");
        Assert.IsTrue(catalog.Groups.SelectMany(g => g.Functions).Any(e => e.Returns == "any"),
            "Genuinely dynamic bindings must keep their any type.");
    }

    [TestMethod]
    public void FixtureSchemasPreserveOptionalNullableUnionsAndReferences()
    {
        var catalog = Bindings.Collect(typeof(BindingSchemaTests).Assembly, "host");
        var parent = catalog.Schemas.Single(s => s.Name == "FixtureParent");
        var child = parent.Fields.Single(f => f.Name == "child");
        Assert.IsTrue(child.Optional);
        Assert.AreEqual("FixtureChild|nil", child.Type);
        Assert.AreEqual("Nested value.", child.Description);
        Assert.IsTrue(Bindings.LuaLs(catalog).Contains("---@field child? FixtureChild|nil"));
    }

    [TestMethod]
    public void DuplicateAndUnresolvedDeclarationsAreDiagnosed()
    {
        var catalog = Bindings.Collect(typeof(BindingSchemaTests).Assembly, "host");
        Assert.IsTrue(catalog.Diagnostics.Any(d => d.Contains("Duplicate Lua table schema 'DuplicateFixture'")));
        Assert.IsTrue(catalog.Diagnostics.Any(d => d.Contains("Duplicate field 'dup' in Lua table schema 'DuplicateFieldFixture'")));
        Assert.IsTrue(catalog.Diagnostics.Any(d => d.Contains("Unresolved Lua type reference 'MissingFixtureType'")));
    }

    [TestMethod]
    public void ReferenceScanningIgnoresLiteralsAndCatchesLowercaseTypos()
    {
        var catalog = Bindings.Collect(typeof(BindingSchemaTests).Assembly, "host");
        Assert.IsTrue(catalog.Diagnostics.Any(d => d.Contains("Unresolved Lua type reference 'raycastOptions'")),
            "Lowercase-leading identifiers must still be validated.");
        Assert.IsFalse(catalog.Diagnostics.Any(d => d.Contains("'OK'")),
            "Quoted literals must not be treated as type references.");
    }

    [TestMethod]
    public void NullableOnlyAddsATopLevelNil()
    {
        var catalog = Bindings.Collect(typeof(BindingSchemaTests).Assembly, "host");
        Assert.AreEqual("'allow|nil'|'deny'|nil",
            catalog.Schemas.Single(s => s.Name == "NullableLiteralFixture").Fields.Single().Type);
        Assert.AreEqual("", catalog.Schemas.Single(s => s.Name == "BlankNullableFixture").Fields.Single().Type,
            "A blank type must stay blank so the empty-type diagnostic can report it.");
        Assert.IsTrue(catalog.Diagnostics.Any(d =>
            d.Contains("Field in Lua table schema 'BlankNullableFixture' has an empty name or type")));
    }

    [TestMethod]
    public void SchemaNamesCannotShadowUserdataTypes()
    {
        var catalog = Bindings.Collect(typeof(BindingSchemaTests).Assembly, "host");
        Assert.IsTrue(catalog.Diagnostics.Any(d =>
            d.Contains("Lua table schema 'CollisionFixtureUserdata' conflicts with an exported userdata type name")));
    }

    [TestMethod]
    public void SchemaAttributesDoNotInheritToSubclasses()
    {
        var catalog = Bindings.Collect(typeof(BindingSchemaTests).Assembly, "host");
        Assert.AreEqual(1, catalog.Schemas.Count(s => s.Name == "InheritedFixture"));
        Assert.IsFalse(catalog.Diagnostics.Any(d => d.Contains("Duplicate Lua table schema 'InheritedFixture'")));
    }

    [TestMethod]
    public void DeclaredMemberTypesAreValidated()
    {
        var catalog = Bindings.Collect(typeof(BindingSchemaTests).Assembly, "host");
        Assert.IsTrue(catalog.Diagnostics.Any(d => d.Contains("Unresolved Lua type reference 'MissingMemberSchema'")));
        Assert.IsTrue(catalog.Diagnostics.Any(d => d.Contains("Unresolved Lua type reference 'MissingParameterSchema'")));
        Assert.IsFalse(catalog.Diagnostics.Any(d => d.Contains("Unresolved Lua type reference 'FixtureChild'")),
            "A valid member reference must resolve against a declared schema.");
    }
}
