ALTER TABLE document_lines ADD COLUMN position integer NOT NULL DEFAULT 0;
ALTER TABLE inventory_lines ADD COLUMN position integer NOT NULL DEFAULT 0;
