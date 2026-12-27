namespace GrainCompiler.Web;

public sealed record Primer(string Naziv, string Sql);

public static class Primeri
{
    public const string Sema = """
        CREATE TABLE customer (
          id   INTEGER PRIMARY KEY,
          name TEXT NOT NULL,
          credit_limit INTEGER NOT NULL
        );
        CREATE TABLE orders (
          id INTEGER PRIMARY KEY,
          customer_id INTEGER NOT NULL REFERENCES customer(id),
          amount INTEGER NOT NULL
        );
        CREATE TABLE payments (
          id INTEGER PRIMARY KEY,
          customer_id INTEGER NOT NULL REFERENCES customer(id),
          amount INTEGER NOT NULL
        );

        INSERT INTO customer VALUES (1, 'Ana', 1000), (2, 'Marko', 500);
        INSERT INTO orders   VALUES (1, 1, 100), (2, 1, 200), (3, 2, 50);
        INSERT INTO payments VALUES (7, 1, 10), (8, 1, 20), (9, 1, 30), (10, 2, 50);
        """;

    public static readonly Primer[] Upiti =
    [
        new("Dve grane: oba zbira su pogrešna", """
            SELECT c.id, SUM(o.amount), SUM(p.amount)
            FROM customer c
            JOIN orders o ON o.customer_id = c.id
            JOIN payments p ON p.customer_id = c.id
            GROUP BY c.id
            """),
        new("Jedna grana: zbir je tačan", """
            SELECT c.id, SUM(o.amount)
            FROM customer c
            JOIN orders o ON o.customer_id = c.id
            GROUP BY c.id
            """),
        new("Sabira se kolona roditelja", """
            SELECT c.id, SUM(c.credit_limit)
            FROM orders o
            JOIN customer c ON o.customer_id = c.id
            GROUP BY c.id
            """),
        new("Isti JOIN, ali WHERE bira jednu uplatu", """
            SELECT c.id, SUM(o.amount)
            FROM customer c
            JOIN orders o ON o.customer_id = c.id
            JOIN payments p ON p.customer_id = c.id
            WHERE p.id = 7
            GROUP BY c.id
            """),
        new("Van podržanog dela: LEFT JOIN", """
            SELECT c.id, SUM(o.amount)
            FROM customer c
            LEFT JOIN orders o ON o.customer_id = c.id
            GROUP BY c.id
            """),
    ];
}
