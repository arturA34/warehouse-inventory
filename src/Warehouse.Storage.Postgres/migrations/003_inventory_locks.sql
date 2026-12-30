-- Older clients may still be writing while this version is being installed.
-- Do not allow a new inventory between the backfill and trigger installation.
LOCK TABLE inventories, inventory_lines IN SHARE ROW EXCLUSIVE MODE;

-- Rebuild the derived ownership map from v2 data. A conflicting pair must
-- abort the migration rather than silently choosing one of two active owners.
DELETE FROM inventory_locks;
INSERT INTO inventory_locks (warehouse_id, product_id, inventory_id)
SELECT i.warehouse_id, l.product_id, i.id FROM inventories i
JOIN inventory_lines l ON l.inventory_id = i.id WHERE i.status = 0;

CREATE INDEX ix_inventory_locks_owner ON inventory_locks (inventory_id, product_id);

-- Acquire on the inventory line, not the stock row (which may not exist).
CREATE FUNCTION sync_inventory_line_lock() RETURNS trigger AS $$
BEGIN
  IF TG_OP = 'INSERT' THEN
    INSERT INTO inventory_locks (warehouse_id, product_id, inventory_id)
    SELECT warehouse_id, NEW.product_id, id FROM inventories
    WHERE id = NEW.inventory_id AND status = 0;
  ELSE
    DELETE FROM inventory_locks
    WHERE inventory_id = OLD.inventory_id AND product_id = OLD.product_id;
  END IF;
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

CREATE TRIGGER inventory_line_lock AFTER INSERT OR DELETE ON inventory_lines
FOR EACH ROW EXECUTE FUNCTION sync_inventory_line_lock();

CREATE FUNCTION release_inventory_locks() RETURNS trigger AS $$
BEGIN
  DELETE FROM inventory_locks WHERE inventory_id = NEW.id;
  RETURN NULL;
END;
$$ LANGUAGE plpgsql;

CREATE TRIGGER inventory_closed_unlock AFTER UPDATE OF status ON inventories
FOR EACH ROW WHEN (OLD.status = 0 AND NEW.status <> 0)
EXECUTE FUNCTION release_inventory_locks();
