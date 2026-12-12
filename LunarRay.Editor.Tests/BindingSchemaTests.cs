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
}
