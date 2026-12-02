-- 0071 legal holds (12, 2.1 tables 2 and 3, 4.4, 13): legal_hold and legal_hold_document. A hold has a scope (TENANT, COMPANY, PARTNER or DOCUMENT_SET) and stays ACTIVE
-- until it is released, once. The anonymisation job skips what an active hold covers (built with the job), and a hold blocks the deletion of the tenant (6.3). The commands
-- run under the configuration role, like the retention rules: command log, outbox audit event, idempotency by key. Only the S columns of a hold change (status, release),
-- and nothing is deleted.

create table if not exists core.legal_hold (
    tenant_id      uuid not null references platform.tenant (tenant_id),
    hold_id        uuid not null default gen_random_uuid(),
    scope          core.code not null check (scope in ('TENANT', 'COMPANY', 'PARTNER', 'DOCUMENT_SET')),
    company_id     uuid,
    partner_id     uuid,
    reason         varchar(500) not null,
    authority      varchar(200) not null,
    case_reference varchar(100) not null,
    placed_by      varchar(100) not null,
    placed_at      timestamptz not null default now(),
    status         core.code not null default 'ACTIVE' check (status in ('ACTIVE', 'RELEASED')),   -- S
    released_by    varchar(100),                                                                   -- S
    released_at    timestamptz,                                                                    -- S
    release_reason varchar(500),                                                                   -- S
    primary key (tenant_id, hold_id),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, partner_id) references core.business_partner (tenant_id, partner_id),
    check ((scope = 'TENANT' and company_id is null and partner_id is null)
        or (scope = 'COMPANY' and company_id is not null and partner_id is null)
        or (scope = 'PARTNER' and partner_id is not null and company_id is null)
        or (scope = 'DOCUMENT_SET' and company_id is not null and partner_id is null)),
    check ((status = 'RELEASED') = (released_at is not null and released_by is not null and release_reason is not null))
);
create index if not exists legal_hold_status on core.legal_hold (tenant_id, status, scope);

create table if not exists core.legal_hold_document (
    tenant_id   uuid not null,
    hold_id     uuid not null,
    company_id  uuid not null,
    document_id uuid not null,
    added_by    varchar(100) not null,
    added_at    timestamptz not null default now(),
    primary key (tenant_id, hold_id, company_id, document_id),
    foreign key (tenant_id, hold_id) references core.legal_hold (tenant_id, hold_id),
    foreign key (tenant_id, company_id, document_id) references core.journal_document (tenant_id, company_id, document_id)
);
create index if not exists legal_hold_document_doc on core.legal_hold_document (tenant_id, company_id, document_id);

-- the S columns change once, ACTIVE to RELEASED. A DOCUMENT_SET hold takes documents of its own company only, and only while it is active.
create or replace function core.guard_legal_hold() returns trigger language plpgsql as $$
begin
    if tg_op = 'DELETE' then
        raise exception 'core.legal_hold has no hard delete' using errcode = '23000';
    end if;
    if (to_jsonb(new) - array['status', 'released_by', 'released_at', 'release_reason'])
       is distinct from (to_jsonb(old) - array['status', 'released_by', 'released_at', 'release_reason']) then
        raise exception 'legal_hold: only the release changes' using errcode = '23000';
    end if;
    if not (old.status = 'ACTIVE' and new.status = 'RELEASED') then
        raise exception 'legal_hold: the state changes once, from ACTIVE to RELEASED' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists legal_hold_guard on core.legal_hold;
create trigger legal_hold_guard before update or delete on core.legal_hold for each row execute function core.guard_legal_hold();
drop trigger if exists legal_hold_no_truncate on core.legal_hold;
create trigger legal_hold_no_truncate before truncate on core.legal_hold for each statement execute function core.reject_delete();

create or replace function core.guard_legal_hold_document() returns trigger language plpgsql as $$
declare h core.legal_hold%rowtype;
begin
    select * into h from core.legal_hold where tenant_id = new.tenant_id and hold_id = new.hold_id;
    if h.scope <> 'DOCUMENT_SET' then
        raise exception 'legal_hold_document: only a DOCUMENT_SET hold has documents' using errcode = '23000';
    end if;
    if h.status <> 'ACTIVE' then
        raise exception 'legal_hold_document: the hold is released' using errcode = '23000';
    end if;
    if h.company_id <> new.company_id then
        raise exception 'legal_hold_document: the document is of another company than the hold' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists legal_hold_document_guard on core.legal_hold_document;
create trigger legal_hold_document_guard before insert on core.legal_hold_document for each row execute function core.guard_legal_hold_document();
drop trigger if exists legal_hold_document_append_only on core.legal_hold_document;
create trigger legal_hold_document_append_only before update or delete on core.legal_hold_document for each row execute function core.reject_change();
drop trigger if exists legal_hold_document_no_truncate on core.legal_hold_document;
create trigger legal_hold_document_no_truncate before truncate on core.legal_hold_document for each statement execute function core.reject_change();

do $$
declare t text; r text;
begin
    foreach t in array array['legal_hold', 'legal_hold_document'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        foreach r in array array['cmd_read', 'cmd_config', 'cmd_period', 'cmd_post', 'cmd_clearing', 'cmd_retention', 'cmd_closing', 'cmd_stock', 'cmd_order', 'cmd_migration'] loop
            if exists (select 1 from pg_roles where rolname = r) then execute format('grant select on core.%I to %I', t, r); end if;
        end loop;
        execute format('grant insert on core.%I to cmd_config', t);
    end loop;
end $$;
grant update (status, released_by, released_at, release_reason) on core.legal_hold to cmd_config;

insert into platform.schema_migration (version, description)
values ('0071', 'legal holds: legal_hold and legal_hold_document')
on conflict (version) do nothing;
