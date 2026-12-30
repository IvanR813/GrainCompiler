SELECT c.id, SUM(o.amount), SUM(p.amount)
FROM customer c
JOIN orders o ON o.customer_id = c.id
JOIN payments p ON p.customer_id = c.id
WHERE p.id = 7
GROUP BY c.id
