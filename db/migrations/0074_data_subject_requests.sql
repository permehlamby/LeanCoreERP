-- 0074 data subject requests (12, 5.1 to 5.3; F-IMPL-133): the request of a person to access, correct, erase, restrict, object to or take along their data, its decision, and the
-- processing restriction of the partner that follows from it. Written by the configuration role under dsr.manage, like the holds: a command log row, the master change log, an outbox
-- audit event. A closed request does not change. `restriction_status` of the partner is set by these commands only (a column grant, no other command writes it).

alter table core.tenant_setting add column if not exists dsr_response_days int not null default 30 check (dsr_response_days >= 1);

create table if not exists core.data_subject_request (
    tenant_id      uuid not null references platform.tenant (tenant_id),
    request_id     uuid not null default gen_random_uuid(),
    partner_id     uuid not null,
    request_type   core.code not null check (request_type in ('ACCESS', 'RECTIFICATION', 'ERASURE', 'RESTRICTION', 'OBJECTION', 'PORTABILITY')),
    received_at    timestamptz not null,
    due_date       date not null,
    status         core.code not null default 'RECEIVED' check (status in ('RECEIVED', 'IN_PROGRESS', 'COMPLETED', 'REFUSED', 'PARTIALLY_COMPLETED', 'WITHDRAWN')),   -- S
    decision_code  core.code check (decision_code in ('FULFILLED', 'REFUSED_RETENTION', 'REFUSED_HOLD', 'REFUSED_NOT_APPLICABLE', 'PARTIAL')),
    blocking_until date,
    decided_by     varchar(100),
    decided_at     timestamptz,
    outcome_ref    varchar(100),
    notes          varchar(500),
    row_version    bigint not null default 1,
    created_at     timestamptz not null default now(),
    created_by     varchar(100) not null,
    updated_at     timestamptz not null default now(),
    updated_by     varchar(100) not null,
    primary key (tenant_id, request_id),
    foreign key (tenant_id, partner_id) references core.business_partner (tenant_id, partner_id),
    check ((decided_by is null) = (decided_at is null)),
    check (status not in ('REFUSED', 'PARTIALLY_COMPLETED') or decision_code is not null)
);
create index if not exists data_subject_request_partner on core.data_subject_request (tenant_id, partner_id);
create index if not exists data_subject_request_status on core.data_subject_request (tenant_id, status, due_date);

-- a request is about a person, a closed request is final, nothing is deleted
create or replace function core.guard_data_subject_request() returns trigger language plpgsql as $$
declare k text;
begin
    if tg_op = 'INSERT' then
        select partner_kind into k from core.business_partner where tenant_id = new.tenant_id and partner_id = new.partner_id;
        if k is distinct from 'PERSON' then
            raise exception 'DSR.NOT_A_PERSON: a data subject request is about a partner of kind PERSON' using errcode = '23000';
        end if;
        return new;
    end if;
    if tg_op = 'DELETE' then raise exception 'core.data_subject_request has no hard delete' using errcode = '23000'; end if;
    if old.status in ('COMPLETED', 'REFUSED', 'PARTIALLY_COMPLETED', 'WITHDRAWN') then
        raise exception 'data_subject_request: a closed request does not change' using errcode = '23000';
    end if;
    if (to_jsonb(new) - array['status', 'decision_code', 'blocking_until', 'decided_by', 'decided_at', 'outcome_ref', 'notes', 'due_date', 'row_version', 'updated_at', 'updated_by'])
       is distinct from (to_jsonb(old) - array['status', 'decision_code', 'blocking_until', 'decided_by', 'decided_at', 'outcome_ref', 'notes', 'due_date', 'row_version', 'updated_at', 'updated_by']) then
        raise exception 'data_subject_request: the partner, the type and the received time do not change' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists data_subject_request_guard on core.data_subject_request;
create trigger data_subject_request_guard before insert or update or delete on core.data_subject_request for each row execute function core.guard_data_subject_request();
drop trigger if exists data_subject_request_no_truncate on core.data_subject_request;
create trigger data_subject_request_no_truncate before truncate on core.data_subject_request for each statement execute function core.reject_delete();

alter table core.data_subject_request enable row level security;
alter table core.data_subject_request force row level security;
do $$
declare r text;
begin
    if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = 'data_subject_request' and policyname = 'tenant_isolation') then
        create policy tenant_isolation on core.data_subject_request using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id());
    end if;
    revoke all on core.data_subject_request from public;
    foreach r in array array['cmd_read', 'cmd_config', 'cmd_period', 'cmd_post', 'cmd_clearing', 'cmd_retention', 'cmd_closing', 'cmd_stock', 'cmd_order', 'cmd_migration'] loop
        if exists (select 1 from pg_roles where rolname = r) then execute format('grant select on core.data_subject_request to %I', r); end if;
    end loop;
end $$;
grant insert on core.data_subject_request to cmd_config;
grant update (status, decision_code, blocking_until, decided_by, decided_at, outcome_ref, notes, due_date, row_version, updated_at, updated_by) on core.data_subject_request to cmd_config;

-- the processing restriction of a partner (12, 5.3) is written by these commands
grant update (restriction_status) on core.business_partner to cmd_config;

insert into platform.schema_migration (version, description)
values ('0074', 'data subject requests and the processing restriction')
on conflict (version) do nothing;
