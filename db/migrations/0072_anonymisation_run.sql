-- 0072 anonymisation run, target A (12, 4.3 A, 4.5; F-IMPL-131): the runs of the retention job and what they did, and the overwrite of the personal fields of the document legal
-- snapshot and the order address snapshot once their retention date has passed and no active hold covers them (4.4). The overwrite is the legal L1 exception of 4.3: it is done by the
-- retention role only, once per snapshot, and is logged with the reason SYSTEM, field names only. Partner anonymisation (target B) is not part of this migration.

alter table core.tenant_setting add column if not exists anonymisation_dry_run_weeks int not null default 4 check (anonymisation_dry_run_weeks >= 0);

create table if not exists core.anonymisation_run (
    tenant_id              uuid not null references platform.tenant (tenant_id),
    run_id                 uuid not null default gen_random_uuid(),
    run_type               core.code not null check (run_type in ('SCHEDULED', 'REQUESTED')),
    mode                   core.code not null check (mode in ('DRY_RUN', 'EXECUTE')),
    scope                  jsonb not null default '{}'::jsonb,
    idempotency_key        varchar(100) not null,
    requested_by           varchar(100) not null,
    correlation_id         varchar(100) not null,
    started_at             timestamptz not null default now(),
    completed_at           timestamptz,                                     -- S
    status                 core.code not null default 'RUNNING' check (status in ('RUNNING', 'COMPLETE', 'FAILED')),   -- S
    snapshots_anonymised   int not null default 0,                          -- S
    partners_anonymised    int not null default 0,                          -- S
    skipped_hold           int not null default 0,                          -- S
    skipped_retention      int not null default 0,                          -- S
    skipped_open_items     int not null default 0,                          -- S
    failed                 int not null default 0,                          -- S
    outbox_events_purged   int not null default 0,                          -- S
    primary key (tenant_id, run_id),
    unique (tenant_id, idempotency_key),
    check ((status = 'RUNNING') = (completed_at is null))
);
create index if not exists anonymisation_run_time on core.anonymisation_run (tenant_id, started_at);

create table if not exists core.anonymisation_run_item (
    tenant_id    uuid not null,
    run_id       uuid not null,
    item_no      int not null,
    entity_type  core.code not null check (entity_type in ('PARTNER', 'LEGAL_SNAPSHOT', 'ADDRESS_SNAPSHOT')),
    entity_id    varchar(200) not null,
    company_id   uuid,
    field_groups text[] not null default '{}',
    outcome      core.code not null check (outcome in ('ANONYMISED', 'SKIPPED_HOLD', 'SKIPPED_RETENTION', 'SKIPPED_OPEN_ITEMS', 'SKIPPED_ACTIVE', 'SKIPPED_REQUEST', 'FAILED')),
    reason_code  core.code,
    primary key (tenant_id, run_id, item_no),
    foreign key (tenant_id, run_id) references core.anonymisation_run (tenant_id, run_id)
);

-- a run changes its S columns while it runs and is final once it is COMPLETE or FAILED
create or replace function core.guard_anonymisation_run() returns trigger language plpgsql as $$
begin
    if tg_op = 'DELETE' then raise exception 'core.anonymisation_run has no hard delete' using errcode = '23000'; end if;
    if (to_jsonb(new) - array['completed_at', 'status', 'snapshots_anonymised', 'partners_anonymised', 'skipped_hold', 'skipped_retention', 'skipped_open_items', 'failed', 'outbox_events_purged'])
       is distinct from (to_jsonb(old) - array['completed_at', 'status', 'snapshots_anonymised', 'partners_anonymised', 'skipped_hold', 'skipped_retention', 'skipped_open_items', 'failed', 'outbox_events_purged']) then
        raise exception 'anonymisation_run: only the result columns change' using errcode = '23000';
    end if;
    if old.status <> 'RUNNING' then raise exception 'anonymisation_run: a finished run does not change' using errcode = '23000'; end if;
    return new;
end $$;
drop trigger if exists anonymisation_run_guard on core.anonymisation_run;
create trigger anonymisation_run_guard before update or delete on core.anonymisation_run for each row execute function core.guard_anonymisation_run();
drop trigger if exists anonymisation_run_no_truncate on core.anonymisation_run;
create trigger anonymisation_run_no_truncate before truncate on core.anonymisation_run for each statement execute function core.reject_delete();
drop trigger if exists anonymisation_run_item_append_only on core.anonymisation_run_item;
create trigger anonymisation_run_item_append_only before update or delete on core.anonymisation_run_item for each row execute function core.reject_change();
drop trigger if exists anonymisation_run_item_no_truncate on core.anonymisation_run_item;
create trigger anonymisation_run_item_no_truncate before truncate on core.anonymisation_run_item for each statement execute function core.reject_change();

