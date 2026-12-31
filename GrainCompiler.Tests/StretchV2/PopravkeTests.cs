using GrainCompiler.Core.Pipeline;
using Microsoft.Data.Sqlite;

namespace GrainCompiler.Tests.StretchV2;

// Slučajevi nađeni pri spajanju svih delova: alat je ranije rekao "bezbedno" ili ćutao, a nije smeo.
public class PopravkeTests
{
    private const string Schema = """
        CREATE TABLE customer (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
        CREATE TABLE orders   (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount INTEGER NOT NULL);
        CREATE TABLE payments (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount INTEGER NOT NULL);
        CREATE TABLE product  (id INTEGER PRIMARY KEY, price INTEGER NOT NULL);
        CREATE TABLE items    (id INTEGER PRIMARY KEY, product_id INTEGER NOT NULL REFERENCES product(id), qty INTEGER NOT NULL);
        CREATE TABLE any_key  (id INTEGER PRIMARY KEY, code ANY UNIQUE NOT NULL) STRICT;
        CREATE TABLE use_any  (id INTEGER PRIMARY KEY, code INTEGER NOT NULL, v INTEGER NOT NULL);
        INSERT INTO customer VALUES (1, 'Ana');
        INSERT INTO orders VALUES (1, 1, 100);
        """;

    private const string TwoBranches =
        "FROM customer c JOIN orders o ON o.customer_id = c.id JOIN payments p ON p.customer_id = c.id";

    private static CompileResult Compile(string sql, string extra = "")
    {
        using var db = new SqliteConnection("Data Source=:memory:;Foreign Keys=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = Schema + extra;
        cmd.ExecuteNonQuery();
        return new GrainCompilerPipeline(new PipelineOptions { Databases = 40 }).Compile(db, sql);
    }

    [Fact]
    public void AnyColumn_CanHoldBothNumberAndText_SoItDoesNotDetermineTheRow() =>
        Assert.Equal(CompileStatus.Hazard, Compile("SELECT SUM(u.v) FROM use_any u JOIN any_key a ON a.code = u.code").Status);

    [Theory]
    [InlineData("SELECT c.id, SUM(CASE WHEN p.amount > 10 THEN o.amount ELSE 0 END) " + TwoBranches + " GROUP BY c.id")]
    [InlineData("SELECT c.id, SUM(o.amount + p.amount) " + TwoBranches + " GROUP BY c.id")]
    public void MeasureFromTwoIndependentTables_IsNotSafe(string sql) =>
        Assert.Equal(CompileStatus.Unknown, Compile(sql).Status);

    [Fact]
    public void MeasureWhereOneTableDeterminesTheOther_IsSafe() =>
        Assert.Equal(CompileStatus.Safe, Compile("SELECT SUM(i.qty * p.price) FROM items i JOIN product p ON p.id = i.product_id").Status);

    [Theory]
    [InlineData("", 0)]
    [InlineData("INSERT INTO orders VALUES (99, 777, 5000);", 1)]
    public void OrphanedForeignKey_IsReportedAsLostRow(string extra, int expectedNotes)
    {
        var notes = Compile("SELECT SUM(o.amount) FROM orders o JOIN customer c ON c.id = o.customer_id", extra).LossNotes;
        Assert.Equal(expectedNotes, notes.Count);
        if (expectedNotes == 1) Assert.Equal(1, notes[0].Lost);
    }

    private const string StudentSchema = """
        CREATE TABLE student (id TEXT NOT NULL PRIMARY KEY, ime TEXT NOT NULL);
        CREATE TABLE udruzenje (id INTEGER PRIMARY KEY, naziv TEXT NOT NULL);
        CREATE TABLE izlet (id INTEGER PRIMARY KEY, cena INTEGER NOT NULL);
        CREATE TABLE student_izlet (student_id TEXT REFERENCES student(id), izlet_id INTEGER REFERENCES izlet(id), PRIMARY KEY (student_id, izlet_id));
        CREATE TABLE clanstvo (student_id TEXT REFERENCES student(id), udruzenje_id INTEGER REFERENCES udruzenje(id), PRIMARY KEY (student_id, udruzenje_id));
        """;

    private static CompileResult CompileStudents(string sql)
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = StudentSchema;
        cmd.ExecuteNonQuery();
        return new GrainCompilerPipeline(new PipelineOptions { Databases = 60 }).Compile(db, sql);
    }

    // "clanstvo" je po abecedi pre "student" i "udruzenje", na koje pokazuje. Drugi upit uopšte ne spaja tabelu student.
    [Theory]
    [InlineData("SELECT s.ime, u.naziv, SUM(i.cena) FROM student s JOIN student_izlet si ON si.student_id = s.id JOIN izlet i ON i.id = si.izlet_id JOIN clanstvo c ON c.student_id = s.id JOIN udruzenje u ON u.id = c.udruzenje_id GROUP BY s.ime, u.naziv")]
    [InlineData("SELECT SUM(i.cena) FROM izlet i JOIN student_izlet si ON si.izlet_id = i.id JOIN clanstvo c ON c.student_id = si.student_id")]
    public void Counterexample_CanBePastedIntoADatabaseWithForeignKeysOn(string sql)
    {
        var data = CompileStudents(sql).OriginalCheck!.Counterexample!.Data;

        using var db = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = StudentSchema + data;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Exists_KeepsTheTableThatConnectsTheRest()
    {
        var chosen = CompileStudents(
            "SELECT s.ime, SUM(i.cena) FROM student s JOIN student_izlet si ON si.student_id = s.id JOIN izlet i ON i.id = si.izlet_id " +
            "JOIN clanstvo c ON c.student_id = s.id JOIN udruzenje u ON u.id = c.udruzenje_id GROUP BY s.id").Chosen!.Candidate;

        Assert.Contains("JOIN student_izlet AS si ON si.student_id = s.id", chosen.Sql);
        Assert.DoesNotContain("1 = 1", chosen.Sql);
    }

    [Theory]
    [InlineData("SELECT o.id AS broj, SUM(c.id) FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY broj")]
    [InlineData("SELECT o.id, SUM(c.id) FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY 1")]
    public void GroupByAliasOrPosition_IsResolved(string sql) =>
        Assert.Equal(CompileStatus.Safe, Compile(sql).Status);
}
