namespace GrainCompiler.Web;

/// <param name="Pitanje">Šta je autor upita hteo da sazna. Bez toga se ne vidi da li je rezultat pogrešan.</param>
public sealed record Primer(string Naziv, string Pitanje, string Sql);

/// Svaki spoj u primerima ima razlog: druga tabela daje broj koji se traži, ili uslov po kom se bira.
public static class Primeri
{
    public const string Sema = """
        CREATE TABLE customer (
          id   INTEGER PRIMARY KEY,
          name TEXT NOT NULL
        );
        CREATE TABLE orders (
          id          INTEGER PRIMARY KEY,
          customer_id INTEGER NOT NULL REFERENCES customer(id),
          shipping    INTEGER NOT NULL
        );
        CREATE TABLE order_items (
          id       INTEGER PRIMARY KEY,
          order_id INTEGER NOT NULL REFERENCES orders(id),
          product  TEXT NOT NULL,
          qty      INTEGER NOT NULL,
          price    INTEGER NOT NULL
        );
        CREATE TABLE payments (
          id          INTEGER PRIMARY KEY,
          customer_id INTEGER NOT NULL REFERENCES customer(id),
          method      TEXT NOT NULL,
          amount      INTEGER NOT NULL
        );
        """;

    public const string Podaci = """
        INSERT INTO customer VALUES (1, 'Ana'), (2, 'Marko'), (3, 'Jelena');
        INSERT INTO orders VALUES (1, 1, 300), (2, 1, 200), (3, 2, 250);
        INSERT INTO order_items VALUES (11, 1, 'knjiga', 1, 900), (12, 1, 'sveska', 2, 150), (13, 1, 'olovka', 5, 40),
                                       (14, 2, 'ranac', 1, 4200), (15, 3, 'knjiga', 2, 900);
        INSERT INTO payments VALUES (21, 1, 'kartica', 3400), (22, 1, 'kartica', 2700), (23, 2, 'gotovina', 2050);
        """;

    public static readonly Primer[] Upiti =
    [
        new("Poštarina i broj komada", "Koliko je svaki kupac platio poštarinu i koliko je komada kupio?", """
            SELECT c.name,
              SUM(o.shipping) AS postarina,
              SUM(i.qty) AS komada
            FROM customer c
            JOIN orders o ON o.customer_id = c.id
            JOIN order_items i ON i.order_id = o.id
            GROUP BY c.id
            """),
        new("Samo poštarina", "Koliko je svaki kupac platio poštarinu?", """
            SELECT c.name, SUM(o.shipping) AS postarina
            FROM customer c
            JOIN orders o ON o.customer_id = c.id
            GROUP BY c.id
            """),
        new("Spoj samo zbog uslova", "Kolika je ukupna poštarina za porudžbine u kojima ima knjiga ili svezaka?", """
            SELECT SUM(o.shipping) AS postarina
            FROM orders o
            JOIN order_items i ON i.order_id = o.id
            WHERE i.product IN ('knjiga', 'sveska')
            """),
        new("Dve nezavisne grane", "Koliko je svaki kupac platio poštarinu, a koliko je ukupno uplatio?", """
            SELECT c.name,
              SUM(o.shipping) AS postarina,
              SUM(p.amount) AS uplaceno
            FROM customer c
            JOIN orders o ON o.customer_id = c.id
            JOIN payments p ON p.customer_id = c.id
            GROUP BY c.id
            """),
        new("Dve grane, sabrane odvojeno", "Isto pitanje, ali se svaka grana sabere pre spajanja.", """
            WITH o AS (SELECT customer_id, SUM(shipping) AS total FROM orders GROUP BY customer_id),
                 p AS (SELECT customer_id, SUM(amount) AS total FROM payments GROUP BY customer_id)
            SELECT c.name, SUM(o.total) AS postarina, SUM(p.total) AS uplaceno
            FROM customer c
            JOIN o ON o.customer_id = c.id
            JOIN p ON p.customer_id = c.id
            GROUP BY c.id
            """),
        new("Vrednost robe", "Za koliko novca je svaki kupac kupio robu?", """
            SELECT c.name, SUM(i.qty * i.price) AS vrednost
            FROM customer c
            JOIN orders o ON o.customer_id = c.id
            JOIN order_items i ON i.order_id = o.id
            GROUP BY c.id
            """),
        new("LEFT JOIN: i kupci bez porudžbine", "Koliko porudžbina ima svaki kupac, uključujući one koji nisu ništa kupili?", """
            SELECT c.name, COUNT(o.id) AS porudzbina, SUM(o.shipping) AS postarina
            FROM customer c
            LEFT JOIN orders o ON o.customer_id = c.id
            GROUP BY c.id
            """),
        new("COUNT(*) uz LEFT JOIN", "Isto pitanje, ali sa COUNT(*). Jelena nema nijednu porudžbinu, a dobija 1.", """
            SELECT c.name, COUNT(*) AS porudzbina
            FROM customer c
            LEFT JOIN orders o ON o.customer_id = c.id
            GROUP BY c.id
            """),
        new("Uslovni zbir iz dve tabele", "Koliko poštarine otpada na kupce koji plaćaju karticom?", """
            SELECT c.name, SUM(CASE WHEN p.method = 'kartica' THEN o.shipping ELSE 0 END) AS postarina
            FROM customer c
            JOIN orders o ON o.customer_id = c.id
            JOIN payments p ON p.customer_id = c.id
            GROUP BY c.id
            """),
        new("HAVING i ORDER BY", "Prosečna poštarina po porudžbini, za kupce koji su ukupno platili više od 200.", """
            SELECT c.name, SUM(o.shipping) * 1.0 / COUNT(DISTINCT o.id) AS prosek
            FROM customer c
            JOIN orders o ON o.customer_id = c.id
            JOIN order_items i ON i.order_id = o.id
            GROUP BY c.id
            HAVING SUM(o.shipping) > 200
            ORDER BY prosek DESC
            """),
        new("Van podržanog dela: UNION", "Poštarina i uplate u jednoj listi. Alat ovakav upit odbija uz razlog.", """
            SELECT SUM(shipping) FROM orders
            UNION
            SELECT SUM(amount) FROM payments
            """),
    ];
}