do $$
declare t text; r text;
begin
    foreach t in array array['anonymisation_run', 'anonymisation_run_item'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        foreach r in array array['cmd_read', 'cmd_config', 'cmd_period', 'cmd_post', 'cmd_clearing', 'cmd_retention', 'cmd_closing', 'cmd_stock', 'cmd_order', 'cmd_migration'] loop
            if exists (select 1 from pg_roles where rolname = r) then execute format('grant select on core.%I to %I', t, r); end if;
        end loop;
        execute format('grant insert on core.%I to cmd_retention', t);
    end loop;
end $$;
grant update (completed_at, status, snapshots_anonymised, partners_anonymised, skipped_hold, skipped_retention, skipped_open_items, failed, outbox_events_purged)
    on core.anonymisation_run to cmd_retention;

-- the retention role writes audit events and the logs of the overwrite
grant select, insert on core.outbox_event to cmd_retention;
grant update (last_position) on core.outbox_head to cmd_retention;
grant select on core.outbox_head to cmd_retention;
grant insert on core.order_change_log to cmd_retention;
grant select on core.legal_hold, core.legal_hold_document, core.company to cmd_retention;

-- ---------------------------------------------------------------------------------------------------------
-- document_legal_snapshot: the retention role overwrites the personal columns once (4.3, legal L1 exception). Nobody else changes the row, nobody deletes it.
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.guard_document_legal_snapshot() returns trigger language plpgsql as $$
declare personal text[] := array['legal_name', 'address_line_1', 'address_line_2', 'postal_code', 'city', 'partner_vat_id', 'electronic_address', 'electronic_address_scheme', 'legal_registration_id', 'anonymised_at'];
begin
    if tg_op = 'DELETE' then raise exception 'core.document_legal_snapshot has no hard delete' using errcode = '23000'; end if;
    if not pg_has_role(current_user, 'cmd_retention', 'member') then
        raise exception 'document_legal_snapshot: only the retention job changes a snapshot' using errcode = '23000';
    end if;
    if (to_jsonb(new) - personal) is distinct from (to_jsonb(old) - personal) then
        raise exception 'document_legal_snapshot: only the personal columns and anonymised_at change' using errcode = '23000';
    end if;
    if old.anonymised_at is not null or new.anonymised_at is null then
        raise exception 'document_legal_snapshot: a snapshot is anonymised once' using errcode = '23000';
    end if;
    if new.legal_name is not null or new.address_line_1 is not null or new.address_line_2 is not null or new.postal_code is not null or new.city is not null
       or new.partner_vat_id is not null or new.electronic_address is not null or new.electronic_address_scheme is not null or new.legal_registration_id is not null then
        raise exception 'document_legal_snapshot: the personal columns are cleared' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists document_legal_snapshot_append_only on core.document_legal_snapshot;

-- the name stays, as tests and checks tamper with the snapshot by it
create trigger document_legal_snapshot_append_only before update or delete on core.document_legal_snapshot for each row execute function core.guard_document_legal_snapshot();
grant update (legal_name, address_line_1, address_line_2, postal_code, city, partner_vat_id, electronic_address, electronic_address_scheme, legal_registration_id, anonymised_at)
    on core.document_legal_snapshot to cmd_retention;

-- ---------------------------------------------------------------------------------------------------------
-- order_address_snapshot: anonymised_at (S), and the same overwrite by the retention role. The country stays for tax evidence.
-- ---------------------------------------------------------------------------------------------------------
alter table core.order_address_snapshot add column if not exists anonymised_at timestamptz;   -- S

create or replace function core.guard_order_address_snapshot() returns trigger language plpgsql as $$
declare personal text[] := array['name', 'address_line_1', 'address_line_2', 'postal_code', 'city', 'contact_reference', 'anonymised_at'];
begin
    if (to_jsonb(new) - 'retention_until' - personal) is distinct from (to_jsonb(old) - 'retention_until' - personal) then
        raise exception 'order_address_snapshot: an address cannot change after placement' using errcode = '23000';
    end if;
    if (to_jsonb(new) - 'retention_until') is distinct from (to_jsonb(old) - 'retention_until') then
        if not pg_has_role(current_user, 'cmd_retention', 'member') then
            raise exception 'order_address_snapshot: an address cannot change after placement' using errcode = '23000';
        end if;
        if old.anonymised_at is not null or new.anonymised_at is null
           or new.name is not null or new.address_line_1 is not null or new.address_line_2 is not null or new.postal_code is not null or new.city is not null or new.contact_reference is not null then
            raise exception 'order_address_snapshot: an address is anonymised once, and the personal columns are cleared' using errcode = '23000';
        end if;
    end if;
    return new;
end $$;
grant update (name, address_line_1, address_line_2, postal_code, city, contact_reference, anonymised_at) on core.order_address_snapshot to cmd_retention;

insert into platform.schema_migration (version, description)
values ('0072', 'anonymisation runs and the overwrite of the legal and address snapshots')
on conflict (version) do nothing;
