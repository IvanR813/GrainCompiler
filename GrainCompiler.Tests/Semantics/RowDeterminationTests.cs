using GrainCompiler.Core.Catalog;
using GrainCompiler.Core.Semantics;
using Microsoft.Data.Sqlite;
using Xunit;
using static GrainCompiler.Tests.Semantics.TestPlans;

namespace GrainCompiler.Tests.Semantics;

public class RowDeterminationTests
{
    private const string Schema = """
        CREATE TABLE customer (id INTEGER PRIMARY KEY, name TEXT NOT NULL, credit_limit REAL NOT NULL);
        CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount REAL NOT NULL);
        CREATE TABLE payments (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount REAL NOT NULL);
        CREATE TABLE items (order_id INTEGER NOT NULL REFERENCES orders(id), product_id INTEGER NOT NULL, qty INTEGER NOT NULL,
                            PRIMARY KEY (order_id, product_id));
        CREATE TABLE region (code TEXT, budget REAL);
        CREATE TABLE shop (id INTEGER PRIMARY KEY, region_code TEXT NOT NULL REFERENCES region(code), revenue REAL NOT NULL);
        CREATE TABLE badge (id INTEGER PRIMARY KEY, code TEXT UNIQUE);
        """;

    private const string FromAll =
        "FROM customer c JOIN orders o ON o.customer_id = c.id JOIN payments p ON p.customer_id = c.id";

    // "o:S p:F" = SUM nad o je Safe, SUM nad p je FanOut, redom kako su agregati napisani
    [Theory]
    // P1: FK na kolonu koja nije jedinstvena ne garantuje najviše jedan red
    [InlineData("SELECT SUM(s.revenue) FROM shop s JOIN region r ON s.region_code = r.code", "FanOut")]
    // Korak 7: equality nad PK uklanja granu o kao izvor, ali p i dalje množi o
    [InlineData("SELECT c.id, SUM(p.amount), SUM(o.amount) " + FromAll + " WHERE o.id = 1 GROUP BY c.id", "Safe,FanOut")]
    [InlineData("SELECT c.id, SUM(p.amount), SUM(o.amount) " + FromAll + " WHERE o.amount = 1 GROUP BY c.id", "FanOut,FanOut")]
    // deo složenog ključa + JOIN kolona zajedno pokrivaju ključ
    [InlineData("SELECT SUM(o.amount) FROM orders o JOIN items i ON i.order_id = o.id WHERE i.product_id = 5", "Safe")]
    [InlineData("SELECT SUM(o.amount) FROM orders o JOIN items i ON i.order_id = o.id", "FanOut")]
    // GROUP BY se uzima u obzir
    [InlineData("SELECT c.id, o.id, SUM(c.credit_limit) FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY c.id, o.id", "Safe")]
    // JOIN koji ne ide preko FK-a više nije izuzetak
    [InlineData("SELECT o.customer_id, SUM(o.amount) FROM orders o JOIN payments p ON p.customer_id = o.customer_id GROUP BY o.customer_id", "FanOut")]
    // predikat koji ne razumemo ne menja zaključak
    [InlineData("SELECT SUM(o.amount) FROM customer c JOIN orders o ON o.customer_id = c.id WHERE c.name LIKE 'A%' OR o.amount > 10", "Safe")]
    // GROUP BY po UNIQUE koloni koja dozvoljava NULL: svi NULL redovi su u istoj grupi
    [InlineData("SELECT b.code, SUM(c.credit_limit) FROM customer c JOIN badge b ON b.id > c.id GROUP BY b.code", "FanOut")]
    // kolone bez prefiksa se razrešavaju preko kataloga
    [InlineData("SELECT SUM(amount) FROM orders JOIN customer ON customer_id = customer.id WHERE name = 'Ana'", "Safe")]
    // nepostojeća kolona nikad nije Safe
    [InlineData("SELECT SUM(o.nepostoji) FROM orders o", "Unknown")]
    public void Verdicts(string sql, string expected)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var cmd = connection.CreateCommand()) { cmd.CommandText = Schema; cmd.ExecuteNonQuery(); }

        var verdicts = new HazardDetector().Detect(BuildPlan(sql), SchemaCatalog.FromSqlite(connection));

        Assert.Equal(expected, string.Join(",", verdicts.Select(v => v.Kind)));
    }

    [Theory]
    [InlineData("o.amount > (SELECT SUM(p.amount) FROM payments p)")]
    [InlineData("o.id IN (SELECT p.id FROM payments p)")]
    [InlineData("NOT EXISTS (SELECT 1 FROM payments p)")]
    [InlineData("coalesce((SELECT 1), 2) = 1")]
    public void SubqueryInWhere_ThrowsInsteadOfBeingIgnored(string where) =>
        Assert.Throws<NotSupportedException>(() => BuildPlan($"SELECT SUM(o.amount) FROM orders o WHERE {where}"));
}
