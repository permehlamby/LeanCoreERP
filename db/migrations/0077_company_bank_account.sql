-- 0077 company bank accounts (07, 9.5, ADR-223; F-IMPL-142): the accounts of a company that its invoices show (BG-16 of the e-invoice data set) and that bank statement matching in apps uses. One row per IBAN, creditor
-- number or giro account: `account_scheme` (default IBAN, other values come from the country packages and the core does not read the catalogue), `iban` (scheme IBAN only) or `account_identifier` (any other scheme).
-- The required and forbidden rules are enforced by the command (CONFIG.BANK_ACCOUNT_IDENTIFIER_INVALID) and backed by the checks below. Master data, never deleted, changed by the configuration role.

create table if not exists core.company_bank_account (
    tenant_id          uuid not null references platform.tenant (tenant_id),
    company_id         uuid not null,
    bank_account_id    uuid not null default gen_random_uuid(),
    account_scheme     core.code not null default 'IBAN',
    iban               varchar(34),
    account_identifier varchar(50),
    bic                varchar(11),
    currency_code      char(3) references platform.ref_currency (currency_code),
    gl_account_id      uuid,
    payment_means_code varchar(10),
    use_on_invoices    boolean not null default false,
    active             boolean not null default true,
    row_version        bigint not null default 1,
    created_at         timestamptz not null default now(),
    created_by         varchar(100) not null,
    updated_at         timestamptz not null default now(),
    updated_by         varchar(100) not null,
    primary key (tenant_id, company_id, bank_account_id),
    unique (tenant_id, bank_account_id),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, company_id, gl_account_id) references core.gl_account (tenant_id, company_id, account_id),
    check ((account_scheme = 'IBAN') = (iban is not null)),
    check ((account_scheme = 'IBAN') = (account_identifier is null))
);
create unique index if not exists company_bank_account_identity on core.company_bank_account (tenant_id, company_id, account_scheme, coalesce(iban, account_identifier));

alter table core.company_bank_account enable row level security;
alter table core.company_bank_account force row level security;
do $$ begin
    if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = 'company_bank_account' and policyname = 'tenant_isolation') then
        create policy tenant_isolation on core.company_bank_account using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id());
    end if;
end $$;
revoke all on core.company_bank_account from public;
grant select on core.company_bank_account to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention;
do $$ begin
    if exists (select 1 from pg_roles where rolname = 'cmd_closing') then grant select on core.company_bank_account to cmd_closing; end if;
    if exists (select 1 from pg_roles where rolname = 'cmd_migration') then grant select on core.company_bank_account to cmd_migration; end if;
end $$;
grant insert on core.company_bank_account to cmd_config;
grant update (account_scheme, iban, account_identifier, bic, currency_code, gl_account_id, payment_means_code, use_on_invoices, active, row_version, updated_at, updated_by) on core.company_bank_account to cmd_config;
drop trigger if exists company_bank_account_no_delete on core.company_bank_account;
create trigger company_bank_account_no_delete before delete on core.company_bank_account for each row execute function core.reject_delete();
drop trigger if exists company_bank_account_no_truncate on core.company_bank_account;
create trigger company_bank_account_no_truncate before truncate on core.company_bank_account for each statement execute function core.reject_delete();

insert into platform.schema_migration (version, description)
values ('0077', 'company bank accounts (ADR-223)')
on conflict (version) do nothing;
