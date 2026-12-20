using GrainCompiler.Core.Frontend;
using SqlParser;
using System.Linq;

var frontend = new SqlFrontend();

// Primer A: jedna "Many" grana (customer -> orders)
string sqlA = "SELECT c.id, SUM(o.amount) FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY c.id";

// Primer B: fan-out (customer -> orders I customer -> payments, obe Many)
string sqlB = "SELECT c.id, SUM(o.amount), SUM(p.amount) FROM customer c " +
              "JOIN orders o ON o.customer_id = c.id " +
              "JOIN payments p ON p.customer_id = c.id " +
              "GROUP BY c.id";

var astA = frontend.Parse(sqlA);
var astB = frontend.Parse(sqlB);

Console.WriteLine($"Primer A (jedna Many grana): {astA.GetType().Name}");
Console.WriteLine($"Primer B (fan-out): {astB.GetType().Name}");

void Dump(string label, string sql)
{
    Console.WriteLine($"=== {label} ===");
    Console.WriteLine(sql);
    Console.WriteLine("--- AST ---");
    var statement = new SqlQueryParser().Parse(sql).First();
    Console.WriteLine(statement);
    Console.WriteLine();
}

Dump("A - JOIN + GROUP BY + SUM",
    "SELECT c.id, SUM(o.amount) FROM customer c JOIN orders o ON o.customer_id = c.id GROUP BY c.id");

Dump("WHERE jednakost",
    "SELECT id FROM customer WHERE id = 42");