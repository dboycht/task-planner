BEGIN;

CREATE SCHEMA IF NOT EXISTS task_planner;
REVOKE ALL ON SCHEMA task_planner FROM PUBLIC, anon, authenticated;

CREATE TABLE IF NOT EXISTS task_planner.instance (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    id uuid NOT NULL DEFAULT gen_random_uuid()
);
INSERT INTO task_planner.instance DEFAULT VALUES ON CONFLICT DO NOTHING;

CREATE TABLE IF NOT EXISTS task_planner.accounts (
    owner_id text PRIMARY KEY,
    cursor bigint NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS task_planner.changes (
    owner_id text NOT NULL REFERENCES task_planner.accounts(owner_id),
    cursor bigint NOT NULL,
    task_id uuid NOT NULL,
    operation_id uuid NOT NULL,
    request jsonb NOT NULL,
    snapshot jsonb NOT NULL,
    PRIMARY KEY (owner_id, cursor),
    UNIQUE (owner_id, operation_id)
);
CREATE INDEX IF NOT EXISTS task_planner_latest
    ON task_planner.changes (owner_id, task_id, cursor DESC);

REVOKE ALL ON ALL TABLES IN SCHEMA task_planner FROM PUBLIC, anon, authenticated;

CREATE OR REPLACE FUNCTION task_planner.reply(code integer, payload jsonb)
RETURNS jsonb LANGUAGE sql IMMUTABLE SET search_path = pg_catalog AS $$
    SELECT jsonb_build_object('status', code, 'body', payload);
$$;

CREATE OR REPLACE FUNCTION task_planner.failure(code integer, reason text)
RETURNS jsonb LANGUAGE sql IMMUTABLE SET search_path = pg_catalog AS $$
    SELECT task_planner.reply(code, jsonb_build_object('error', reason));
$$;

CREATE OR REPLACE FUNCTION task_planner.validate_task(task jsonb)
RETURNS text LANGUAGE plpgsql IMMUTABLE SET search_path = pg_catalog AS $$
DECLARE
    field text;
    point jsonb;
BEGIN
    IF jsonb_typeof(task->'title') <> 'string' OR btrim(task->>'title') = '' THEN
        RETURN 'title_required';
    END IF;
    IF task->>'status' IS NULL OR task->>'status' NOT IN ('TODO', 'DOING', 'DONE') THEN
        RETURN 'invalid_status';
    END IF;
    IF jsonb_typeof(task->'priority') <> 'number'
       OR task->>'priority' !~ '^[0-9]{1,3}$' OR (task->>'priority')::numeric > 100 THEN
        RETURN 'invalid_priority';
    END IF;
    FOREACH field IN ARRAY ARRAY['startTime','dueTime','completedAt'] LOOP
        IF task->field <> 'null' AND (
            jsonb_typeof(task->field) <> 'number' OR task->>field !~ '^-?[0-9]{1,16}$'
            OR abs((task->>field)::numeric) > 9007199254740991
        ) THEN RETURN 'invalid_timestamp'; END IF;
    END LOOP;
    IF (task->>'startTime')::bigint > (task->>'dueTime')::bigint THEN
        RETURN 'due_before_start';
    END IF;
    IF jsonb_typeof(task->'tags') <> 'array' THEN RETURN 'invalid_tags'; END IF;
    IF EXISTS (SELECT FROM jsonb_array_elements(task->'tags') AS t(value)
               WHERE jsonb_typeof(t.value) <> 'string') THEN RETURN 'invalid_tags'; END IF;
    IF jsonb_typeof(task->'description') <> 'string' THEN RETURN 'invalid_text_field'; END IF;
    FOREACH field IN ARRAY ARRAY['recurRule','recurGroup','timeZone'] LOOP
        IF jsonb_typeof(task->field) NOT IN ('null', 'string') THEN RETURN 'invalid_text_field'; END IF;
    END LOOP;
    IF jsonb_typeof(task->'reminderPolicy') <> 'array' THEN RETURN 'invalid_reminder_policy'; END IF;
    FOR point IN SELECT value FROM jsonb_array_elements(task->'reminderPolicy') LOOP
        IF jsonb_typeof(point) <> 'object' OR NOT point ?& ARRAY['anchor','offsetMinutes']
           OR point - ARRAY['anchor','offsetMinutes'] <> '{}'::jsonb
           OR point->>'anchor' IS NULL OR point->>'anchor' NOT IN ('START','DUE')
           OR jsonb_typeof(point->'offsetMinutes') <> 'number'
           OR point->>'offsetMinutes' !~ '^[0-9]{1,10}$'
           OR (point->>'offsetMinutes')::numeric > 2147483647
        THEN RETURN 'invalid_reminder_policy'; END IF;
    END LOOP;
    RETURN NULL;
END;
$$;

CREATE OR REPLACE FUNCTION public.task_planner_sync_v1(action text, args jsonb)
RETURNS jsonb LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE
    claims jsonb := coalesce(nullif(current_setting('request.jwt.claims', true), ''), '{}')::jsonb;
    owner text;
    instance_id uuid;
    task_id_arg uuid;
    operation uuid;
    base_version bigint;
    position bigint;
    previous task_planner.changes%ROWTYPE;
    saved jsonb;
    packet jsonb;
    updated jsonb;
    patch jsonb;
    issue text;
    now_ms bigint;
    defaults constant jsonb := '{"description":"","startTime":null,"dueTime":null,"priority":50,"status":"TODO","tags":[],"reminderPolicy":[],"recurRule":null,"recurGroup":null,"timeZone":null,"completedAt":null,"title":""}';
BEGIN
    IF claims->>'role' IS DISTINCT FROM 'authenticated' THEN
        RETURN task_planner.failure(401, 'invalid_session');
    END IF;
    owner := auth.uid()::text;
    IF owner IS NULL OR NOT EXISTS (SELECT FROM task_planner.accounts a WHERE a.owner_id = owner) THEN
        RETURN task_planner.failure(403, 'account_not_enabled');
    END IF;
    IF jsonb_typeof(args) IS DISTINCT FROM 'object' OR pg_column_size(args) > 131072 THEN
        RETURN task_planner.failure(400, 'invalid_request');
    END IF;
    SELECT id INTO STRICT instance_id FROM task_planner.instance;
    IF action = 'changes' THEN
        IF args->>'after' IS NULL OR args->>'after' !~ '^[0-9]{1,19}$' THEN
            RETURN task_planner.failure(400, 'invalid_cursor');
        END IF;
        position := (args->>'after')::bigint;
        RETURN task_planner.reply(200, (
            SELECT jsonb_build_object(
                'changes', coalesce(jsonb_agg(snapshot ORDER BY cursor) FILTER (WHERE ordinal <= 100), '[]'),
                'cursor', coalesce(max(cursor) FILTER (WHERE ordinal <= 100), position),
                'hasMore', count(*) > 100,
                'databaseId', instance_id
            )
            FROM (SELECT cursor, snapshot, row_number() OVER (ORDER BY cursor) AS ordinal
                  FROM task_planner.changes
                  WHERE owner_id = owner AND cursor > position ORDER BY cursor LIMIT 101) AS page
        ));
    END IF;
    IF action NOT IN ('get','put','delete') OR args->>'id' IS NULL THEN
        RETURN task_planner.failure(404, 'route_not_found');
    END IF;
    task_id_arg := (args->>'id')::uuid;
    IF action <> 'get' THEN
        IF args->>'operationId' IS NULL OR jsonb_typeof(args->'baseVersion') IS DISTINCT FROM 'number'
           OR args->>'baseVersion' !~ '^[0-9]{1,16}$' THEN
            RETURN task_planner.failure(400, 'invalid_write_fields');
        END IF;
        operation := (args->>'operationId')::uuid;
        base_version := (args->>'baseVersion')::bigint;
        IF base_version >= 9007199254740991 THEN RETURN task_planner.failure(400, 'invalid_base_version'); END IF;
        IF (action = 'delete' AND args - ARRAY['id','operationId','baseVersion'] <> '{}'::jsonb)
           OR (action = 'put' AND args - ARRAY['id','operationId','baseVersion','patch'] <> '{}'::jsonb) THEN
            RETURN task_planner.failure(400, 'invalid_write_fields');
        END IF;
        -- The row lock orders cursor allocation and commit for this account.
        SELECT cursor INTO STRICT position FROM task_planner.accounts WHERE owner_id = owner FOR UPDATE;
        packet := jsonb_build_array(action, args);
        SELECT * INTO previous FROM task_planner.changes WHERE owner_id = owner AND operation_id = operation;
        IF FOUND THEN
            IF previous.request <> packet THEN RETURN task_planner.failure(409, 'operation_id_reused'); END IF;
            RETURN task_planner.reply(200, previous.snapshot);
        END IF;
    END IF;
    SELECT snapshot INTO saved FROM task_planner.changes
        WHERE owner_id = owner AND task_id = task_id_arg ORDER BY cursor DESC LIMIT 1;
    IF action = 'get' THEN
        IF saved IS NULL OR (saved->>'deleted')::boolean THEN
            RETURN task_planner.failure(404, 'task_not_found');
        END IF;
        RETURN task_planner.reply(200, saved);
    END IF;
    IF (saved->>'deleted')::boolean THEN
        RETURN task_planner.reply(410, jsonb_build_object('error','task_deleted','current',saved));
    END IF;
    IF saved IS NULL AND (base_version <> 0 OR action = 'delete') THEN
        RETURN task_planner.failure(404, 'task_not_found');
    END IF;
    IF (saved->>'version')::bigint <> base_version THEN
        RETURN task_planner.reply(409, jsonb_build_object('error','version_conflict','current',saved));
    END IF;
    now_ms := floor(extract(epoch FROM clock_timestamp()) * 1000)::bigint;
    updated := jsonb_build_object('id', task_id_arg, 'version', base_version + 1,
                                  'updatedAt', now_ms, 'deleted', action = 'delete');
    IF action = 'put' THEN
        patch := args->'patch';
        IF jsonb_typeof(patch) IS DISTINCT FROM 'object' OR EXISTS (
            SELECT FROM jsonb_object_keys(patch) AS fields(key) WHERE NOT defaults ? fields.key
        ) THEN RETURN task_planner.failure(400, 'invalid_task_fields'); END IF;
        patch := defaults || coalesce(saved,'{}') || patch;
        issue := task_planner.validate_task(patch);
        IF issue IS NOT NULL THEN RETURN task_planner.failure(400, issue); END IF;
        IF patch->>'status' = 'DONE' THEN
            IF patch->>'completedAt' IS NULL THEN patch := patch || jsonb_build_object('completedAt',now_ms); END IF;
        ELSE
            patch := patch || '{"completedAt":null}';
        END IF;
        updated := patch || updated || jsonb_build_object('createdAt', coalesce(saved->'createdAt',to_jsonb(now_ms)));
    END IF;
    UPDATE task_planner.accounts SET cursor = position + 1 WHERE owner_id = owner;
    INSERT INTO task_planner.changes(owner_id, cursor, task_id, operation_id, request, snapshot)
    VALUES (owner, position + 1, task_id_arg, operation, packet, updated);
    RETURN task_planner.reply(200, updated);
EXCEPTION WHEN invalid_text_representation OR numeric_value_out_of_range THEN
    RETURN task_planner.failure(400, 'invalid_request');
END;
$$;

REVOKE ALL ON FUNCTION public.task_planner_sync_v1(text, jsonb) FROM PUBLIC, anon;
GRANT EXECUTE ON FUNCTION public.task_planner_sync_v1(text, jsonb) TO authenticated;
COMMIT;
