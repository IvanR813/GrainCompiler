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

        INSERT INTO customer VALUES (1, 'Ana', 1000), (2, 'Marko', 500), (3, 'Jelena', 800);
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
        new("LEFT JOIN: kupac bez porudžbine ostaje", """
            SELECT c.name, SUM(o.amount), COUNT(o.id)
            FROM customer c
            LEFT JOIN orders o ON o.customer_id = c.id
            GROUP BY c.name
            """),
        new("Tabela služi samo kao uslov: popravka je EXISTS", """
            SELECT c.id, SUM(o.amount)
            FROM customer c
            JOIN orders o ON o.customer_id = c.id
            JOIN payments p ON p.customer_id = c.id
            GROUP BY c.id
            """),
        new("COUNT(*) uz LEFT JOIN: kupac bez porudžbine broji se kao 1", """
            SELECT c.name, COUNT(*)
            FROM customer c
            LEFT JOIN orders o ON o.customer_id = c.id
            GROUP BY c.id
            """),
        new("WITH: svaka grana sabrana posebno", """
            WITH o AS (SELECT customer_id, SUM(amount) AS total FROM orders GROUP BY customer_id),
                 p AS (SELECT customer_id, SUM(amount) AS total FROM payments GROUP BY customer_id)
            SELECT c.id, SUM(o.total), SUM(p.total)
            FROM customer c
            JOIN o ON o.customer_id = c.id
            JOIN p ON p.customer_id = c.id
            GROUP BY c.id
            """),
        new("Podupit: greška je unutra, spolja se ne vidi", """
            SELECT SUM(d.total)
            FROM (
              SELECT c.id, SUM(o.amount) AS total
              FROM customer c
              JOIN orders o ON o.customer_id = c.id
              JOIN payments p ON p.customer_id = c.id
              GROUP BY c.id
            ) d
            """),
        new("Prosek, HAVING i ORDER BY nad uvećanim zbirovima", """
            SELECT c.name, SUM(o.amount) * 1.0 / COUNT(DISTINCT o.id) AS prosek
            FROM customer c
            JOIN orders o ON o.customer_id = c.id
            JOIN payments p ON p.customer_id = c.id
            GROUP BY c.id
            HAVING SUM(o.amount) > 40
            ORDER BY SUM(p.amount) DESC
            LIMIT 5
            """),
        new("Van podržanog dela: UNION", """
            SELECT SUM(amount) FROM orders
            UNION
            SELECT SUM(amount) FROM payments
            """),
    ];
}
