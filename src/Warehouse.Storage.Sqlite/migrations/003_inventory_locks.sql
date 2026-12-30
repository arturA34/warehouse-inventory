-- Rebuild the derived ownership map from v2 data. A conflicting pair must
-- abort the migration rather than silently choosing one of two active owners.
DELETE FROM inventory_locks;
INSERT INTO inventory_locks (warehouse_id, product_id, inventory_id)
SELECT i.warehouse_id, l.product_id, i.id FROM inventories i
JOIN inventory_lines l ON l.inventory_id = i.id WHERE i.status = 0;

CREATE INDEX ix_inventory_locks_owner ON inventory_locks (inventory_id, product_id);

-- The unique pair does not depend on a stock row: zero balances lock too.
CREATE TRIGGER inventory_line_lock AFTER INSERT ON inventory_lines
BEGIN
  INSERT INTO inventory_locks (warehouse_id, product_id, inventory_id)
  SELECT warehouse_id, NEW.product_id, id FROM inventories
  WHERE id = NEW.inventory_id AND status = 0;
END;

CREATE TRIGGER inventory_line_unlock AFTER DELETE ON inventory_lines
BEGIN
  DELETE FROM inventory_locks
  WHERE inventory_id = OLD.inventory_id AND product_id = OLD.product_id;
END;

CREATE TRIGGER inventory_closed_unlock AFTER UPDATE OF status ON inventories
WHEN OLD.status = 0 AND NEW.status <> 0
BEGIN
  DELETE FROM inventory_locks WHERE inventory_id = NEW.id;
END;
