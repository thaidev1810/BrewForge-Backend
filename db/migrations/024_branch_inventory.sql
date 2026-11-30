-- Branch stock ledger. Existing receipts/counts remain authoritative historical evidence.
-- No invented lots/expiry and no retrospective debit of pre-migration sales.
CREATE TABLE IF NOT EXISTS stock_lot (
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 branch_id bigint NOT NULL REFERENCES branch(id), ingredient_id bigint NOT NULL REFERENCES ingredient(id),
 lot_code varchar(80) NOT NULL, expires_on date, received_on date NOT NULL,
 location varchar(12) NOT NULL CHECK(location IN ('STORE','COUNTER','TRANSIT','REVIEW')),
 quantity numeric(14,3) NOT NULL CHECK(quantity>=0),
 created_by bigint NOT NULL REFERENCES app_user(id), updated_at timestamptz NOT NULL,
 CHECK(location='REVIEW' OR expires_on IS NOT NULL)
);
CREATE INDEX IF NOT EXISTS ix_stock_lot_fefo ON stock_lot(branch_id,ingredient_id,location,expires_on,id);
CREATE TABLE IF NOT EXISTS stock_entry (
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 branch_id bigint NOT NULL REFERENCES branch(id), ingredient_id bigint NOT NULL REFERENCES ingredient(id),
 lot_id bigint REFERENCES stock_lot(id), sales_record_id bigint REFERENCES sales_record(id),
 quantity numeric(14,3) NOT NULL, reason varchar(40) NOT NULL, reference varchar(200) NOT NULL,
 reverses_id bigint REFERENCES stock_entry(id), recorded_by bigint NOT NULL REFERENCES app_user(id),
 created_at timestamptz NOT NULL, business_date date NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_stock_entry_sale ON stock_entry(sales_record_id,ingredient_id,id);
CREATE TABLE IF NOT EXISTS sales_stock_basis (
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
 sales_record_id bigint NOT NULL REFERENCES sales_record(id), ingredient_id bigint NOT NULL REFERENCES ingredient(id),
 per_cup numeric(14,3) NOT NULL, unit varchar(12) NOT NULL,
 UNIQUE(sales_record_id,ingredient_id)
);
CREATE TABLE IF NOT EXISTS branch_asset (
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, branch_id bigint NOT NULL REFERENCES branch(id),
 equipment_class varchar(60) NOT NULL REFERENCES standard_equipment(equipment_class),
 asset_code varchar(80) NOT NULL UNIQUE, location varchar(120) NOT NULL,
 status varchar(20) NOT NULL CHECK(status IN ('WORKING','BROKEN','MAINTENANCE','TRANSFERRED')),
 reason varchar(500) NOT NULL, confirmed_by bigint NOT NULL REFERENCES app_user(id), updated_at timestamptz NOT NULL
);
CREATE TABLE IF NOT EXISTS service_hold (
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, branch_id bigint NOT NULL REFERENCES branch(id),
 recipe_id bigint REFERENCES recipe(id), ingredient_id bigint REFERENCES ingredient(id),
 active boolean NOT NULL, reason varchar(500) NOT NULL, confirmed_by bigint NOT NULL REFERENCES app_user(id),
 updated_at timestamptz NOT NULL, CHECK ((recipe_id IS NULL) <> (ingredient_id IS NULL))
);
CREATE TABLE IF NOT EXISTS stock_transfer (
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, source_branch_id bigint NOT NULL REFERENCES branch(id),
 destination_branch_id bigint NOT NULL REFERENCES branch(id), lot_id bigint NOT NULL REFERENCES stock_lot(id),
 quantity numeric(14,3) NOT NULL CHECK(quantity>0), received numeric(14,3),
 status varchar(16) NOT NULL CHECK(status IN ('IN_TRANSIT','RECEIVED')),
 reason varchar(500) NOT NULL, recorded_by bigint NOT NULL REFERENCES app_user(id),
 confirmed_by bigint REFERENCES app_user(id), created_at timestamptz NOT NULL,
 CHECK(source_branch_id<>destination_branch_id), CHECK(received IS NULL OR (received>=0 AND received<=quantity))
);
CREATE TABLE IF NOT EXISTS stock_command (
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, branch_id bigint NOT NULL REFERENCES branch(id),
 command_key varchar(200) NOT NULL, payload_hash varchar(64) NOT NULL, result_id bigint NOT NULL,
 UNIQUE(branch_id,command_key)
);
-- Explicit marker: old stock lacks confirmed location/lot/expiry. It is never sellable.
INSERT INTO stock_lot(branch_id,ingredient_id,lot_code,expires_on,received_on,location,quantity,created_by,updated_at)
SELECT DISTINCT ON (branch_id,ingredient_id) branch_id,ingredient_id,'LEGACY-COUNT-'||id,NULL,counted_on,'REVIEW',quantity,recorded_by,created_at
FROM stock_count c WHERE NOT EXISTS (SELECT 1 FROM schema_script_log WHERE name='024_branch_inventory.sql') AND NOT EXISTS (SELECT 1 FROM stock_lot l WHERE l.branch_id=c.branch_id AND l.ingredient_id=c.ingredient_id AND l.location='REVIEW') ORDER BY branch_id,ingredient_id,counted_on DESC,id DESC;

CREATE OR REPLACE FUNCTION stock_in_base(q numeric, source text, target text) RETURNS numeric LANGUAGE sql IMMUTABLE AS $$
 SELECT CASE WHEN lower(source)=lower(target) THEN q
 WHEN lower(source)='kg' AND target='g' THEN q*1000
 WHEN lower(source)='mg' AND target='g' THEN q/1000
 WHEN lower(source) IN ('l','litre','liter') AND target='ml' THEN q*1000
 ELSE NULL END
$$;
-- One accounting path for manual sales, corrections and POS. A row update serializes writers;
-- lock per branch also serializes allocation against receipts, moves and physical counts.
CREATE OR REPLACE FUNCTION account_sale_stock() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE basis record; bucket record; allocation record; needed numeric; take_qty numeric; delta integer;
 cutoff bigint; prior_cups integer; restored numeric;
BEGIN
 PERFORM pg_advisory_xact_lock(hashtextextended('branch-stock:'||NEW.branch_id,0));
 prior_cups := CASE WHEN TG_OP='INSERT' THEN 0 ELSE OLD.cups_sold END;
 delta := NEW.cups_sold-prior_cups;
 IF delta<>0 AND EXISTS (SELECT 1 FROM recipe_variant WHERE recipe_version_id=NEW.recipe_version_id) THEN
   INSERT INTO stock_entry(branch_id,ingredient_id,sales_record_id,quantity,reason,reference,recorded_by,created_at,business_date)
   SELECT NEW.branch_id,si.ingredient_id,NEW.id,0,'VARIANT_MIX_REVIEW','BASE_PORTION_ESTIMATE; SOP:'||NEW.recipe_version_id||'; reconcile actual size mix',NEW.recorded_by,NEW.recorded_at,NEW.trading_date
   FROM recipe_step rs JOIN step_ingredient si ON si.step_id=rs.id WHERE rs.recipe_version_id=NEW.recipe_version_id GROUP BY si.ingredient_id;
 END IF;
 IF delta<>0 AND EXISTS (
   SELECT 1 FROM audit_log a JOIN branch_launch_status l ON l.id=a.entity_id
   WHERE a.entity_type='BranchLaunchStatus' AND a.action='MOVE_VERSION'
     AND l.branch_id=NEW.branch_id AND l.recipe_id=NEW.recipe_id
     AND (a.created_at AT TIME ZONE 'Asia/Ho_Chi_Minh')::date=NEW.trading_date
 ) THEN
   INSERT INTO stock_entry(branch_id,ingredient_id,sales_record_id,quantity,reason,reference,recorded_by,created_at,business_date)
   SELECT NEW.branch_id,si.ingredient_id,NEW.id,0,'SOP_DAY_REVIEW','Daily total uses stored version:'||NEW.recipe_version_id||'; reconcile intra-day SOP mix',NEW.recorded_by,NEW.recorded_at,NEW.trading_date
   FROM recipe_step rs JOIN step_ingredient si ON si.step_id=rs.id WHERE rs.recipe_version_id=NEW.recipe_version_id GROUP BY si.ingredient_id;
 END IF;
 INSERT INTO sales_stock_basis(sales_record_id,ingredient_id,per_cup,unit)
 SELECT NEW.id,si.ingredient_id,round(sum(stock_in_base(si.quantity,si.unit,i.unit)),3),i.unit
 FROM recipe_step rs JOIN step_ingredient si ON si.step_id=rs.id JOIN ingredient i ON i.id=si.ingredient_id
 WHERE rs.recipe_version_id=NEW.recipe_version_id
 GROUP BY si.ingredient_id,i.unit ON CONFLICT DO NOTHING;
 FOR basis IN SELECT * FROM sales_stock_basis WHERE sales_record_id=NEW.id LOOP
   needed := round(basis.per_cup*delta,3);
   SELECT id INTO cutoff FROM stock_count WHERE branch_id=NEW.branch_id AND ingredient_id=basis.ingredient_id
     AND counted_on>=NEW.trading_date ORDER BY counted_on DESC,id DESC LIMIT 1;
   IF cutoff IS NOT NULL THEN
     INSERT INTO stock_entry(branch_id,ingredient_id,sales_record_id,quantity,reason,reference,recorded_by,created_at,business_date)
     VALUES(NEW.branch_id,basis.ingredient_id,NEW.id,-needed,'COUNT_RECONCILIATION','stock-count:'||cutoff,NEW.recorded_by,NEW.recorded_at,NEW.trading_date);
     CONTINUE;
   END IF;
   IF needed>0 THEN
     FOR bucket IN SELECT * FROM stock_lot WHERE branch_id=NEW.branch_id AND ingredient_id=basis.ingredient_id
       AND location='COUNTER' AND expires_on>=NEW.trading_date AND received_on<=NEW.trading_date AND quantity>0
       ORDER BY expires_on,id FOR UPDATE LOOP
       take_qty := least(needed,bucket.quantity);
       UPDATE stock_lot SET quantity=quantity-take_qty,updated_at=NEW.recorded_at WHERE id=bucket.id;
       INSERT INTO stock_entry(branch_id,ingredient_id,lot_id,sales_record_id,quantity,reason,reference,recorded_by,created_at,business_date)
       VALUES(NEW.branch_id,basis.ingredient_id,bucket.id,NEW.id,-take_qty,'SALE_ESTIMATED_FEFO','SOP:'||NEW.recipe_version_id,NEW.recorded_by,NEW.recorded_at,NEW.trading_date);
       needed:=needed-take_qty;
       EXIT WHEN needed=0;
     END LOOP;
     IF needed>0 THEN
       INSERT INTO stock_entry(branch_id,ingredient_id,sales_record_id,quantity,reason,reference,recorded_by,created_at,business_date)
       VALUES(NEW.branch_id,basis.ingredient_id,NEW.id,-needed,'UNRECONCILED','SOP:'||NEW.recipe_version_id,NEW.recorded_by,NEW.recorded_at,NEW.trading_date);
     END IF;
   ELSIF needed<0 THEN
     needed:=-needed;
     FOR allocation IN SELECT e.*, -e.quantity-coalesce((SELECT sum(r.quantity) FROM stock_entry r WHERE r.reverses_id=e.id),0) AS remaining
       FROM stock_entry e WHERE sales_record_id=NEW.id AND ingredient_id=basis.ingredient_id AND quantity<0
       AND reason IN ('SALE_ESTIMATED_FEFO','UNRECONCILED') ORDER BY id DESC LOOP
       take_qty:=least(needed,allocation.remaining);
       CONTINUE WHEN take_qty<=0;
       IF allocation.lot_id IS NOT NULL THEN
         UPDATE stock_lot SET quantity=quantity+take_qty,updated_at=NEW.recorded_at WHERE id=allocation.lot_id;
       END IF;
       INSERT INTO stock_entry(branch_id,ingredient_id,lot_id,sales_record_id,quantity,reason,reference,reverses_id,recorded_by,created_at,business_date)
       VALUES(NEW.branch_id,basis.ingredient_id,allocation.lot_id,NEW.id,take_qty,'SALE_REVERSAL','original:'||allocation.id,allocation.id,NEW.recorded_by,NEW.recorded_at,NEW.trading_date);
       needed:=needed-take_qty;
       EXIT WHEN needed=0;
     END LOOP;
     IF needed>0 THEN
       INSERT INTO stock_entry(branch_id,ingredient_id,sales_record_id,quantity,reason,reference,recorded_by,created_at,business_date)
       VALUES(NEW.branch_id,basis.ingredient_id,NEW.id,needed,'LEGACY_RECONCILIATION','No original allocation; no stock created',NEW.recorded_by,NEW.recorded_at,NEW.trading_date);
     END IF;
   END IF;
 END LOOP;
 RETURN NEW;
END $$;
DROP TRIGGER IF EXISTS sales_stock_accounting ON sales_record;
CREATE TRIGGER sales_stock_accounting AFTER INSERT OR UPDATE OF cups_sold ON sales_record FOR EACH ROW EXECUTE FUNCTION account_sale_stock();
