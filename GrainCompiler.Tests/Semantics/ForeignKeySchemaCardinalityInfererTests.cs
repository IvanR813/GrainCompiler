using System.Linq;
using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Semantics;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GrainCompiler.Tests.Semantics;

public class ForeignKeySchemaCardinalityInfererTests
{
    // Mala, samostalna fixture (customer -> orders, ista relacija kao u
    // Koraku 2, ali svesno IZOLOVANA od Koraka 2 fixture-a, jer ovde
    // moramo da variramo PRAGMA foreign_keys po testu, što ne bi trebalo
    // da utiče na deljenu Korak-2 bazu ako je koristiš na više mesta).
    private static SqliteConnection OpenFixtureConnection(bool enforceForeignKeys)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = $"PRAGMA foreign_keys = {(enforceForeignKeys ? "ON" : "OFF")};";
            pragma.ExecuteNonQuery();
        }

        using var setup = connection.CreateCommand();
        setup.CommandText =
            """
            CREATE TABLE customer (
                id INTEGER PRIMARY KEY
            );

            CREATE TABLE orders (
                id INTEGER PRIMARY KEY,
                customer_id INTEGER NOT NULL,
                amount REAL NOT NULL,
                FOREIGN KEY (customer_id) REFERENCES customer (id)
            );
            """;
        setup.ExecuteNonQuery();

        return connection;
    }

    private static ForeignKeyInfo GetOrdersToCustomerFk(SchemaCatalog catalog) =>
        catalog.Tables["orders"].ForeignKeys.Single(fk => fk.ToTable == "customer");

    [Fact]
    public void ParentToChild_IsMany_WhenForeignKeysEnforced()
    {
        using var connection = OpenFixtureConnection(enforceForeignKeys: true);
        var catalog = SchemaCatalog.FromSqlite(connection);
        var fk = GetOrdersToCustomerFk(catalog);
        var inferer = new ForeignKeySchemaCardinalityInferer();

        var fact = inferer.InferFromForeignKey(fk, catalog, ForeignKeyDirection.ParentToChild);

        Assert.Equal(CardinalityKind.Many, fact.Kind);
        Assert.Equal(EvidenceLevel.Enforced, fact.Evidence);
        Assert.Equal("schema", fact.Provenance.Scope);
    }

    [Fact]
    public void ChildToParent_IsOne_WhenForeignKeysEnforced()
    {
        using var connection = OpenFixtureConnection(enforceForeignKeys: true);
        var catalog = SchemaCatalog.FromSqlite(connection);
        var fk = GetOrdersToCustomerFk(catalog);
        var inferer = new ForeignKeySchemaCardinalityInferer();

        var fact = inferer.InferFromForeignKey(fk, catalog, ForeignKeyDirection.ChildToParent);

        Assert.Equal(CardinalityKind.One, fact.Kind);
        Assert.Equal(EvidenceLevel.Enforced, fact.Evidence);
    }

    [Fact]
    public void Evidence_DowngradesToDeclared_WhenForeignKeysNotEnforced()
    {
        using var connection = OpenFixtureConnection(enforceForeignKeys: false);
        var catalog = SchemaCatalog.FromSqlite(connection);
        var fk = GetOrdersToCustomerFk(catalog);
        var inferer = new ForeignKeySchemaCardinalityInferer();

        var childToParent = inferer.InferFromForeignKey(fk, catalog, ForeignKeyDirection.ChildToParent);
        var parentToChild = inferer.InferFromForeignKey(fk, catalog, ForeignKeyDirection.ParentToChild);

        // Kardinalnost (One/Many) se ne menja - to je i dalje ono što
        // šema OPISUJE. Ono što se menja je koliko jako to garantujemo.
        Assert.Equal(CardinalityKind.One, childToParent.Kind);
        Assert.Equal(CardinalityKind.Many, parentToChild.Kind);
        Assert.Equal(EvidenceLevel.Declared, childToParent.Evidence);
        Assert.Equal(EvidenceLevel.Declared, parentToChild.Evidence);
    }
}