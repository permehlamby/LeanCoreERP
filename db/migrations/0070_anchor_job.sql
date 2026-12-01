-- 0070 anchors (02, 9.5, 06, 7.3, 20, 9): the anchor job role, and a lock function that share-locks every chain head of a company.
-- anchors:create runs as the closing role, which holds INSERT on chain_anchor since 0029 but may lock only its own heads for update (0006): the function
-- locks all heads in share mode in the sorted order of 04, 6.3 (chain type, scope_key) and returns nothing, so the digest of an anchor matches a committed head.
-- The job role stamps: it reads the PENDING anchors and sets the S columns once (the guard of 0029 enforces PENDING to STAMPED), and it writes the audit
-- event of a failed attempt (20, 9: a failed attempt is logged as an audit event). It moves no chain head and no number counter.

do $$ begin
    if not exists (select 1 from pg_roles where rolname = 'cmd_anchor') then
        create role cmd_anchor nologin;
    end if;
end $$;
grant cmd_anchor to core_job;
do $$ begin
    if exists (select 1 from pg_roles where rolname = 'core_app') then grant cmd_anchor to core_app; end if;
    if exists (select 1 from pg_roles where rolname = 'postgres') then grant cmd_anchor to postgres; end if;
end $$;
grant usage on schema platform, core to cmd_anchor;
grant select on core.chain_anchor, core.company, core.outbox_head to cmd_anchor;
grant select, insert on core.outbox_event to cmd_anchor;
grant update (last_position) on core.outbox_head to cmd_anchor;
grant update (anchor_state, timestamp_token, tsa_id, stamped_at, anchor_ref) on core.chain_anchor to cmd_anchor;

create or replace function core.lock_all_heads_share(p_company_id uuid) returns void language plpgsql security definer set search_path = core, pg_temp as $$
begin
    perform 1 from core.chain_head h
     where h.tenant_id = core.current_tenant_id() and h.company_id = p_company_id
     order by h.chain_type, h.scope_key for share;
end $$;
revoke all on function core.lock_all_heads_share(uuid) from public;
grant execute on function core.lock_all_heads_share(uuid) to cmd_closing;

insert into platform.schema_migration (version, description)
values ('0070', 'anchor job: the role cmd_anchor and core.lock_all_heads_share')
on conflict (version) do nothing;
