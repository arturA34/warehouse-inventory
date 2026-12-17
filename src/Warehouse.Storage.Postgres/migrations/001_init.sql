CREATE TABLE products (
  id uuid PRIMARY KEY,
  sku text NOT NULL,
  sku_key text NOT NULL UNIQUE,
  barcode text NOT NULL UNIQUE,
  name text NOT NULL,
  unit text NOT NULL,
  is_active boolean NOT NULL
);

CREATE TABLE warehouses (
  id uuid PRIMARY KEY,
  name text NOT NULL,
  name_key text NOT NULL UNIQUE,
  is_active boolean NOT NULL
);

CREATE TABLE users (
  id uuid PRIMARY KEY,
  login text NOT NULL,
  login_key text NOT NULL UNIQUE,
  password_hash text NOT NULL,
  role integer NOT NULL,
  failed_attempts integer NOT NULL,
  is_enabled boolean NOT NULL
);

CREATE TABLE stock (
  warehouse_id uuid NOT NULL REFERENCES warehouses(id),
  product_id uuid NOT NULL REFERENCES products(id),
  quantity numeric NOT NULL,
  value numeric NOT NULL,
  PRIMARY KEY (warehouse_id, product_id)
);

CREATE TABLE minimums (
  id uuid PRIMARY KEY,
  warehouse_id uuid NOT NULL REFERENCES warehouses(id),
  product_id uuid NOT NULL REFERENCES products(id),
  quantity numeric NOT NULL,
  UNIQUE (warehouse_id, product_id)
);

CREATE TABLE documents (
  id uuid PRIMARY KEY,
  kind integer NOT NULL,
  warehouse_id uuid NOT NULL REFERENCES warehouses(id),
  destination_id uuid REFERENCES warehouses(id),
  inventory_id uuid,
  status integer NOT NULL,
  number bigint UNIQUE,
  created_at bigint NOT NULL,
  posted_at bigint,
  reversed_at bigint
);

CREATE TABLE document_lines (
  document_id uuid NOT NULL REFERENCES documents(id),
  product_id uuid NOT NULL REFERENCES products(id),
  quantity numeric NOT NULL,
  unit_cost numeric,
  PRIMARY KEY (document_id, product_id)
);

CREATE TABLE movements (
  id uuid PRIMARY KEY,
  document_id uuid NOT NULL REFERENCES documents(id),
  warehouse_id uuid NOT NULL REFERENCES warehouses(id),
  product_id uuid NOT NULL REFERENCES products(id),
  quantity numeric NOT NULL,
  value numeric NOT NULL,
  occurred_at bigint NOT NULL,
  reverses_movement_id uuid REFERENCES movements(id)
);
CREATE INDEX ix_movements_document ON movements(document_id);
CREATE INDEX ix_movements_product ON movements(product_id);
CREATE INDEX ix_movements_time ON movements(occurred_at);

CREATE TABLE inventories (
  id uuid PRIMARY KEY,
  warehouse_id uuid NOT NULL REFERENCES warehouses(id),
  status integer NOT NULL,
  started_at bigint NOT NULL,
  finished_at bigint
);

CREATE TABLE inventory_lines (
  inventory_id uuid NOT NULL REFERENCES inventories(id),
  product_id uuid NOT NULL REFERENCES products(id),
  book_quantity numeric NOT NULL,
  book_value numeric NOT NULL,
  actual_quantity numeric,
  surplus_unit_cost numeric,
  PRIMARY KEY (inventory_id, product_id)
);

CREATE TABLE inventory_adjustments (
  inventory_id uuid NOT NULL REFERENCES inventories(id),
  position integer NOT NULL,
  document_id uuid NOT NULL REFERENCES documents(id),
  PRIMARY KEY (inventory_id, position)
);

-- Позиция заблокирована активной ревизией, в том числе при нулевом остатке
CREATE TABLE inventory_locks (
  warehouse_id uuid NOT NULL REFERENCES warehouses(id),
  product_id uuid NOT NULL REFERENCES products(id),
  inventory_id uuid NOT NULL REFERENCES inventories(id),
  PRIMARY KEY (warehouse_id, product_id)
);

CREATE TABLE audit (
  id uuid PRIMARY KEY,
  actor_id uuid,
  action text NOT NULL,
  entity_id uuid,
  occurred_at bigint NOT NULL
);
CREATE INDEX ix_audit_time ON audit(occurred_at);

CREATE TABLE counters (
  name text PRIMARY KEY,
  value bigint NOT NULL
);
INSERT INTO counters (name, value) VALUES ('document_number', 0);

-- Движения и аудит можно только добавлять
CREATE FUNCTION forbid_change() RETURNS trigger AS $$
BEGIN
  RAISE EXCEPTION 'append-only table';
END;
$$ LANGUAGE plpgsql;

CREATE TRIGGER movements_append_only BEFORE UPDATE OR DELETE ON movements
  FOR EACH ROW EXECUTE FUNCTION forbid_change();
CREATE TRIGGER audit_append_only BEFORE UPDATE OR DELETE ON audit
  FOR EACH ROW EXECUTE FUNCTION forbid_change();