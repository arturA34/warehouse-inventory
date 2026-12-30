-- Apply as the schema owner in the target database after migrations.
-- Create inventory_client as a non-owner LOGIN without superuser/createdb/createrole.
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
GRANT USAGE ON SCHEMA public TO inventory_client;
GRANT SELECT, INSERT, UPDATE ON products, warehouses, minimums, documents, inventories, stock, users TO inventory_client;
GRANT SELECT, INSERT, DELETE ON document_lines, inventory_lines, inventory_adjustments TO inventory_client;
GRANT SELECT, INSERT ON movements, audit TO inventory_client;
GRANT SELECT, UPDATE ON counters TO inventory_client;
-- The v3 revision-lock triggers operate with the runtime role's rights.
GRANT SELECT, INSERT, DELETE ON inventory_locks TO inventory_client;
