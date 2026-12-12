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
        Assert.IsFalse(catalog.Diagnostics.Any(d => d.Contains("Unresolved Lua type reference 'FixtureChild'")),
            "A valid member reference must resolve against a declared schema.");
    }
}
