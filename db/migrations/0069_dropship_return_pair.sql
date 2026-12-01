-- 0069 the pair of returns of a dropship confirmation (11, 5.4, 5.6; F-IMPL-126): a sales return and a purchase return that return the same confirmation are linked, so that either reversal
-- command reverses both in one transaction. The link is a row of its own (the return headers are in the hash of the FULFILMENT chain and change only their status), written when the second
-- return of the pair is posted, never changed and never deleted. A return is in one pair at most.

create table if not exists core.dropship_return_pair (
    tenant_id          uuid not null references platform.tenant (tenant_id),
    company_id         uuid not null,
    sales_return_id    uuid not null,
    purchase_return_id uuid not null,
    created_at         timestamptz not null default now(),
    created_by         varchar(100) not null,
    primary key (tenant_id, company_id, sales_return_id),
    unique (tenant_id, company_id, purchase_return_id),
    foreign key (tenant_id, company_id, sales_return_id) references core.sales_return (tenant_id, company_id, return_id),
    foreign key (tenant_id, company_id, purchase_return_id) references core.purchase_return (tenant_id, company_id, return_id)
);

do $$
declare t text := 'dropship_return_pair';
begin
    execute format('alter table core.%I enable row level security', t);
    execute format('alter table core.%I force row level security', t);
    if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
        execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
    end if;
    execute format('revoke all on core.%I from public', t);
    execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention, cmd_stock, cmd_order', t);
    if exists (select 1 from pg_roles where rolname = 'cmd_closing') then execute format('grant select on core.%I to cmd_closing', t); end if;
    if exists (select 1 from pg_roles where rolname = 'cmd_migration') then execute format('grant select on core.%I to cmd_migration', t); end if;
    execute format('grant insert on core.%I to cmd_stock', t);
    execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
    execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
    execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
    execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
end $$;

insert into platform.schema_migration (version, description)
values ('0069', 'the pair of returns of a dropship confirmation')
on conflict (version) do nothing;
