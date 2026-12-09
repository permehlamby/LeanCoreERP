-- 0085 Copy of the basic set-up from one company to another (companies:copy-setup, F-IMPL-163).
-- core.company_setup_copy is the record of a copy: which company the set-up came from, which company got it, what was created and what was skipped.
-- Insert-only like core.applied_config_package. Written by cmd_config, read by every command role.
-- cmd_config also gets the right to change the five settings of a company_setting_version row: the copy sets them on the DRAFT company's current row
-- (a company in DRAFT has no postings, so no document was ever posted under the row that it replaces), the same rule that the country package apply follows.

create table if not exists core.company_setup_copy (
    tenant_id          uuid not null,
    copy_id            uuid not null default gen_random_uuid(),
    source_company_id  uuid not null,
    target_company_id  uuid not null,
    idempotency_key    varchar(100) not null,
    first_fiscal_year_start date not null,
    item_count         int not null check (item_count >= 0),
    created_count      int not null check (created_count >= 0),
    copied_at          timestamptz not null default now(),
    copied_by          varchar(100) not null,
    primary key (tenant_id, copy_id),
    unique (tenant_id, idempotency_key),
    foreign key (tenant_id, source_company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, target_company_id) references core.company (tenant_id, company_id)
);
create index if not exists company_setup_copy_target on core.company_setup_copy (tenant_id, target_company_id, copied_at);

alter table core.company_setup_copy enable row level security;
alter table core.company_setup_copy force row level security;
do $$
begin
    if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = 'company_setup_copy' and policyname = 'tenant_isolation') then
        create policy tenant_isolation on core.company_setup_copy using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id());
    end if;
end $$;
revoke all on core.company_setup_copy from public;
grant select on core.company_setup_copy to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing;
grant insert on core.company_setup_copy to cmd_config;
drop trigger if exists company_setup_copy_append_only on core.company_setup_copy;
create trigger company_setup_copy_append_only before update or delete on core.company_setup_copy for each row execute function core.reject_change();
drop trigger if exists company_setup_copy_no_truncate on core.company_setup_copy;
create trigger company_setup_copy_no_truncate before truncate on core.company_setup_copy for each statement execute function core.reject_change();

grant update (tax_rounding_mode, tax_amount_tolerance, rate_override_tolerance_pct, soft_close_requires_reason, einvoice_rule_set)
    on core.company_setting_version to cmd_config;
grant select on core.retention_rule, core.account_determination, core.company_order_setting_version, core.number_series_assignment,
    core.tax_code_version_box, core.tax_determination_alternative, core.vat_deduction_key to cmd_config;

insert into platform.schema_migration (version, description)
values ('0085', 'company_setup_copy and the right to set the settings of a DRAFT company')
on conflict (version) do nothing;
