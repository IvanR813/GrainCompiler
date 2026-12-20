using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Text;

namespace GrainCompiler.Tests.Fixtures
{
    public static class SchemaFixture
    {
        // Šema iz §18 primera: customer -> orders, customer -> payments (obe Many grane).
        // Dodato u Rundi 1-2: customer.credit_limit (numerička mera na "roditeljskoj" strani)
        // i customer_profile (1:1 sa customer: FK + UNIQUE + NOT NULL).
        private const string Schema = """
            PRAGMA foreign_keys = ON;

            CREATE TABLE customer (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                credit_limit REAL NOT NULL DEFAULT 0
            );

            CREATE TABLE orders (
                id INTEGER PRIMARY KEY,
                customer_id INTEGER NOT NULL,
                amount REAL NOT NULL,
                FOREIGN KEY (customer_id) REFERENCES customer(id)
            );

            CREATE TABLE payments (
                id INTEGER PRIMARY KEY,
                customer_id INTEGER NOT NULL,
                amount REAL NOT NULL,
                FOREIGN KEY (customer_id) REFERENCES customer(id)
            );

            CREATE TABLE customer_profile (
                id INTEGER PRIMARY KEY,
                customer_id INTEGER NOT NULL UNIQUE,
                points REAL NOT NULL,
                FOREIGN KEY (customer_id) REFERENCES customer(id)
            );
            """;

        // Šema iz §18 primera "jedna Many grana": linearni lanac artist -> album -> track
        // (problem 21). Zasebna baza da ne remeti customer/orders/payments fixture.
        private const string ChainSchema = """
            PRAGMA foreign_keys = ON;

            CREATE TABLE artist (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL
            );

            CREATE TABLE album (
                id INTEGER PRIMARY KEY,
                artist_id INTEGER NOT NULL,
                title TEXT NOT NULL,
                FOREIGN KEY (artist_id) REFERENCES artist(id)
            );

            CREATE TABLE track (
                id INTEGER PRIMARY KEY,
                album_id INTEGER NOT NULL,
                milliseconds INTEGER NOT NULL,
                FOREIGN KEY (album_id) REFERENCES album(id)
            );
            """;

        // RUNDA 4 (problemi 16-19): zasebna baza sa "teškim" oblicima ključeva, da ne remeti ostale fixture-e.
        private const string KeysSchema = """
            PRAGMA foreign_keys = ON;

            CREATE TABLE customer (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL
            );

            CREATE TABLE orders (
                id INTEGER PRIMARY KEY,
                customer_id INTEGER NOT NULL,
                FOREIGN KEY (customer_id) REFERENCES customer(id)
            );

            CREATE TABLE product (
                id INTEGER PRIMARY KEY
            );

            -- 16: 1:1 "ekstenzija": PK je ujedno FK (INTEGER PRIMARY KEY nema poseban indeks)
            CREATE TABLE customer_extra (
                customer_id INTEGER PRIMARY KEY REFERENCES customer(id),
                note TEXT
            );

            -- 17: složeni primarni ključ
            CREATE TABLE order_items (
                order_id INTEGER NOT NULL,
                product_id INTEGER NOT NULL,
                qty INTEGER NOT NULL,
                PRIMARY KEY (order_id, product_id),
                FOREIGN KEY (order_id) REFERENCES orders(id),
                FOREIGN KEY (product_id) REFERENCES product(id)
            );

            -- složeni FK koji POKRIVA ceo (složeni) PK deteta => 1:1
            CREATE TABLE order_item_extra (
                order_id INTEGER NOT NULL,
                product_id INTEGER NOT NULL,
                note TEXT,
                PRIMARY KEY (order_id, product_id),
                FOREIGN KEY (order_id, product_id) REFERENCES order_items(order_id, product_id)
            );

            -- 18: složeni UNIQUE
            CREATE TABLE student (
                id INTEGER PRIMARY KEY
            );

            CREATE TABLE enrollment (
                id INTEGER PRIMARY KEY,
                student_id INTEGER NOT NULL,
                course_id INTEGER NOT NULL,
                UNIQUE (student_id, course_id),
                FOREIGN KEY (student_id) REFERENCES student(id)
            );

            -- delimični i izrazni UNIQUE indeksi NISU ključevi cele tabele
            CREATE TABLE account (
                id INTEGER PRIMARY KEY,
                email TEXT,
                deleted INTEGER NOT NULL DEFAULT 0
            );
            CREATE UNIQUE INDEX account_email_active ON account(email) WHERE deleted = 0;
            CREATE UNIQUE INDEX account_email_lower ON account(lower(email));

            -- 19: FK bez ciljne kolone ("REFERENCES customer" = PK ciljne tabele)
            CREATE TABLE ticket (
                id INTEGER PRIMARY KEY,
                customer_id INTEGER NOT NULL REFERENCES customer
            );

            -- 19: rezervisana reč i razmak u imenu tabele
            CREATE TABLE "group" (
                id INTEGER PRIMARY KEY
            );

            CREATE TABLE "order details" (
                id INTEGER PRIMARY KEY,
                group_id INTEGER NOT NULL REFERENCES "group"(id)
            );
            """;

        // Vraća OTVORENU konekciju na svežu in-memory bazu sa customer/orders/payments šemom.
        // Pozivalac je odgovoran da zatvori konekciju kada završi sa njom.
        public static SqliteConnection CreateOpenConnection() => OpenWith(Schema);

        // Isto, ali sa artist/album/track šemom.
        public static SqliteConnection CreateChainConnection() => OpenWith(ChainSchema);

        // Isto, ali sa šemom za složene ključeve i neobična imena (Runda 4).
        public static SqliteConnection CreateKeysConnection() => OpenWith(KeysSchema);

        private static SqliteConnection OpenWith(string schema)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();

            using var cmd = connection.CreateCommand();
            cmd.CommandText = schema;
            cmd.ExecuteNonQuery();

            return connection;
        }
    }
}