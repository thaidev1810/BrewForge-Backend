-- Workshop requirements are opt-in for NEW learning cycles only.
CREATE TABLE IF NOT EXISTS workshop_requirement (
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, course_id bigint NOT NULL REFERENCES course(id),
 recipe_version_id bigint REFERENCES recipe_version(id), name varchar(160) NOT NULL,
 skill varchar(300) NOT NULL, duration_minutes integer NOT NULL CHECK(duration_minutes>0),
 mandatory boolean NOT NULL, pass_criteria varchar(1000) NOT NULL, critical_skills_json text NOT NULL, preparation_module_ids_json text NOT NULL DEFAULT '[]'
);
ALTER TABLE workshop_requirement ADD COLUMN IF NOT EXISTS preparation_module_ids_json text NOT NULL DEFAULT '[]';
CREATE TABLE IF NOT EXISTS workshop_enrollment_requirement (
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, enrollment_id bigint NOT NULL REFERENCES enrollment(id),
 requirement_id bigint NOT NULL REFERENCES workshop_requirement(id), UNIQUE(enrollment_id,requirement_id)
);
CREATE OR REPLACE FUNCTION snapshot_workshop_requirements() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 INSERT INTO workshop_enrollment_requirement(enrollment_id,requirement_id)
 SELECT NEW.id,r.id FROM workshop_requirement r JOIN course c ON c.id=NEW.course_id
 WHERE r.course_id=NEW.course_id AND r.mandatory AND r.recipe_version_id IS NOT DISTINCT FROM c.recipe_version_id;
 RETURN NEW;
END $$;
DROP TRIGGER IF EXISTS enrollment_workshop_policy ON enrollment;
CREATE TRIGGER enrollment_workshop_policy AFTER INSERT ON enrollment FOR EACH ROW EXECUTE FUNCTION snapshot_workshop_requirements();
CREATE TABLE IF NOT EXISTS workshop_session (
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, requirement_id bigint NOT NULL REFERENCES workshop_requirement(id),
 course_id bigint NOT NULL REFERENCES course(id), recipe_version_id bigint REFERENCES recipe_version(id),
 branch_id bigint NOT NULL REFERENCES branch(id), starts_at timestamptz, ends_at timestamptz,
 time_zone varchar(80) NOT NULL, room varchar(160) NOT NULL, address varchar(500) NOT NULL,
 capacity integer NOT NULL CHECK(capacity>0), trainer_id bigint REFERENCES app_user(id),
 state varchar(30) NOT NULL CHECK(state IN ('DRAFT','WAITING_TRAINER','AWAITING_ACCEPTANCE','CONFIRMED','CANCELLED')),
 equipment_class varchar(60), asset_id bigint REFERENCES branch_asset(id),
 reason varchar(1000) NOT NULL, created_by bigint NOT NULL REFERENCES app_user(id), updated_at timestamptz NOT NULL,
 CHECK(ends_at>starts_at)
);
ALTER TABLE workshop_session ALTER COLUMN starts_at DROP NOT NULL;
ALTER TABLE workshop_session ALTER COLUMN ends_at DROP NOT NULL;
DO $$ BEGIN
 IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname='ck_workshop_confirmed_time') THEN
  ALTER TABLE workshop_session ADD CONSTRAINT ck_workshop_confirmed_time CHECK(state='DRAFT' OR (starts_at IS NOT NULL AND ends_at IS NOT NULL));
 END IF;
END $$;
CREATE TABLE IF NOT EXISTS workshop_participant (
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, session_id bigint NOT NULL REFERENCES workshop_session(id),
 enrollment_id bigint NOT NULL REFERENCES enrollment(id), cycle_started_at timestamptz NOT NULL, attendance varchar(12) CHECK(attendance IN ('PRESENT','ABSENT','EXCUSED')),
 skills_json text, reason varchar(1000), confirmed_by bigint REFERENCES app_user(id), updated_at timestamptz,
 UNIQUE(session_id,enrollment_id)
);
ALTER TABLE workshop_participant ADD COLUMN IF NOT EXISTS cycle_started_at timestamptz;
UPDATE workshop_participant p SET cycle_started_at=e.enrolled_at FROM enrollment e WHERE e.id=p.enrollment_id AND p.cycle_started_at IS NULL;
ALTER TABLE workshop_participant ALTER COLUMN cycle_started_at SET NOT NULL;
CREATE TABLE IF NOT EXISTS workshop_teaching_scope (
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, trainer_id bigint NOT NULL REFERENCES app_user(id),
 branch_id bigint NOT NULL REFERENCES branch(id), confirmed_by bigint NOT NULL REFERENCES app_user(id),
 UNIQUE(trainer_id,branch_id)
);
CREATE TABLE IF NOT EXISTS workshop_usage (
 id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, session_id bigint NOT NULL REFERENCES workshop_session(id),
 ingredient_id bigint NOT NULL REFERENCES ingredient(id), quantity numeric(14,3) NOT NULL CHECK(quantity>=0),
 UNIQUE(session_id,ingredient_id)
);
