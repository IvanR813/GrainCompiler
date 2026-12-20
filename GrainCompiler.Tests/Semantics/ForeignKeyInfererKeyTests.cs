using System;
using System.Linq;
using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Semantics;
using GrainCompiler.Tests.Fixtures;
using Xunit;

namespace GrainCompiler.Tests.Semantics;

// RUNDA 4: inferer mora da koristi MODEL KLJUČEVA (skup kolona), ne flagove po koloni.
public class ForeignKeyInfererKeyTests
{
    private static CardinalityFact Infer(string childTable, string parentTable, ForeignKeyDirection direction)
    {
        using var connection = SchemaFixture.CreateKeysConnection();
        var catalog = SchemaCatalog.FromSqlite(connection);
        var fk = Assert.Single(
            catalog.Tables[childTable].ForeignKeys,
            f => string.Equals(f.ToTable, parentTable, StringComparison.OrdinalIgnoreCase));

        return new ForeignKeySchemaCardinalityInferer().InferFromForeignKey(fk, catalog, direction);
    }

    // Problem 16: PK koji je ujedno FK (INTEGER PRIMARY KEY, bez indeksa) je 1:1, ne Many.
    [Fact]
    public void ExtensionTable_PrimaryKeyIsForeignKey_IsNotMany()
    {
        var parentToChild = Infer("customer_extra", "customer", ForeignKeyDirection.ParentToChild);
        var childToParent = Infer("customer_extra", "customer", ForeignKeyDirection.ChildToParent);

        Assert.NotEqual(CardinalityKind.Many, parentToChild.Kind);
        Assert.Equal(CardinalityKind.One, childToParent.Kind);   // rowid alias nije nullable
    }

    // Problem 17 (opasan smer): FK na JEDNU kolonu složenog PK-a ne sme postati One.
    // Stara logika je obe kolone autoindeksa PK-a proglasila "unique" pojedinačno.
    [Fact]
    public void CompositePrimaryKey_FkOnFirstColumnOnly_ParentToChildIsMany()
    {
        var fact = Infer("order_items", "orders", ForeignKeyDirection.ParentToChild);

        Assert.Equal(CardinalityKind.Many, fact.Kind);
        Assert.Equal(EvidenceLevel.Enforced, fact.Evidence);
    }

    // Problem 18 (isti smer): isto za složeni UNIQUE.
    [Fact]
    public void CompositeUnique_FkOnOneColumn_ParentToChildIsMany()
    {
        var fact = Infer("enrollment", "student", ForeignKeyDirection.ParentToChild);

        Assert.Equal(CardinalityKind.Many, fact.Kind);
    }

    // Kad FK pokriva CEO složeni ključ deteta, veza je 1:1.
    [Fact]
    public void CompositeForeignKey_CoveringChildPrimaryKey_IsNotMany()
    {
        var parentToChild = Infer("order_item_extra", "order_items", ForeignKeyDirection.ParentToChild);
        var childToParent = Infer("order_item_extra", "order_items", ForeignKeyDirection.ChildToParent);

        Assert.NotEqual(CardinalityKind.Many, parentToChild.Kind);
        Assert.Equal(CardinalityKind.One, childToParent.Kind);
    }

    // Problem 19: "REFERENCES customer" bez kolone daje isti zaključak kao eksplicitno (id).
    [Fact]
    public void ForeignKeyWithoutTargetColumn_InfersLikeAnExplicitOne()
    {
        Assert.Equal(CardinalityKind.One, Infer("ticket", "customer", ForeignKeyDirection.ChildToParent).Kind);
        Assert.Equal(CardinalityKind.Many, Infer("ticket", "customer", ForeignKeyDirection.ParentToChild).Kind);
    }
}