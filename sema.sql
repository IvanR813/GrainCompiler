CREATE TABLE customer (id INTEGER PRIMARY KEY, name TEXT NOT NULL, credit_limit INTEGER NOT NULL);
CREATE TABLE orders   (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount INTEGER NOT NULL);
CREATE TABLE payments (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), amount INTEGER NOT NULL);

INSERT INTO customer VALUES (1, 'Ana', 1000), (2, 'Marko', 500);
INSERT INTO orders   VALUES (1, 1, 100), (2, 1, 200), (3, 2, 50);
INSERT INTO payments VALUES (7, 1, 10), (8, 1, 20), (9, 1, 30), (10, 2, 50);
