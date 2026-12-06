-- Privacy-filtered evidence export for a DBA-authorized connection.
-- Run in a read-only transaction. This script contains SELECT statements only.
BEGIN TRANSACTION READ ONLY;

-- One row per cycle. IDs are opaque links for reconciliation; no names,
-- usernames, email addresses, auth data, audit actor IDs, or free-text notes.
SELECT e.id AS enrollment_id,
       e.course_id,
       e.training_class_id,
       c.course_type,
       e.enrolled_at,
       e.due_date,
       e.state,
       e.progress_percent,
       e.completed_at,
       e.policy_time_zone,
       e.policy_assigned_on,
       e.policy_regulation_id,
       e.policy_due_days,
       e.policy_max_retakes,
       e.policy_min_attendance_pct,
       e.policy_provenance,
       (SELECT count(*) FROM quiz_attempt qa WHERE qa.enrollment_id=e.id) AS quiz_attempt_count,
       (SELECT count(*) FROM certificate cert WHERE cert.course_id=e.course_id AND cert.user_id=e.user_id) AS related_certificate_count
FROM enrollment e
JOIN course c ON c.id=e.course_id
ORDER BY e.id;

-- Regulation rows as currently stored. A current row is not by itself proof
-- of its historical values.
SELECT id AS regulation_id, course_type, mandatory_for_role, prerequisite_type,
       due_days, max_retakes, min_attendance_pct, effective_from
FROM training_regulation
ORDER BY course_type, effective_from, id;

-- Append-only audit sequence, with only policy-bearing whitelisted JSON keys.
-- Missing events indicate incomplete evidence, not proof of direct SQL edits.
SELECT id AS audit_id, entity_type, entity_id, action, created_at,
       CASE WHEN entity_type='TrainingRegulation' THEN
           jsonb_strip_nulls(jsonb_build_object(
             'courseType', payload_json->'courseType',
             'mandatoryForRole', payload_json->'mandatoryForRole',
             'prerequisiteType', payload_json->'prerequisiteType',
             'dueDays', payload_json->'dueDays',
             'maxRetakes', payload_json->'maxRetakes',
             'minAttendancePct', payload_json->'minAttendancePct',
             'effectiveFrom', payload_json->'effectiveFrom'))
            ELSE NULL END AS regulation_values,
       CASE WHEN entity_type='Enrollment' THEN
           jsonb_strip_nulls(jsonb_build_object(
             'policy', payload_json->'policy',
             'previousCyclePolicy', payload_json->'previousCycle'->'policy',
             'regulationId', payload_json->'regulationId',
             'dueDate', payload_json->'dueDate'))
            ELSE NULL END AS cycle_policy_evidence
FROM audit_log
WHERE entity_type IN ('TrainingRegulation', 'Enrollment')
ORDER BY created_at, id;

-- Quality indicators only. These do not infer why a regulation/audit gap exists.
SELECT 'regulations_without_audit_event' AS check_name,
       count(*) AS affected_count
FROM training_regulation tr
WHERE NOT EXISTS (
    SELECT 1 FROM audit_log a
    WHERE a.entity_type='TrainingRegulation' AND a.entity_id=tr.id
)
UNION ALL
SELECT 'cycles_without_assignment_audit', count(*)
FROM enrollment e
WHERE NOT EXISTS (
    SELECT 1 FROM audit_log a
    WHERE a.entity_type='Enrollment' AND a.entity_id=e.id
      AND a.action IN ('ASSIGN', 'OPEN_CLASS', 'OPEN')
);

ROLLBACK;
