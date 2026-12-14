-- Finance core schema, generated from db/migrations (0001_foundation.sql, 0002_platform_reference.sql, 0003_organisation.sql, 0004_calendar_and_numbers.sql, 0005_ledger.sql, 0006_security_and_integrity.sql, 0007_posting_period_lock.sql, 0008_migration_role_membership.sql, 0009_config_outbox_head.sql, 0010_document_lookup.sql, 0011_account_roles.sql, 0012_change_logs.sql, 0013_l2_guard.sql, 0014_open_items.sql, 0015_clearing.sql, 0016_open_item_status.sql, 0017_business_partner.sql, 0018_open_item_partner.sql, 0019_retention_rule.sql, 0020_document_legal_snapshot.sql, 0021_posting_reads_partner.sql, 0022_dimensions.sql, 0023_vat_configuration.sql, 0024_vat_determination_and_tax_lines.sql, 0025_vat_deduction_keys.sql, 0026_vat_returns_and_settlement.sql, 0027_tax_evidence.sql, 0028_applied_config_package.sql, 0029_closing.sql, 0030_event_feed.sql, 0031_signed_package_record.sql, 0032_migration_batches.sql, 0033_read_access_log.sql, 0034_migration_four_eyes.sql, 0035_inventory_master.sql, 0036_account_determination.sql, 0037_orders.sql, 0038_stock_ledger.sql, 0039_fulfilment.sql, 0040_stock_reversal.sql, 0041_returns.sql, 0042_sales_invoices.sql, 0043_sales_invoice_reversal.sql, 0044_clearing_tax_rows.sql, 0045_sales_credit_notes.sql, 0046_purchase_invoices.sql, 0047_purchase_invoice_cost_adjustment.sql, 0048_purchase_invoice_reversal.sql, 0049_invoice_issue_record.sql, 0050_consolidation_settings.sql, 0051_purchase_invoice_coverage.sql, 0052_group_chart.sql, 0053_account_group_mapping.sql, 0054_ic_order_link.sql, 0055_legacy_tax_summary.sql, 0056_search.sql, 0057_read_log_jobs.sql, 0058_extensions.sql, 0059_tracking_and_layers.sql, 0060_reservations_and_landed_costs.sql, 0061_receipt_supplier.sql, 0062_credit_note_invoice_per_line.sql, 0063_dropship_confirmation.sql, 0064_fulfilment_progress_views.sql, 0065_order_address_snapshot.sql, 0066_order_reservations.sql, 0067_purchase_invoice_dropship_link.sql, 0068_dropship_returns.sql, 0069_dropship_return_pair.sql, 0070_anchor_job.sql, 0071_legal_holds.sql, 0072_anonymisation_run.sql, 0073_partner_anonymisation.sql, 0074_data_subject_requests.sql, 0075_invoice_layer_adjustment.sql, 0076_einvoice_rule_set.sql, 0077_company_bank_account.sql, 0078_register_0075.sql, 0079_ic_delivery_link.sql, 0080_company_address_bank_holder.sql, 0081_stock_opening.sql, 0082_applied_package_core_scope.sql, 0083_company_group_row_version.sql, 0084_gl_account_name_200.sql, 0085_company_setup_copy.sql, 0086_item_dimensions.sql).
-- Do not edit: change the numbered files and run db/tools/build-all.mjs.
-- For an EMPTY database only. An existing database is brought up to date with financecore-platform db migrate (F-IMPL-32).

-- ==================== 0001_foundation.sql ====================
-- 0001 foundation: schemas, domains, roles, helper functions (spec 20, ADR-208, ADR-209)
-- Run order: 0001 to 0006, then optionally db/seed/dev_seed.sql. Every script can be run again.
-- Run as the migration role: `postgres` in Supabase, a superuser or the database owner elsewhere.
-- This role is the "core_owner" of 20, section 3. Nothing here is used at runtime by the application.

create extension if not exists btree_gist;

create schema if not exists platform;   -- tenant registry and reference data, outside tenant isolation (07, A6)
create schema if not exists core;       -- every tenant table, subject to row-level security (P7)

create table if not exists platform.schema_migration (
    version     text primary key,
    description text not null,
    applied_at  timestamptz not null default now()
);

-- Types of the specs (02, types line): AMT = DECIMAL(19,4), RATE = DECIMAL(19,10), BINARY(32), CODE.
do $$ begin
    if not exists (select 1 from pg_type t join pg_namespace n on n.oid = t.typnamespace
                   where n.nspname = 'core' and t.typname = 'amt') then
        create domain core.amt  as numeric(19,4);
    end if;
    if not exists (select 1 from pg_type t join pg_namespace n on n.oid = t.typnamespace
                   where n.nspname = 'core' and t.typname = 'rate') then
        create domain core.rate as numeric(19,10);
    end if;
    if not exists (select 1 from pg_type t join pg_namespace n on n.oid = t.typnamespace
                   where n.nspname = 'core' and t.typname = 'hash32') then
        create domain core.hash32 as bytea check (length(value) = 32);
    end if;
    if not exists (select 1 from pg_type t join pg_namespace n on n.oid = t.typnamespace
                   where n.nspname = 'core' and t.typname = 'code') then
        create domain core.code as varchar(50) check (value <> '');
    end if;
end $$;

-- Roles (20, section 3). The command roles are group roles without login. The login roles of the processes
-- are created here without a password and without login: set both outside this file, see db/README.md.
do $$
declare r text;
begin
    foreach r in array array['cmd_read', 'cmd_config', 'cmd_period', 'cmd_post', 'cmd_retention',
                             'core_app', 'core_job', 'core_retention']
    loop
        if not exists (select 1 from pg_roles where rolname = r) then
            execute format('create role %I nologin', r);
        end if;
    end loop;
end $$;

-- The login roles do not inherit the privileges of the command roles: every transaction names its command
-- role with SET LOCAL ROLE (db/README.md). That makes the per-command grants and policies effective.
alter role core_app noinherit;
alter role core_job noinherit;
alter role core_retention noinherit;

grant cmd_read, cmd_config, cmd_period, cmd_post to core_app;
grant cmd_read to core_job;
grant cmd_read, cmd_retention to core_retention;

-- The tenant of the current transaction. The application sets it with SET LOCAL as the first statement
-- of every transaction, from the validated token (ADR-209). Without a value no row is visible.
create or replace function core.current_tenant_id() returns uuid
language sql stable as $$
    select nullif(current_setting('app.tenant_id', true), '')::uuid
$$;

-- Nothing of ours is reachable through the Supabase data API. These revokes do nothing outside Supabase.
revoke all on schema core, platform from public;
do $$
declare r text;
begin
    foreach r in array array['anon', 'authenticated', 'service_role']
    loop
        if exists (select 1 from pg_roles where rolname = r) then
            execute format('revoke all on schema core, platform from %I', r);
            execute format('alter default privileges in schema core revoke all on tables from %I', r);
        end if;
    end loop;
end $$;

grant usage on schema platform to cmd_read, cmd_config, cmd_period, cmd_post, cmd_retention;
grant usage on schema core to cmd_read, cmd_config, cmd_period, cmd_post, cmd_retention;

insert into platform.schema_migration (version, description)
values ('0001', 'foundation: schemas, domains, roles, tenant function')
on conflict (version) do nothing;

-- ==================== 0002_platform_reference.sql ====================
-- 0002 platform tables: tenant registry and reference data (07, 4 and 5.1). Outside tenant isolation (07, A6).

create table if not exists platform.tenant (
    tenant_id   uuid primary key default gen_random_uuid(),
    tenant_code core.code not null unique,
    name        varchar(100) not null,
    status      core.code not null default 'ACTIVE'
                check (status in ('ACTIVE', 'SUSPENDED', 'EXPORTED', 'DELETION_PENDING', 'DELETED')),
    purpose     core.code not null default 'PRODUCTION'
                check (purpose in ('PRODUCTION', 'REHEARSAL', 'TEST')),
    created_at  timestamptz not null default now()
);

create table if not exists platform.ref_currency (
    currency_code char(3) primary key check (currency_code = upper(currency_code)),
    numeric_code  char(3),
    name          varchar(100) not null,
    minor_units   smallint not null check (minor_units between 0 and 4),
    valid_from    date not null default date '1900-01-01',
    valid_to      date,
    check (valid_to is null or valid_to > valid_from)
);

create table if not exists platform.ref_country (
    country_code char(2) primary key check (country_code = upper(country_code)),
    alpha3       char(3) not null,
    name         varchar(100) not null,
    valid_from   date not null default date '1900-01-01',
    valid_to     date,
    check (valid_to is null or valid_to > valid_from)
);

insert into platform.schema_migration (version, description)
values ('0002', 'platform: tenant, ref_currency, ref_country')
on conflict (version) do nothing;

-- ==================== 0003_organisation.sql ====================
-- 0003 organisation, currency and chart of accounts (07, sections 5 to 7). Every table leads with tenant_id (P7).

create table if not exists core.tenant_setting (
    tenant_id                  uuid primary key references platform.tenant(tenant_id),
    rate_fallback_days         smallint not null default 7 check (rate_fallback_days >= 0),
    command_log_retention_days int not null default 90 check (command_log_retention_days > 0),
    max_batch_items            int not null default 500 check (max_batch_items > 0),
    lock_timeout_ms            int not null default 5000 check (lock_timeout_ms > 0),
    pivot_currency             char(3) references platform.ref_currency(currency_code),
    read_log_retention_days    int,
    anchor_pending_deadline    smallint not null default 24 check (anchor_pending_deadline > 0)
);

create table if not exists core.tenant_currency (
    tenant_id     uuid not null references platform.tenant(tenant_id),
    currency_code char(3) not null references platform.ref_currency(currency_code),
    active        boolean not null default true,
    primary key (tenant_id, currency_code)
);

create table if not exists core.fiscal_calendar (
    tenant_id            uuid not null references platform.tenant(tenant_id),
    calendar_id          uuid not null default gen_random_uuid(),
    calendar_code        core.code not null,
    description          varchar(100),
    first_month          smallint not null check (first_month between 1 and 12),
    special_period_count smallint not null default 0 check (special_period_count between 0 and 4),
    year_label_rule      core.code not null check (year_label_rule in ('START', 'END')),
    primary key (tenant_id, calendar_id),
    unique (tenant_id, calendar_code)
);

create table if not exists core.company_group (
    tenant_id            uuid not null references platform.tenant(tenant_id),
    group_id             uuid not null default gen_random_uuid(),
    group_code           core.code not null,
    name                 varchar(100) not null,
    group_currency       char(3) not null references platform.ref_currency(currency_code),
    inventory_cost_scope core.code not null default 'COMPANY' check (inventory_cost_scope in ('COMPANY', 'WAREHOUSE')),
    active               boolean not null default true,
    primary key (tenant_id, group_id),
    unique (tenant_id, group_code)
);

create table if not exists core.company (
    tenant_id                 uuid not null references platform.tenant(tenant_id),
    company_id                uuid not null default gen_random_uuid(),
    company_code              core.code not null,
    legal_name                varchar(200) not null,
    legal_registration_id     varchar(50),
    legal_registration_scheme core.code,
    electronic_address        varchar(100),
    electronic_address_scheme core.code,
    country_code              char(2) not null references platform.ref_country(country_code),
    local_currency            char(3) not null references platform.ref_currency(currency_code),
    reporting_currency        char(3) references platform.ref_currency(currency_code),
    fiscal_calendar_id        uuid not null,
    status                    core.code not null default 'DRAFT' check (status in ('DRAFT', 'ACTIVE', 'INACTIVE')),
    package_code              core.code,
    package_version           varchar(20),
    row_version               bigint not null default 1,
    primary key (tenant_id, company_id),
    unique (tenant_id, company_code),
    foreign key (tenant_id, fiscal_calendar_id) references core.fiscal_calendar (tenant_id, calendar_id)
);

-- Finding F-IMPL-1: the specs use ledger_id everywhere (02, 3, 04, 5.2, 06, 5.2: "the company's single ledger
-- in R1") but no spec defines a ledger table. This minimal table is a proposal and needs a delta to 07.
create table if not exists core.ledger (
    tenant_id   uuid not null,
    company_id  uuid not null,
    ledger_id   uuid not null default gen_random_uuid(),
    ledger_code core.code not null,
    is_default  boolean not null default true,
    active      boolean not null default true,
    primary key (tenant_id, company_id, ledger_id),
    unique (tenant_id, company_id, ledger_code),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id)
);
create unique index if not exists ledger_one_default_per_company
    on core.ledger (tenant_id, company_id) where is_default;

create table if not exists core.group_membership (
    tenant_id  uuid not null,
    company_id uuid not null,
    valid_from date not null,
    group_id   uuid not null,
    valid_to   date,
    primary key (tenant_id, company_id, valid_from),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, group_id) references core.company_group (tenant_id, group_id),
    check (valid_to is null or valid_to > valid_from),
    -- A company belongs to one group at a time (ADR-014): no overlap per company.
    exclude using gist (tenant_id with =, company_id with =, daterange(valid_from, valid_to, '[)') with &&)
);

create table if not exists core.company_setting_version (
    tenant_id                   uuid not null,
    company_id                  uuid not null,
    effective_from              timestamptz not null,
    tax_rounding_mode           core.code not null default 'PER_DOCUMENT' check (tax_rounding_mode in ('PER_DOCUMENT', 'PER_LINE')),
    tax_amount_tolerance        core.amt not null default 0 check (tax_amount_tolerance >= 0),
    rate_override_tolerance_pct core.rate not null default 0 check (rate_override_tolerance_pct >= 0),
    soft_close_requires_reason  boolean not null default false,
    einvoice_rule_set           core.code,
    primary key (tenant_id, company_id, effective_from),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id)
);

create table if not exists core.exchange_rate (
    tenant_id     uuid not null references platform.tenant(tenant_id),
    rate_id       uuid not null default gen_random_uuid(),
    rate_type     core.code not null check (rate_type in ('SPOT', 'CLOSING', 'VAT', 'AVERAGE', 'HISTORICAL')),
    from_currency char(3) not null references platform.ref_currency(currency_code),
    to_currency   char(3) not null references platform.ref_currency(currency_code),
    valid_from    date not null,
    rate          core.rate not null check (rate > 0),
    source        varchar(100),
    first_used_at timestamptz,
    primary key (tenant_id, rate_id),
    unique (tenant_id, rate_type, from_currency, to_currency, valid_from),
    check (from_currency <> to_currency)
);

create table if not exists core.gl_account (
    tenant_id             uuid not null,
    company_id            uuid not null,
    account_id            uuid not null default gen_random_uuid(),
    account_no            core.code not null,
    name                  varchar(100) not null,
    account_type          core.code not null check (account_type in ('ASSET', 'LIABILITY', 'EQUITY', 'REVENUE', 'EXPENSE')),
    account_group         core.code,
    standard_account_code core.code,
    open_item_mode        core.code not null default 'NONE' check (open_item_mode in ('NONE', 'CONTROL', 'GL_OPEN_ITEM')),
    currency_code         char(3) references platform.ref_currency(currency_code),
    revalue_flag          boolean not null default false,
    tax_code_rule         core.code not null default 'OPTIONAL' check (tax_code_rule in ('MANDATORY', 'OPTIONAL', 'FORBIDDEN')),
    default_tax_class_id  uuid,
    posting_blocked       boolean not null default false,
    tax_account           boolean not null default false,   -- S column, set by the system (07, 6.1)
    valid_from            date not null default date '1900-01-01',
    valid_to              date,
    active                boolean not null default true,
    row_version           bigint not null default 1,
    primary key (tenant_id, company_id, account_id),
    unique (tenant_id, company_id, account_no),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    check (valid_to is null or valid_to >= valid_from),
    -- Balance sheet accounts only may be revalued (05).
    check (not revalue_flag or account_type in ('ASSET', 'LIABILITY', 'EQUITY'))
);

insert into platform.schema_migration (version, description)
values ('0003', 'organisation: settings, currency, calendar, group, company, ledger, rates, accounts')
on conflict (version) do nothing;

-- ==================== 0004_calendar_and_numbers.sql ====================
-- 0004 fiscal years and periods, period event log, posting window, number series and counters (04)

create table if not exists core.period_event (
    tenant_id       uuid not null,
    event_id        uuid not null default gen_random_uuid(),
    company_id      uuid not null,
    event_seq       bigint not null check (event_seq >= 1),
    fiscal_year     int not null,
    period_no       int,
    event_type      core.code not null check (event_type in
                    ('YEAR_OPEN', 'PERIOD_SOFT_CLOSE', 'PERIOD_HARD_CLOSE', 'PERIOD_REOPEN', 'YEAR_END_CLOSE', 'YEAR_END_REOPEN')),
    from_status     core.code,
    to_status       core.code not null,
    reason_code     core.code,
    reason_text     varchar(500),
    authorisation   core.code,
    document_id     uuid,
    event_at        timestamptz not null,
    event_by        varchar(100) not null,
    correlation_id  varchar(100) not null,
    idempotency_key varchar(100) not null,
    prev_hash       core.hash32 not null,
    row_hash        core.hash32 not null,
    hash_version    smallint not null check (hash_version >= 1),
    primary key (tenant_id, event_id),
    unique (tenant_id, company_id, event_seq),
    unique (tenant_id, idempotency_key),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    -- The reopen events need a reason (ADR-023).
    check (event_type not in ('PERIOD_REOPEN', 'YEAR_END_REOPEN') or (reason_code is not null and reason_text is not null))
);
create index if not exists period_event_period on core.period_event (tenant_id, company_id, fiscal_year, period_no, event_seq);

create table if not exists core.fiscal_year (
    tenant_id            uuid not null,
    company_id           uuid not null,
    fiscal_year          int not null,
    calendar_id          uuid not null,
    start_date           date not null,
    end_date             date not null,
    first_period_no      int not null default 1 check (first_period_no between 1 and 12),
    special_period_count smallint not null default 0 check (special_period_count between 0 and 4),
    is_history           boolean not null default false,
    history_until_period int,
    status               core.code not null default 'OPEN' check (status in ('OPEN', 'CLOSED')),   -- S
    year_end_document_id uuid,                                                                     -- S, FK added in 0005
    opened_at            timestamptz not null default now(),
    opened_by            varchar(100) not null,
    last_event_id        uuid,                                                                     -- S
    primary key (tenant_id, company_id, fiscal_year),
    unique (tenant_id, company_id, start_date),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, calendar_id) references core.fiscal_calendar (tenant_id, calendar_id),
    foreign key (tenant_id, last_event_id) references core.period_event (tenant_id, event_id),
    check (end_date > start_date)
);

create table if not exists core.fiscal_period (
    tenant_id     uuid not null,
    company_id    uuid not null,
    fiscal_year   int not null,
    period_no     int not null check (period_no >= 1),
    period_type   core.code not null check (period_type in ('REGULAR', 'SPECIAL')),
    start_date    date not null,
    end_date      date not null,
    status        core.code not null default 'OPEN' check (status in ('OPEN', 'SOFT_CLOSED', 'HARD_CLOSED')),   -- S
    last_event_id uuid,                                                                                        -- S
    primary key (tenant_id, company_id, fiscal_year, period_no),
    foreign key (tenant_id, company_id, fiscal_year) references core.fiscal_year (tenant_id, company_id, fiscal_year),
    foreign key (tenant_id, last_event_id) references core.period_event (tenant_id, event_id),
    check (end_date >= start_date)
);
create unique index if not exists fiscal_period_regular_start
    on core.fiscal_period (tenant_id, company_id, start_date) where period_type = 'REGULAR';
-- The lookup path from a posting date (04, 3.3).
create index if not exists fiscal_period_dates on core.fiscal_period (tenant_id, company_id, start_date, end_date);

create table if not exists core.posting_window (
    tenant_id             uuid not null,
    company_id            uuid not null,
    window_id             uuid not null default gen_random_uuid(),
    effective_from        timestamptz not null,
    earliest_posting_date date not null,
    latest_posting_date   date not null,
    reason_code           core.code,
    created_by            varchar(100) not null,
    created_at            timestamptz not null default now(),
    primary key (tenant_id, company_id, window_id),
    unique (tenant_id, company_id, effective_from),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    check (latest_posting_date >= earliest_posting_date)
);

create table if not exists core.number_series (
    tenant_id           uuid not null,
    company_id          uuid not null,
    series_id           uuid not null default gen_random_uuid(),
    series_code         core.code not null,
    description         varchar(100),
    prefix              varchar(10),
    include_fiscal_year boolean not null default true,
    separator           varchar(1),
    number_length       smallint not null check (number_length between 1 and 20),
    start_number        bigint not null default 1 check (start_number >= 1),
    is_legal            boolean not null default true,
    primary key (tenant_id, company_id, series_id),
    unique (tenant_id, company_id, series_code),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    -- A legal series must carry the year, else the legal number repeats across years (04, 5.1).
    check (not is_legal or include_fiscal_year)
);

create table if not exists core.number_series_assignment (
    tenant_id       uuid not null,
    company_id      uuid not null,
    assignment_id   uuid not null default gen_random_uuid(),
    document_type   core.code not null,
    ledger_id       uuid,
    ledger_key      uuid generated always as (coalesce(ledger_id, '00000000-0000-0000-0000-000000000000'::uuid)) stored,
    series_id       uuid not null,
    effective_from  date not null,
    created_by      varchar(100) not null,
    created_at      timestamptz not null default now(),
    primary key (tenant_id, company_id, assignment_id),
    unique (tenant_id, company_id, document_type, ledger_key, effective_from),
    foreign key (tenant_id, company_id, series_id) references core.number_series (tenant_id, company_id, series_id),
    foreign key (tenant_id, company_id, ledger_id) references core.ledger (tenant_id, company_id, ledger_id)
);

-- One row per series and fiscal year: the serialisation point of gapless numbering (ADR-007, 04, 6).
create table if not exists core.number_range_counter (
    tenant_id   uuid not null,
    company_id  uuid not null,
    series_id   uuid not null,
    fiscal_year int not null,
    last_number bigint not null,   -- S. Starts at start_number - 1
    updated_at  timestamptz not null default now(),
    primary key (tenant_id, company_id, series_id, fiscal_year),
    foreign key (tenant_id, company_id, series_id) references core.number_series (tenant_id, company_id, series_id),
    foreign key (tenant_id, company_id, fiscal_year) references core.fiscal_year (tenant_id, company_id, fiscal_year),
    check (last_number >= 0)
);

insert into platform.schema_migration (version, description)
values ('0004', 'calendar: fiscal year and period, period_event, posting window, number series and counters')
on conflict (version) do nothing;

-- ==================== 0005_ledger.sql ====================
-- 0005 ledger: chain heads, journal documents and lines, command log, outbox (02, 06, 15)

create table if not exists core.chain_head (
    tenant_id    uuid not null,
    company_id   uuid not null,
    chain_type   core.code not null check (chain_type in
                 ('LEDGER', 'CLEARING', 'PERIOD_EVENT', 'VAT_RETURN', 'STOCK', 'FULFILMENT')),
    scope_key    varchar(50) not null default '',   -- ledger_id for LEDGER, empty otherwise (02, 9.2)
    last_seq     bigint not null check (last_seq >= 0),
    last_hash    core.hash32 not null,
    hash_version smallint not null check (hash_version >= 1),
    updated_at   timestamptz not null default now(),
    primary key (tenant_id, company_id, chain_type, scope_key),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id)
);

create table if not exists core.journal_document (
    tenant_id                 uuid not null,
    company_id                uuid not null,
    document_id               uuid not null default gen_random_uuid(),
    ledger_id                 uuid not null,
    document_type             core.code not null check (document_type in (
        'JOURNAL', 'AP_INVOICE', 'AP_CREDIT', 'AR_INVOICE', 'AR_CREDIT', 'PAYMENT', 'REVALUATION', 'REVAL_REVERSAL',
        'YEAR_END', 'OPENING', 'VAT_SETTLE', 'REVERSAL', 'CLEARING', 'CLEARING_RESET', 'STOCK_RECEIPT', 'STOCK_ISSUE',
        'STOCK_ADJUSTMENT', 'STOCK_TRANSFER', 'STOCK_STATUS_CHANGE', 'STOCK_COST_ADJUSTMENT', 'STOCK_RETURN',
        'STOCK_OPENING', 'STOCK_REVERSAL', 'DROPSHIP_COST', 'GR_IR_WRITE_OFF', 'HISTORY_SUMMARY', 'OPENING_ITEMS',
        'CLOSING')),
    is_system_generated       boolean not null,
    number_series_id          uuid not null,
    fiscal_year               int not null,
    sequence_no               bigint not null check (sequence_no >= 1),
    document_number           core.code not null,
    fiscal_period             int not null,
    soft_close_override       boolean not null default false,
    migration_batch_id        uuid,
    detail_digest             core.hash32,
    document_date             date not null,
    posting_date              date not null,
    posted_at                 timestamptz not null,
    transaction_currency      char(3) not null references platform.ref_currency(currency_code),
    status                    core.code not null default 'posted' check (status in ('posted', 'reversed')),   -- S
    reversal_of_document_id   uuid,
    reversed_by_document_id   uuid,                                                                         -- S
    reversal_reason_code      core.code check (reversal_reason_code in
                              ('AUTO_REVERSAL', 'RERUN', 'REOPEN', 'CORRECTION', 'ERROR', 'RETURN')),
    auto_reversal_date        date,
    ic_transaction_id         uuid,
    ic_counterpart_company_id uuid,
    origin                    core.code not null check (origin in
                              ('EXTERNAL', 'ORDER', 'STOCK', 'VAT', 'MIGRATION', 'SYSTEM')),
    source_system             core.code not null,
    source_document_ref       varchar(100),
    idempotency_key           varchar(100) not null,
    command_name              core.code not null,
    posted_by                 varchar(100) not null,
    correlation_id            varchar(100) not null,
    header_text               varchar(200),     -- L2
    external_reference        varchar(100),     -- L2
    chain_seq                 bigint not null check (chain_seq >= 1),
    prev_hash                 core.hash32 not null,
    row_hash                  core.hash32 not null,
    hash_version              smallint not null check (hash_version in (1, 2)),
    primary key (tenant_id, company_id, document_id),
    unique (tenant_id, company_id, number_series_id, fiscal_year, sequence_no),
    unique (tenant_id, company_id, number_series_id, fiscal_year, document_number),
    unique (tenant_id, idempotency_key),
    unique (tenant_id, company_id, ledger_id, chain_seq),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, company_id, ledger_id) references core.ledger (tenant_id, company_id, ledger_id),
    foreign key (tenant_id, company_id, number_series_id) references core.number_series (tenant_id, company_id, series_id),
    foreign key (tenant_id, company_id, fiscal_year, fiscal_period)
        references core.fiscal_period (tenant_id, company_id, fiscal_year, period_no),
    foreign key (tenant_id, company_id, reversal_of_document_id)
        references core.journal_document (tenant_id, company_id, document_id),
    foreign key (tenant_id, company_id, reversed_by_document_id)
        references core.journal_document (tenant_id, company_id, document_id),
    -- A mirror document has a reversal reason, and only a mirror has one (02, 3, D1).
    check ((reversal_of_document_id is null) = (reversal_reason_code is null))
);
create index if not exists jd_posting on core.journal_document (tenant_id, company_id, posting_date, chain_seq);
create index if not exists jd_type_posting on core.journal_document (tenant_id, company_id, document_type, posting_date);
create index if not exists jd_source on core.journal_document (tenant_id, company_id, source_system, source_document_ref);
create index if not exists jd_external on core.journal_document (tenant_id, company_id, external_reference);
create index if not exists jd_correlation on core.journal_document (tenant_id, correlation_id);

do $$ begin
    if not exists (select 1 from pg_constraint where conname = 'fiscal_year_year_end_document_fk') then
        alter table core.fiscal_year add constraint fiscal_year_year_end_document_fk
            foreign key (tenant_id, company_id, year_end_document_id)
            references core.journal_document (tenant_id, company_id, document_id);
    end if;
end $$;

create table if not exists core.journal_line (
    tenant_id                 uuid not null,
    company_id                uuid not null,
    document_id               uuid not null,
    line_no                   int not null check (line_no >= 1),
    ledger_id                 uuid not null,
    line_type                 core.code not null check (line_type in (
        'BASE', 'TAX', 'TAX_NONDEDUCTIBLE', 'ROUNDING', 'FX_REALISED', 'FX_UNREALISED', 'REVAL_ADJUSTMENT',
        'TAX_ROUNDING', 'CLOSING', 'OPENING', 'CLEARING_DIFF', 'HISTORY_PL')),
    account_id                uuid not null,
    posting_date              date not null,
    fiscal_year               int not null,
    fiscal_period             int not null,
    line_text                 varchar(200),     -- L2
    reversed_line_no          int,
    tax_code_id               uuid,
    amount_tc                 core.amt not null,
    amount_lc                 core.amt not null,
    currency_lc               char(3) not null references platform.ref_currency(currency_code),
    rate_lc                   core.rate not null check (rate_lc > 0),
    rate_lc_table             core.rate check (rate_lc_table > 0),
    amount_gc                 core.amt not null,
    currency_gc               char(3) not null references platform.ref_currency(currency_code),
    rate_gc                   core.rate not null check (rate_gc > 0),
    rate_gc_table             core.rate check (rate_gc_table > 0),
    amount_rc                 core.amt,
    currency_rc               char(3) references platform.ref_currency(currency_code),
    rate_rc                   core.rate check (rate_rc > 0),
    rate_rc_table             core.rate check (rate_rc_table > 0),
    rate_type                 core.code not null check (rate_type in ('SPOT', 'CLOSING', 'VAT', 'DERIVED')),
    rate_date                 date not null,
    ic_counterpart_company_id uuid,
    cost_center_id            uuid,             -- L2 typed dimensions (02, 5.3), no FK until the dimension tables exist
    project_id                uuid,
    profit_center_id          uuid,
    business_unit_id          uuid,
    primary key (tenant_id, company_id, document_id, line_no),
    foreign key (tenant_id, company_id, document_id)
        references core.journal_document (tenant_id, company_id, document_id),
    foreign key (tenant_id, company_id, account_id) references core.gl_account (tenant_id, company_id, account_id),
    -- The reporting currency amount, currency and rate are all present or all absent (02, 5.2).
    check ((amount_rc is null) = (currency_rc is null) and (currency_rc is null) = (rate_rc is null))
);
create index if not exists jl_account_date on core.journal_line (tenant_id, company_id, account_id, posting_date);
create index if not exists jl_period_account on core.journal_line (tenant_id, company_id, fiscal_year, fiscal_period, account_id);
create index if not exists jl_date_account on core.journal_line (tenant_id, company_id, posting_date, account_id);

create table if not exists core.command_log (
    tenant_id           uuid not null,
    command_log_id      uuid not null default gen_random_uuid(),
    company_id          uuid,
    idempotency_key     varchar(100) not null,
    command_name        core.code not null,
    request_fingerprint core.hash32 not null,
    actor               varchar(100) not null,
    correlation_id      varchar(100) not null,
    executed_at         timestamptz not null default now(),
    primary key (tenant_id, command_log_id),
    unique (tenant_id, idempotency_key),
    foreign key (tenant_id) references platform.tenant (tenant_id)
);
create index if not exists command_log_correlation on core.command_log (tenant_id, correlation_id);

create table if not exists core.command_log_result (
    tenant_id      uuid not null,
    command_log_id uuid not null,
    result_seq     int not null check (result_seq >= 1),
    entity_type    core.code not null,
    entity_id      uuid not null,
    primary key (tenant_id, command_log_id, result_seq),
    foreign key (tenant_id, command_log_id) references core.command_log (tenant_id, command_log_id)
);

-- Outbox (15, 3.7, 3.8): positions are gapless as seen by a reader, taken under the outbox_head lock, last.
create table if not exists core.outbox_head (
    tenant_id     uuid primary key references platform.tenant (tenant_id),
    last_position bigint not null default 0 check (last_position >= 0)
);

create table if not exists core.outbox_event (
    tenant_id      uuid not null references platform.tenant (tenant_id),
    position       bigint not null check (position >= 1),
    event_type     core.code not null,
    event_version  smallint not null default 1 check (event_version >= 1),
    company_id     uuid,
    entity_type    core.code not null,
    entity_key     text not null,
    entity_version bigint,
    change         core.code not null,
    occurred_at    timestamptz not null,
    actor_ref      text not null,
    app_id         uuid,
    correlation_id varchar(100) not null,
    is_audit       boolean not null default false,
    chain_ref      jsonb,
    summary        jsonb,
    primary key (tenant_id, position)
);
create index if not exists outbox_audit_time on core.outbox_event (tenant_id, is_audit, occurred_at);
create index if not exists outbox_correlation on core.outbox_event (tenant_id, correlation_id);
create index if not exists outbox_entity on core.outbox_event (tenant_id, entity_type, entity_key, position);

insert into platform.schema_migration (version, description)
values ('0005', 'ledger: chain_head, journal_document, journal_line, command_log, outbox')
on conflict (version) do nothing;

-- ==================== 0006_security_and_integrity.sql ====================
-- 0006 row-level security, grants, protection and integrity triggers (spec 20, section 3, ADR-209; 02, 10; 04, 8)
--
-- Model: the application connects as a login role (core_app, core_job, core_retention, NOINHERIT) and starts
-- every transaction with
--     SET LOCAL ROLE cmd_post;                     -- the command role of the command, never more
--     SET LOCAL app.tenant_id = '<tenant uuid>';   -- from the validated token (ADR-209)
-- Three layers protect the ledger: grants, these triggers, and the hash chain with its anchors (02, 9).
-- A privileged user who disables a trigger is still caught by `chains:verify`.

-- ---------------------------------------------------------------------------------------------------------
-- 1. Row-level security on every tenant table, forced also for the table owner
-- ---------------------------------------------------------------------------------------------------------
do $$
declare t text;
begin
    for t in select tablename from pg_tables where schemaname = 'core' order by tablename loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) '
                           'with check (tenant_id = core.current_tenant_id())', t);
        end if;
    end loop;
end $$;

-- Platform tables stay outside tenant isolation (07, A6), but RLS is on as a second line of defence and so that the
-- Supabase Security Advisor has nothing to report. Reference data is readable by everyone who may query it, a
-- tenant is readable only as the tenant of the transaction, and the migration log is not readable by command roles.
-- The migration role bypasses RLS and is the only one that writes these tables.
alter table platform.ref_currency enable row level security;
alter table platform.ref_country enable row level security;
alter table platform.tenant enable row level security;
alter table platform.schema_migration enable row level security;
drop policy if exists ref_read on platform.ref_currency;
create policy ref_read on platform.ref_currency for select using (true);
drop policy if exists ref_read on platform.ref_country;
create policy ref_read on platform.ref_country for select using (true);
drop policy if exists tenant_read on platform.tenant;
create policy tenant_read on platform.tenant for select using (tenant_id = core.current_tenant_id());
-- platform.schema_migration has no policy: no command role can read or write it.

-- A command role may move only its own chain (02, 9.2: the owning command role updates the head).
drop policy if exists chain_head_period on core.chain_head;
create policy chain_head_period on core.chain_head as restrictive for update to cmd_period
    using (chain_type = 'PERIOD_EVENT') with check (chain_type = 'PERIOD_EVENT');
drop policy if exists chain_head_post on core.chain_head;
create policy chain_head_post on core.chain_head as restrictive for update to cmd_post
    using (chain_type = 'LEDGER') with check (chain_type = 'LEDGER');

-- ---------------------------------------------------------------------------------------------------------
-- 2. Grants. No role has DELETE or TRUNCATE on the transaction layer (ADR-001). Only cmd_retention may purge
--    app events of the outbox (15, 5.4).
-- ---------------------------------------------------------------------------------------------------------
revoke all on all tables in schema core from public;
grant select on all tables in schema core to cmd_read, cmd_config, cmd_period, cmd_post;
grant select on all tables in schema platform to cmd_read, cmd_config, cmd_period, cmd_post, cmd_retention;
grant select, delete on core.outbox_event to cmd_retention;

-- Configuration role (write.config, write.master, period.admin parts): create and change configuration.
grant insert on core.tenant_setting, core.tenant_currency, core.fiscal_calendar, core.company_group, core.company,
      core.ledger, core.group_membership, core.company_setting_version, core.exchange_rate, core.gl_account,
      core.number_series, core.number_series_assignment, core.posting_window,
      core.chain_head, core.outbox_head, core.command_log, core.command_log_result, core.outbox_event
      to cmd_config;
grant update on core.tenant_setting, core.tenant_currency, core.fiscal_calendar, core.company_group, core.company,
      core.ledger, core.gl_account, core.number_series to cmd_config;
grant update (valid_to) on core.group_membership to cmd_config;
grant update (rate, source, first_used_at) on core.exchange_rate to cmd_config;

-- Period role (period.admin, period.hard_close, year_end.*): open years, change period status, own chain.
grant insert on core.fiscal_year, core.fiscal_period, core.period_event, core.number_range_counter,
      core.chain_head, core.command_log, core.command_log_result, core.outbox_event to cmd_period;
grant update (status, year_end_document_id, last_event_id) on core.fiscal_year to cmd_period;
grant update (status, last_event_id) on core.fiscal_period to cmd_period;
grant update (last_seq, last_hash, hash_version, updated_at) on core.chain_head to cmd_period;
grant update (last_position) on core.outbox_head to cmd_period;
grant update (first_used_at) on core.exchange_rate to cmd_period;

-- Posting role (journal.post): documents and lines, counter, ledger chain head, outbox.
grant insert on core.journal_document, core.journal_line, core.command_log, core.command_log_result,
      core.outbox_event, core.chain_head to cmd_post;
grant update (status, reversed_by_document_id) on core.journal_document to cmd_post;
grant update (last_number, updated_at) on core.number_range_counter to cmd_post;
grant update (last_seq, last_hash, hash_version, updated_at) on core.chain_head to cmd_post;
grant update (last_position) on core.outbox_head to cmd_post;
grant update (first_used_at) on core.exchange_rate to cmd_post;

-- ---------------------------------------------------------------------------------------------------------
-- 3. Append-only and no-delete triggers
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.reject_change() returns trigger language plpgsql as $$
begin
    if tg_op = 'DELETE' and tg_table_name = 'outbox_event' and pg_has_role(current_user, 'cmd_retention', 'member') then
        return old;
    end if;
    raise exception 'core.% is append-only: % is not allowed', tg_table_name, tg_op using errcode = '23000';
end $$;

create or replace function core.reject_delete() returns trigger language plpgsql as $$
begin
    raise exception 'core.% has no hard delete (ADR-073): deactivate instead', tg_table_name using errcode = '23000';
end $$;

do $$
declare t text;
begin
    foreach t in array array['period_event', 'command_log', 'command_log_result', 'outbox_event'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update or delete on core.%I for each row execute function core.reject_change()',
                       t || '_append_only', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_change()',
                       t || '_no_truncate', t);
    end loop;
    foreach t in array array['journal_document', 'journal_line', 'chain_head', 'number_range_counter', 'fiscal_year',
                             'fiscal_period', 'company', 'gl_account', 'exchange_rate', 'number_series',
                             'number_series_assignment', 'posting_window', 'company_setting_version', 'ledger',
                             'group_membership', 'outbox_head'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()',
                       t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()',
                       t || '_no_truncate', t);
    end loop;
end $$;

-- ---------------------------------------------------------------------------------------------------------
-- 4. Lock-class guards (02, 10, D2): L1 never changes, S columns only as allowed
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.guard_journal_document() returns trigger language plpgsql as $$
begin
    -- Only the S columns status and reversed_by_document_id may change. The L2 columns header_text and
    -- external_reference stay locked until the change command exists (it needs a change_log row, 02, 8).
    if (to_jsonb(new) - array['status', 'reversed_by_document_id'])
       is distinct from (to_jsonb(old) - array['status', 'reversed_by_document_id']) then
        raise exception 'journal_document: an L1 or L2 column cannot change' using errcode = '23000';
    end if;
    if new.status is distinct from old.status and not (old.status = 'posted' and new.status = 'reversed') then
        raise exception 'journal_document: status can only change from posted to reversed' using errcode = '23000';
    end if;
    if old.reversed_by_document_id is not null and new.reversed_by_document_id is distinct from old.reversed_by_document_id then
        raise exception 'journal_document: reversed_by_document_id is never overwritten (B1)' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists journal_document_guard on core.journal_document;
create trigger journal_document_guard before update on core.journal_document
    for each row execute function core.guard_journal_document();

create or replace function core.guard_journal_line() returns trigger language plpgsql as $$
begin
    -- No column of a line changes yet. The L2 columns (text, dimensions) open with the change command.
    raise exception 'journal_line: lines are never updated' using errcode = '23000';
end $$;
drop trigger if exists journal_line_guard on core.journal_line;
create trigger journal_line_guard before update on core.journal_line
    for each row execute function core.guard_journal_line();

-- Gapless numbering (ADR-007): a counter moves by exactly one, and only forward.
create or replace function core.guard_number_counter() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - array['last_number', 'updated_at']) is distinct from (to_jsonb(old) - array['last_number', 'updated_at']) then
        raise exception 'number_range_counter: key columns cannot change' using errcode = '23000';
    end if;
    if new.last_number <> old.last_number + 1 then
        raise exception 'number_range_counter: last_number must increase by exactly 1 (% to %)', old.last_number, new.last_number
            using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists number_counter_guard on core.number_range_counter;
create trigger number_counter_guard before update on core.number_range_counter
    for each row execute function core.guard_number_counter();

-- Chain heads: created at sequence 0, then moved by exactly one (02, 9.2).
create or replace function core.guard_chain_head() returns trigger language plpgsql as $$
begin
    if tg_op = 'INSERT' then
        if new.last_seq <> 0 then
            raise exception 'chain_head: a new head starts at last_seq 0 with the genesis hash' using errcode = '23000';
        end if;
        return new;
    end if;
    if (to_jsonb(new) - array['last_seq', 'last_hash', 'hash_version', 'updated_at'])
       is distinct from (to_jsonb(old) - array['last_seq', 'last_hash', 'hash_version', 'updated_at']) then
        raise exception 'chain_head: key columns cannot change' using errcode = '23000';
    end if;
    if new.last_seq <> old.last_seq + 1 then
        raise exception 'chain_head: last_seq must increase by exactly 1 (% to %)', old.last_seq, new.last_seq using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists chain_head_guard on core.chain_head;
create trigger chain_head_guard before insert or update on core.chain_head
    for each row execute function core.guard_chain_head();

create or replace function core.guard_outbox_head() returns trigger language plpgsql as $$
begin
    if new.last_position <= old.last_position then
        raise exception 'outbox_head: last_position only moves forward' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists outbox_head_guard on core.outbox_head;
create trigger outbox_head_guard before update on core.outbox_head
    for each row execute function core.guard_outbox_head();

-- Period status is an S column: it changes only together with the matching, latest period_event (04, 8, ADR-041).
create or replace function core.guard_period_status() returns trigger language plpgsql as $$
declare ev core.period_event%rowtype; latest bigint;
begin
    if tg_table_name = 'fiscal_period' then
        if (to_jsonb(new) - array['status', 'last_event_id']) is distinct from (to_jsonb(old) - array['status', 'last_event_id']) then
            raise exception 'fiscal_period: an L1 column cannot change' using errcode = '23000';
        end if;
    else
        if (to_jsonb(new) - array['status', 'last_event_id', 'year_end_document_id'])
           is distinct from (to_jsonb(old) - array['status', 'last_event_id', 'year_end_document_id']) then
            raise exception 'fiscal_year: an L1 column cannot change' using errcode = '23000';
        end if;
    end if;
    if new.status is distinct from old.status or new.last_event_id is distinct from old.last_event_id then
        select * into ev from core.period_event where tenant_id = new.tenant_id and event_id = new.last_event_id;
        if not found then
            raise exception '%: status change without a period_event', tg_table_name using errcode = '23000';
        end if;
        select max(event_seq) into latest from core.period_event where tenant_id = new.tenant_id and company_id = new.company_id;
        if ev.company_id <> new.company_id or ev.fiscal_year <> new.fiscal_year or ev.to_status <> new.status
           or ev.event_seq <> latest
           or (tg_table_name = 'fiscal_period' and ev.period_no is distinct from new.period_no) then
            raise exception '%: the period_event does not match the status change', tg_table_name using errcode = '23000';
        end if;
    end if;
    return new;
end $$;
drop trigger if exists fiscal_period_guard on core.fiscal_period;
create trigger fiscal_period_guard before update on core.fiscal_period
    for each row execute function core.guard_period_status();
drop trigger if exists fiscal_year_guard on core.fiscal_year;
create trigger fiscal_year_guard before update on core.fiscal_year
    for each row execute function core.guard_period_status();

-- Exchange rates are usage-locked (ADR-019, 07, 7.2): a used rate never changes, the identity never changes.
create or replace function core.guard_exchange_rate() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - array['rate', 'source', 'first_used_at']) is distinct from (to_jsonb(old) - array['rate', 'source', 'first_used_at']) then
        raise exception 'exchange_rate: type, currencies and valid_from cannot change' using errcode = '23000';
    end if;
    if old.first_used_at is not null and (new.rate is distinct from old.rate or new.source is distinct from old.source
                                         or new.first_used_at is distinct from old.first_used_at) then
        raise exception 'exchange_rate: a used rate cannot change' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists exchange_rate_guard on core.exchange_rate;
create trigger exchange_rate_guard before update on core.exchange_rate
    for each row execute function core.guard_exchange_rate();

-- Immutable-after-posting columns (IAP, 07, 2.3).
create or replace function core.guard_gl_account() returns trigger language plpgsql as $$
begin
    if new.tax_account is distinct from old.tax_account and not (new.tax_account and not old.tax_account) then
        raise exception 'gl_account: tax_account is never reset' using errcode = '23000';
    end if;
    if (new.account_type, new.open_item_mode, new.currency_code, new.account_no)
       is distinct from (old.account_type, old.open_item_mode, old.currency_code, old.account_no)
       and exists (select 1 from core.journal_line l
                   where l.tenant_id = old.tenant_id and l.company_id = old.company_id and l.account_id = old.account_id) then
        raise exception 'gl_account: account type, open item mode, currency and number are fixed once the account has postings'
            using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists gl_account_guard on core.gl_account;
create trigger gl_account_guard before update on core.gl_account
    for each row execute function core.guard_gl_account();

create or replace function core.guard_company() returns trigger language plpgsql as $$
begin
    if (new.country_code, new.local_currency, new.reporting_currency) is distinct from
       (old.country_code, old.local_currency, old.reporting_currency)
       and exists (select 1 from core.journal_document d where d.tenant_id = old.tenant_id and d.company_id = old.company_id) then
        raise exception 'company: country and currencies are fixed once the company has postings' using errcode = '23000';
    end if;
    if new.fiscal_calendar_id is distinct from old.fiscal_calendar_id
       and exists (select 1 from core.fiscal_year y where y.tenant_id = old.tenant_id and y.company_id = old.company_id) then
        raise exception 'company: the calendar is fixed once a fiscal year is open' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists company_guard on core.company;
create trigger company_guard before update on core.company
    for each row execute function core.guard_company();

-- ---------------------------------------------------------------------------------------------------------
-- 5. Integrity checks at commit (deferred constraint triggers): backstops for the posting command (02, 3)
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.check_document_balance() returns trigger language plpgsql as $$
declare s_tc numeric; s_lc numeric; s_gc numeric; s_rc numeric; n int; n_rc int;
begin
    select sum(amount_tc), sum(amount_lc), sum(amount_gc), sum(amount_rc), count(*), count(amount_rc)
      into s_tc, s_lc, s_gc, s_rc, n, n_rc
      from core.journal_line
     where tenant_id = new.tenant_id and company_id = new.company_id and document_id = new.document_id;
    if s_tc <> 0 or s_lc <> 0 or s_gc <> 0 then
        raise exception 'document % does not balance: tc %, lc %, gc %', new.document_id, s_tc, s_lc, s_gc using errcode = '23514';
    end if;
    if n_rc > 0 and (n_rc <> n or s_rc <> 0) then
        raise exception 'document % has an unbalanced or partial reporting currency', new.document_id using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists journal_line_balance on core.journal_line;
create constraint trigger journal_line_balance after insert on core.journal_line
    deferrable initially deferred for each row execute function core.check_document_balance();

create or replace function core.check_document_has_lines() returns trigger language plpgsql as $$
begin
    if not exists (select 1 from core.journal_line where tenant_id = new.tenant_id and company_id = new.company_id
                   and document_id = new.document_id) then
        raise exception 'document % has no lines', new.document_id using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists journal_document_has_lines on core.journal_document;
create constraint trigger journal_document_has_lines after insert on core.journal_document
    deferrable initially deferred for each row execute function core.check_document_has_lines();

-- The ledger chain: the head equals the newest document, the document links to its predecessor, and sequence 1
-- starts from the genesis value of 02, 9.3a (computed here in SQL from the same text as the C# library).
create or replace function core.check_ledger_chain() returns trigger language plpgsql as $$
declare h core.chain_head%rowtype; max_seq bigint; max_hash bytea; expected_prev bytea;
begin
    select * into h from core.chain_head
     where tenant_id = new.tenant_id and company_id = new.company_id and chain_type = 'LEDGER' and scope_key = new.ledger_id::text;
    if not found then
        raise exception 'no LEDGER chain head for ledger %', new.ledger_id using errcode = '23514';
    end if;
    select chain_seq, row_hash into max_seq, max_hash from core.journal_document
     where tenant_id = new.tenant_id and company_id = new.company_id and ledger_id = new.ledger_id
     order by chain_seq desc limit 1;
    if h.last_seq <> max_seq or h.last_hash <> max_hash then
        raise exception 'LEDGER chain head (seq %) does not match the newest document (seq %)', h.last_seq, max_seq using errcode = '23514';
    end if;
    if new.chain_seq = 1 then
        expected_prev := sha256(convert_to('genesis|' || new.tenant_id::text || '|' || new.company_id::text || '|LEDGER|' || new.ledger_id::text, 'UTF8'));
    else
        select row_hash into expected_prev from core.journal_document
         where tenant_id = new.tenant_id and company_id = new.company_id and ledger_id = new.ledger_id and chain_seq = new.chain_seq - 1;
    end if;
    if expected_prev is distinct from new.prev_hash then
        raise exception 'document % does not link to its predecessor in the chain', new.document_id using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists journal_document_chain on core.journal_document;
create constraint trigger journal_document_chain after insert on core.journal_document
    deferrable initially deferred for each row execute function core.check_ledger_chain();

-- Outbox positions never run past the head (15, 5.2).
create or replace function core.check_outbox_position() returns trigger language plpgsql as $$
declare head bigint;
begin
    select last_position into head from core.outbox_head where tenant_id = new.tenant_id;
    if head is null or new.position > head then
        raise exception 'outbox_event position % is beyond outbox_head %', new.position, head using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists outbox_event_position on core.outbox_event;
create constraint trigger outbox_event_position after insert on core.outbox_event
    deferrable initially deferred for each row execute function core.check_outbox_position();

insert into platform.schema_migration (version, description)
values ('0006', 'security: RLS, grants, protection and integrity triggers')
on conflict (version) do nothing;

-- ==================== 0007_posting_period_lock.sql ====================
-- 0007 the posting command takes a share lock on the period rows (06, 9, lock order step 3).
-- PostgreSQL only allows SELECT ... FOR SHARE for a role with UPDATE privilege on at least one column. cmd_post got no
-- UPDATE on the period tables in 0006, so the lock failed with 42501 (finding F-IMPL-9, found by the posting tests).
-- The grant is on last_event_id only, and the guard trigger of 0006 (guard_period_status) rejects every change of it that
-- does not match the latest period_event of the same period and status. The role can lock the row, it cannot change it.
-- The share lock is what makes a period close wait for a running posting, and a posting after the close see the new status.
grant update (last_event_id) on core.fiscal_period, core.fiscal_year to cmd_post;

insert into platform.schema_migration (version, description)
values ('0007', 'posting role may lock period rows for share (last_event_id guarded by trigger)')
on conflict (version) do nothing;

-- ==================== 0008_migration_role_membership.sql ====================
-- 0008 the migration role may switch to the command roles. Needed to run db/tests/001_protection.sql on Supabase, where
-- the SQL Editor runs as postgres without superuser rights (set role needs membership). Found when the tests ran there.
-- It gives the migration role nothing it does not have: it already owns every object. Skipped where no role postgres exists.
do $$ begin
    if exists (select 1 from pg_roles where rolname = 'postgres') then
        grant cmd_read, cmd_config, cmd_period, cmd_post, cmd_retention to postgres;
    end if;
end $$;

insert into platform.schema_migration (version, description)
values ('0008', 'migration role is a member of the command roles (tests on Supabase)')
on conflict (version) do nothing;

-- ==================== 0009_config_outbox_head.sql ====================
-- 0009 the configuration role may take outbox positions. Every command writes its outbox event in its own transaction
-- and moves outbox_head last (06, 6.3, class 7). 0006 gave that update to cmd_post and cmd_period only, so
-- companies:activate (a configuration command that emits company.activated) could not run (finding F-IMPL-11).
-- The guard trigger outbox_head_guard still allows only a forward move.
grant update (last_position) on core.outbox_head to cmd_config;

insert into platform.schema_migration (version, description)
values ('0009', 'configuration role may move outbox_head forward')
on conflict (version) do nothing;

-- ==================== 0010_document_lookup.sql ====================
-- 0010 look up a document by its id alone. journal-documents:reverse (06, 5.3) takes only document_id, while the primary
-- key of journal_document leads with company_id.
create index if not exists jd_document on core.journal_document (tenant_id, document_id);

insert into platform.schema_migration (version, description)
values ('0010', 'journal_document lookup by document_id')
on conflict (version) do nothing;

-- ==================== 0011_account_roles.sql ====================
-- 0011 account_role_assignment (07, 6.3): the accounts the core posts to on its own (rounding, FX, retained earnings,
-- intercompany, migration). The roles that depend on item group, warehouse, item or partner belong to
-- account_determination (10, 3.9) and are not part of this table.

create table if not exists core.account_role_assignment (
    tenant_id              uuid not null,
    company_id             uuid not null,
    assignment_id          uuid not null default gen_random_uuid(),
    role_code              core.code not null check (role_code in (
        'ROUNDING', 'TAX_ROUNDING', 'FX_REALISED', 'FX_UNREALISED_GAIN', 'FX_UNREALISED_LOSS', 'RETAINED_EARNINGS',
        'IC_RECEIVABLE', 'IC_PAYABLE', 'VAT_SETTLEMENT', 'MIGRATION_CLEARING', 'HISTORY_RESULT')),
    currency_code          char(3) references platform.ref_currency(currency_code),
    counterpart_company_id uuid,
    vat_registration_id    uuid,      -- no FK: company_vat_registration (08, 4.1) does not exist yet
    account_id             uuid not null,
    effective_from         timestamptz not null,
    primary key (tenant_id, company_id, assignment_id),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, company_id, account_id) references core.gl_account (tenant_id, company_id, account_id),
    foreign key (tenant_id, counterpart_company_id) references core.company (tenant_id, company_id),
    -- 6.3: a currency belongs to the roles that are per currency, a counterpart to the IC roles, a registration to VAT_SETTLEMENT.
    check (currency_code is null or role_code in ('ROUNDING', 'FX_UNREALISED_GAIN', 'FX_UNREALISED_LOSS')),
    check ((counterpart_company_id is not null) = (role_code in ('IC_RECEIVABLE', 'IC_PAYABLE'))),
    check (counterpart_company_id is null or counterpart_company_id <> company_id),
    check (vat_registration_id is null or role_code = 'VAT_SETTLEMENT')
);
-- The unique key of 6.3 with the nullable parts replaced by a fixed marker (ADR-149, D5).
create unique index if not exists account_role_assignment_key on core.account_role_assignment (
    tenant_id, company_id, role_code,
    coalesce(currency_code, '***'),
    coalesce(counterpart_company_id, '00000000-0000-0000-0000-000000000000'::uuid),
    coalesce(vat_registration_id, '00000000-0000-0000-0000-000000000000'::uuid),
    effective_from);
create index if not exists account_role_assignment_account on core.account_role_assignment (tenant_id, company_id, account_id);

-- ---------------------------------------------------------------------------------------------------------
-- Security: forced RLS, read for every command role, insert for the configuration role, never update or delete.
-- A change of a role is a new row with a later effective_from (V table).
-- ---------------------------------------------------------------------------------------------------------
alter table core.account_role_assignment enable row level security;
alter table core.account_role_assignment force row level security;
do $$ begin
    if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = 'account_role_assignment' and policyname = 'tenant_isolation') then
        create policy tenant_isolation on core.account_role_assignment using (tenant_id = core.current_tenant_id())
            with check (tenant_id = core.current_tenant_id());
    end if;
end $$;
revoke all on core.account_role_assignment from public;
grant select on core.account_role_assignment to cmd_read, cmd_config, cmd_period, cmd_post;
grant insert on core.account_role_assignment to cmd_config;

drop trigger if exists account_role_assignment_append_only on core.account_role_assignment;
create trigger account_role_assignment_append_only before update or delete on core.account_role_assignment
    for each row execute function core.reject_change();
drop trigger if exists account_role_assignment_no_truncate on core.account_role_assignment;
create trigger account_role_assignment_no_truncate before truncate on core.account_role_assignment
    for each statement execute function core.reject_change();

-- ---------------------------------------------------------------------------------------------------------
-- The account rules of the role table (07, 6.3) as a backstop. The command checks the same rules first and answers with
-- parameters; this trigger stops every other writer. Error code in the message: CONFIG.ROLE_ACCOUNT_RULE_VIOLATED.
-- Not checked here, because the table does not exist yet: "no mandatory dimension rules" (account_dimension_rule, 6.2).
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.guard_account_role_assignment() returns trigger language plpgsql as $$
declare a core.gl_account%rowtype; pl boolean; bs boolean;
begin
    select * into a from core.gl_account
     where tenant_id = new.tenant_id and company_id = new.company_id and account_id = new.account_id;
    if not found then
        raise exception 'CONFIG.INVALID_REFERENCE: account % of the role % does not exist', new.account_id, new.role_code using errcode = '23503';
    end if;
    pl := new.role_code in ('ROUNDING', 'TAX_ROUNDING', 'FX_REALISED', 'FX_UNREALISED_GAIN', 'FX_UNREALISED_LOSS');
    bs := new.role_code in ('IC_RECEIVABLE', 'IC_PAYABLE', 'VAT_SETTLEMENT', 'MIGRATION_CLEARING', 'HISTORY_RESULT');
    if pl and a.account_type not in ('REVENUE', 'EXPENSE') then
        raise exception 'CONFIG.ROLE_ACCOUNT_RULE_VIOLATED: role % needs a P&L account (ACCOUNT_TYPE)', new.role_code using errcode = '23514';
    end if;
    if bs and a.account_type not in ('ASSET', 'LIABILITY', 'EQUITY') then
        raise exception 'CONFIG.ROLE_ACCOUNT_RULE_VIOLATED: role % needs a balance sheet account (ACCOUNT_TYPE)', new.role_code using errcode = '23514';
    end if;
    if new.role_code = 'RETAINED_EARNINGS' and a.account_type <> 'EQUITY' then
        raise exception 'CONFIG.ROLE_ACCOUNT_RULE_VIOLATED: role RETAINED_EARNINGS needs an EQUITY account (ACCOUNT_TYPE)' using errcode = '23514';
    end if;
    if new.role_code = 'RETAINED_EARNINGS' and a.revalue_flag then
        raise exception 'CONFIG.REVALUE_FLAG_ON_RETAINED_EARNINGS: the account has revalue_flag' using errcode = '23514';
    end if;
    if a.open_item_mode <> 'NONE' then
        raise exception 'CONFIG.ROLE_ACCOUNT_RULE_VIOLATED: role % needs open_item_mode NONE (OPEN_ITEM_MODE)', new.role_code using errcode = '23514';
    end if;
    if exists (select 1 from core.account_role_assignment r
                where r.tenant_id = new.tenant_id and r.company_id = new.company_id and r.account_id = new.account_id
                  and r.role_code <> new.role_code) then
        raise exception 'CONFIG.ROLE_ACCOUNT_RULE_VIOLATED: the account has another role (ONE_ROLE_PER_ACCOUNT)' using errcode = '23514';
    end if;
    if new.currency_code is not null and a.currency_code is not null and a.currency_code <> new.currency_code then
        raise exception 'CONFIG.ROLE_ACCOUNT_RULE_VIOLATED: the account is for % only (CURRENCY)', a.currency_code using errcode = '23514';
    end if;
    if new.currency_code is null and a.currency_code is not null then
        raise exception 'CONFIG.ROLE_ACCOUNT_RULE_VIOLATED: a default row needs an account without currency (CURRENCY)' using errcode = '23514';
    end if;
    if a.tax_account and new.role_code <> 'VAT_SETTLEMENT' then
        raise exception 'CONFIG.ROLE_ACCOUNT_RULE_VIOLATED: a tax account accepts only VAT_SETTLEMENT (TAX_ACCOUNT)' using errcode = '23514';
    end if;
    return new;
end $$;
drop trigger if exists account_role_assignment_guard on core.account_role_assignment;
create trigger account_role_assignment_guard before insert on core.account_role_assignment
    for each row execute function core.guard_account_role_assignment();

-- gl_account: what a role row fixes (07, 6.1 and the role rules F8, 1).
create or replace function core.guard_gl_account() returns trigger language plpgsql as $$
begin
    if new.tax_account is distinct from old.tax_account and not (new.tax_account and not old.tax_account) then
        raise exception 'gl_account: tax_account is never reset' using errcode = '23000';
    end if;
    if (new.account_type, new.open_item_mode, new.currency_code, new.account_no)
       is distinct from (old.account_type, old.open_item_mode, old.currency_code, old.account_no)
       and exists (select 1 from core.journal_line l
                   where l.tenant_id = old.tenant_id and l.company_id = old.company_id and l.account_id = old.account_id) then
        raise exception 'gl_account: account type, open item mode, currency and number are fixed once the account has postings'
            using errcode = '23000';
    end if;
    if (new.account_type, new.open_item_mode) is distinct from (old.account_type, old.open_item_mode)
       and exists (select 1 from core.account_role_assignment r
                   where r.tenant_id = old.tenant_id and r.company_id = old.company_id and r.account_id = old.account_id) then
        raise exception 'CONFIG.REFERENCED: account type and open item mode are fixed while a role refers to the account' using errcode = '23000';
    end if;
    if new.revalue_flag and not old.revalue_flag
       and exists (select 1 from core.account_role_assignment r
                   where r.tenant_id = old.tenant_id and r.company_id = old.company_id and r.account_id = old.account_id
                     and r.role_code = 'RETAINED_EARNINGS') then
        raise exception 'CONFIG.REVALUE_FLAG_ON_RETAINED_EARNINGS: the account has the role RETAINED_EARNINGS' using errcode = '23000';
    end if;
    return new;
end $$;

insert into platform.schema_migration (version, description)
values ('0011', 'account_role_assignment with the account rules of the role table')
on conflict (version) do nothing;

-- ==================== 0012_change_logs.sql ====================
-- 0012 change_log (02, 8) and master_change_log (07, 10.1): the field-level evidence of L2 changes of journal records
-- and of changes of master data. Both are append-only. No command writes them yet: change_log waits for
-- journal-documents:change-open-fields, master_change_log for the first {resource}:update of a master table (M).
-- V tables (such as account_role_assignment) have no rows here: their rows are the history (07, 10.1).

-- ---------------------------------------------------------------------------------------------------------
-- change_log (02, 8)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.change_log (
    tenant_id       uuid not null,
    change_id       uuid not null default gen_random_uuid(),
    change_set_id   uuid not null,
    company_id      uuid not null,
    entity_type     core.code not null check (entity_type in (
        'DOCUMENT', 'LINE', 'LINE_OPEN_ITEM', 'LINE_DIMENSION', 'LEGAL_SNAPSHOT', 'CLEARING', 'TAX_EVIDENCE')),
    document_id     uuid,
    clearing_id     uuid,     -- no FK: clearing (03, 4.1) does not exist yet
    line_no         int,
    sub_key         varchar(50),
    field_name      core.code not null,
    value_type      core.code not null check (value_type in ('AMOUNT', 'DATE', 'TEXT', 'ID', 'CODE', 'BOOL')),
    old_value       varchar(500),
    new_value       varchar(500),
    lock_class      core.code not null check (lock_class in ('L2', 'L1*')),
    period_status   core.code not null check (period_status in ('OPEN', 'SOFT_CLOSED', 'NONE')),
    reason_code     core.code not null,
    reason_text     varchar(500),
    changed_by      varchar(100) not null,
    changed_at      timestamptz not null,
    correlation_id  varchar(100) not null,
    idempotency_key varchar(100) not null,
    primary key (tenant_id, change_id),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, company_id, document_id) references core.journal_document (tenant_id, company_id, document_id),
    foreign key (tenant_id, company_id, document_id, line_no) references core.journal_line (tenant_id, company_id, document_id, line_no),
    -- 02, 8: exactly one of document_id and clearing_id is set. CLEARING has the clearing and no line.
    check ((document_id is null) <> (clearing_id is null)),
    check ((entity_type = 'CLEARING') = (clearing_id is not null)),
    -- line_no: null for header changes and for CLEARING, set for the entity types that belong to a line.
    check ((entity_type in ('LINE', 'LINE_OPEN_ITEM', 'LINE_DIMENSION', 'TAX_EVIDENCE')) = (line_no is not null)),
    -- L2 changes happen in an open or soft-closed period (a hard-closed period rejects them, L3). The one logged L1
    -- exception, the retention overwrite of the legal snapshot, is not period-governed and has the reason SYSTEM.
    check ((lock_class = 'L2' and period_status in ('OPEN', 'SOFT_CLOSED') and reason_code <> 'SYSTEM')
        or (lock_class = 'L1*' and period_status = 'NONE' and reason_code = 'SYSTEM' and entity_type = 'LEGAL_SNAPSHOT')),
    check (old_value is distinct from new_value)
);
create index if not exists change_log_document on core.change_log (tenant_id, company_id, document_id, line_no);
create index if not exists change_log_clearing on core.change_log (tenant_id, company_id, clearing_id);
create index if not exists change_log_correlation on core.change_log (tenant_id, correlation_id);
create index if not exists change_log_time on core.change_log (tenant_id, changed_at);

-- ---------------------------------------------------------------------------------------------------------
-- master_change_log (07, 10.1)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.master_change_log (
    tenant_id      uuid not null,
    change_id      uuid not null default gen_random_uuid(),
    change_set_id  uuid not null,
    entity_type    core.code not null,
    entity_id      varchar(100) not null,
    action         core.code not null check (action in ('CREATE', 'UPDATE', 'DEACTIVATE', 'REACTIVATE', 'ANONYMISE', 'CLEAR')),
    app_id         uuid,      -- no FK: app registration (15, 4) does not exist yet
    field_name     core.code,
    is_pii         boolean not null default false,
    old_value      varchar(500),
    new_value      varchar(500),
    reason_code    core.code,
    changed_by     varchar(100) not null,
    changed_at     timestamptz not null,
    correlation_id varchar(100) not null,
    command_log_id uuid not null,
    primary key (tenant_id, change_id),
    foreign key (tenant_id) references platform.tenant (tenant_id),
    -- The command writes its log row in the same transaction, after the change rows, so the check runs at commit.
    foreign key (tenant_id, command_log_id) references core.command_log (tenant_id, command_log_id) deferrable initially deferred,
    -- Null for CREATE (the whole row is the new state) and for DEACTIVATE. A field change names its field.
    check (action not in ('CREATE', 'DEACTIVATE') or field_name is null),
    check (action <> 'UPDATE' or field_name is not null),
    -- The log never holds a personal value (07, 10.1). Anonymisation does not touch it, because it never held the values.
    check (not is_pii or (old_value is null and new_value is null)),
    -- A create or a deactivation carries no field values. An update changes a value.
    check (action not in ('CREATE', 'DEACTIVATE') or (old_value is null and new_value is null)),
    check (action <> 'UPDATE' or is_pii or old_value is distinct from new_value)
);
create index if not exists master_change_log_entity on core.master_change_log (tenant_id, entity_type, entity_id, changed_at);
create index if not exists master_change_log_correlation on core.master_change_log (tenant_id, correlation_id);
create index if not exists master_change_log_set on core.master_change_log (tenant_id, change_set_id);

-- ---------------------------------------------------------------------------------------------------------
-- Security: forced RLS, read for every command role, insert only for the roles that write the log, never update or delete.
-- change_log: the posting role runs the change command (02, 10 lists "the change command role"), the retention role
-- writes the L1* row of its snapshot overwrite. master_change_log: the configuration role, and the retention role for ANONYMISE.
-- ---------------------------------------------------------------------------------------------------------
do $$
declare t text;
begin
    foreach t in array array['change_log', 'master_change_log'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post', t);
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update or delete on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_change()', t || '_no_truncate', t);
    end loop;
end $$;
grant insert on core.change_log to cmd_post, cmd_retention;
grant insert on core.master_change_log to cmd_config, cmd_retention;
grant select on core.change_log, core.master_change_log to cmd_retention;

insert into platform.schema_migration (version, description)
values ('0012', 'change_log and master_change_log, append-only')
on conflict (version) do nothing;

-- ==================== 0013_l2_guard.sql ====================
-- 0013 The L2 columns open (F-IMPL-3, 02, 8 and 10): header_text and external_reference of a document and line_text of a line
-- can change, and only together with a change_log row of the same transaction, and never in a hard-closed period (L3).
-- Every other column stays locked: L1 never changes, the S columns of a document stay as 0006 allows them.
-- Not built: the typed dimensions of a line (cost_center_id and the three others), because the dimension tables that
-- validate them do not exist (06, 5.4 P4), the free dimensions, the open-item fields and the tax evidence.

-- "The same transaction" is checked by content and by time, not by transaction id, which breaks under savepoints (F-IMPL-2):
-- the log row must carry the old and the new value, the lock class L2, the status of the governing period, and the
-- timestamp of this transaction (the command writes it with now()).
create or replace function core.require_l2_log(
    p_tenant uuid, p_company uuid, p_document uuid, p_line_no int, p_field text, p_old text, p_new text,
    p_fiscal_year int, p_fiscal_period int) returns void language plpgsql as $$
declare
    v_status text;
begin
    select status into v_status from core.fiscal_period
     where tenant_id = p_tenant and company_id = p_company and fiscal_year = p_fiscal_year and period_no = p_fiscal_period;
    if v_status = 'HARD_CLOSED' then
        raise exception 'LOCK.FIELD_LOCKED_L3: % cannot change in a hard-closed period', p_field using errcode = '23000';
    end if;
    if not exists (
        select 1 from core.change_log c
         where c.tenant_id = p_tenant and c.company_id = p_company and c.document_id = p_document
           and c.line_no is not distinct from p_line_no
           and c.entity_type = case when p_line_no is null then 'DOCUMENT' else 'LINE' end
           and c.field_name = p_field
           and c.old_value is not distinct from p_old and c.new_value is not distinct from p_new
           and c.lock_class = 'L2' and c.period_status = v_status
           and c.changed_at = transaction_timestamp()) then
        raise exception 'journal record: the L2 column % cannot change without a matching change_log row in this transaction', p_field
            using errcode = '23000';
    end if;
end $$;

create or replace function core.guard_journal_document() returns trigger language plpgsql as $$
begin
    -- The S columns status and reversed_by_document_id and the L2 columns header_text and external_reference may change.
    -- Everything else is L1.
    if (to_jsonb(new) - array['status', 'reversed_by_document_id', 'header_text', 'external_reference'])
       is distinct from (to_jsonb(old) - array['status', 'reversed_by_document_id', 'header_text', 'external_reference']) then
        raise exception 'journal_document: an L1 column cannot change' using errcode = '23000';
    end if;
    if new.status is distinct from old.status and not (old.status = 'posted' and new.status = 'reversed') then
        raise exception 'journal_document: status can only change from posted to reversed' using errcode = '23000';
    end if;
    if old.reversed_by_document_id is not null and new.reversed_by_document_id is distinct from old.reversed_by_document_id then
        raise exception 'journal_document: reversed_by_document_id is never overwritten (B1)' using errcode = '23000';
    end if;
    if new.header_text is distinct from old.header_text then
        perform core.require_l2_log(new.tenant_id, new.company_id, new.document_id, null, 'header_text',
                                    old.header_text, new.header_text, new.fiscal_year, new.fiscal_period);
    end if;
    if new.external_reference is distinct from old.external_reference then
        perform core.require_l2_log(new.tenant_id, new.company_id, new.document_id, null, 'external_reference',
                                    old.external_reference, new.external_reference, new.fiscal_year, new.fiscal_period);
    end if;
    return new;
end $$;

create or replace function core.guard_journal_line() returns trigger language plpgsql as $$
begin
    -- Only line_text is open. The typed dimensions open with the dimension tables.
    if (to_jsonb(new) - 'line_text') is distinct from (to_jsonb(old) - 'line_text') then
        raise exception 'journal_line: only line_text can change, and only through the change command' using errcode = '23000';
    end if;
    if new.line_text is distinct from old.line_text then
        perform core.require_l2_log(new.tenant_id, new.company_id, new.document_id, new.line_no, 'line_text',
                                    old.line_text, new.line_text, new.fiscal_year, new.fiscal_period);
    end if;
    return new;
end $$;

-- The posting role runs the change command (02, 10). It gets UPDATE on the open columns only.
grant update (header_text, external_reference) on core.journal_document to cmd_post;
grant update (line_text) on core.journal_line to cmd_post;

insert into platform.schema_migration (version, description)
values ('0013', 'L2 columns of documents and lines open with a change_log row (F-IMPL-3)')
on conflict (version) do nothing;

-- ==================== 0014_open_items.sql ====================
-- 0014 journal_line_open_item (02, 5A, ADR-033): the open-item attributes of a line on an open-item-managed account.
-- Row existence marks an open item. This slice builds the accounts of mode GL_OPEN_ITEM (no partner). The accounts of mode
-- CONTROL need business_partner (07, 9.1), which does not exist yet: partner_id has no foreign key and the backstop below
-- rejects a CONTROL line, because a CONTROL line needs a partner. The clearing tables (03) do not exist either, so the S columns
-- (clearing_status, cleared_amount_*, last_clearing_id) cannot change yet and last_clearing_id has no foreign key.

create table if not exists core.journal_line_open_item (
    tenant_id             uuid not null,
    company_id            uuid not null,
    document_id           uuid not null,
    line_no               int  not null,
    partner_id            uuid,                 -- L1. No FK until business_partner exists
    baseline_date         date,                 -- L2
    payment_terms_id      uuid,                 -- L2. No FK until payment_terms exists (07, 9.6)
    due_date              date,                 -- L2. Mandatory for CONTROL accounts
    discount_due_date     date,                 -- L2
    discount_amount_tc    core.amt,             -- L2. Informational: the core posts no discount (Q9)
    payment_block         core.code,            -- L2
    dunning_block         core.code,            -- L2
    payment_reference     varchar(100),         -- L2
    bank_account_id       uuid,                 -- L2. No FK until company_bank_account exists (07, 9.5)
    legacy_document_date  date,                 -- L1. Migrated open items (13, 6.3)
    legacy_posting_date   date,                 -- L1
    legacy_document_ref   varchar(100),         -- L1
    clearing_status       core.code not null default 'OPEN' check (clearing_status in ('OPEN', 'PARTIAL', 'CLEARED')),  -- S
    cleared_amount_tc     core.amt not null default 0,   -- S
    cleared_amount_lc     core.amt not null default 0,   -- S
    cleared_amount_gc     core.amt not null default 0,   -- S
    cleared_amount_rc     core.amt,                      -- S. Null if the line has no RC amount
    last_clearing_id      uuid,                 -- S. No FK until clearing exists (03, 4.1)
    primary key (tenant_id, company_id, document_id, line_no),
    foreign key (tenant_id, company_id, document_id, line_no) references core.journal_line (tenant_id, company_id, document_id, line_no),
    -- a status that says nothing is cleared has nothing cleared
    check (clearing_status <> 'OPEN' or (cleared_amount_tc = 0 and cleared_amount_lc = 0 and cleared_amount_gc = 0 and coalesce(cleared_amount_rc, 0) = 0)),
    check (clearing_status = 'OPEN' or last_clearing_id is not null),
    check (discount_amount_tc is null or discount_amount_tc >= 0)
);
create index if not exists jloi_partner_status on core.journal_line_open_item (tenant_id, company_id, partner_id, clearing_status);
create index if not exists jloi_partner_due on core.journal_line_open_item (tenant_id, company_id, partner_id, due_date);

-- ---------------------------------------------------------------------------------------------------------
-- Security: forced RLS, read for every command role, insert by the posting role, UPDATE on the L2 columns for the change command
-- (the posting role runs it, 02, 10). The S columns get their own grant when the clearing role exists. No delete.
-- ---------------------------------------------------------------------------------------------------------
alter table core.journal_line_open_item enable row level security;
alter table core.journal_line_open_item force row level security;
do $$ begin
    if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = 'journal_line_open_item' and policyname = 'tenant_isolation') then
        create policy tenant_isolation on core.journal_line_open_item using (tenant_id = core.current_tenant_id())
            with check (tenant_id = core.current_tenant_id());
    end if;
end $$;
revoke all on core.journal_line_open_item from public;
grant select on core.journal_line_open_item to cmd_read, cmd_config, cmd_period, cmd_post;
grant insert on core.journal_line_open_item to cmd_post;
grant update (baseline_date, payment_terms_id, due_date, discount_due_date, discount_amount_tc, payment_block, dunning_block,
              payment_reference, bank_account_id) on core.journal_line_open_item to cmd_post;
do $$ begin
    execute 'drop trigger if exists journal_line_open_item_no_delete on core.journal_line_open_item';
    execute 'create trigger journal_line_open_item_no_delete before delete on core.journal_line_open_item for each row execute function core.reject_delete()';
    execute 'drop trigger if exists journal_line_open_item_no_truncate on core.journal_line_open_item';
    execute 'create trigger journal_line_open_item_no_truncate before truncate on core.journal_line_open_item for each statement execute function core.reject_delete()';
end $$;

-- ---------------------------------------------------------------------------------------------------------
-- The L2 guard knows the entity type (0013 chose DOCUMENT or LINE by the line number). The nine-argument form of 0013 stays
-- and calls the new one.
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.require_l2_log(
    p_tenant uuid, p_company uuid, p_document uuid, p_line_no int, p_field text, p_old text, p_new text,
    p_fiscal_year int, p_fiscal_period int, p_entity text) returns void language plpgsql as $$
declare
    v_status text;
begin
    select status into v_status from core.fiscal_period
     where tenant_id = p_tenant and company_id = p_company and fiscal_year = p_fiscal_year and period_no = p_fiscal_period;
    if v_status = 'HARD_CLOSED' then
        raise exception 'LOCK.FIELD_LOCKED_L3: % cannot change in a hard-closed period', p_field using errcode = '23000';
    end if;
    if not exists (
        select 1 from core.change_log c
         where c.tenant_id = p_tenant and c.company_id = p_company and c.document_id = p_document
           and c.line_no is not distinct from p_line_no
           and c.entity_type = p_entity
           and c.field_name = p_field
           and c.old_value is not distinct from p_old and c.new_value is not distinct from p_new
           and c.lock_class = 'L2' and c.period_status = v_status
           and c.changed_at = transaction_timestamp()) then
        raise exception 'journal record: the L2 column % cannot change without a matching change_log row in this transaction', p_field
            using errcode = '23000';
    end if;
end $$;

create or replace function core.require_l2_log(
    p_tenant uuid, p_company uuid, p_document uuid, p_line_no int, p_field text, p_old text, p_new text,
    p_fiscal_year int, p_fiscal_period int) returns void language sql as $$
    select core.require_l2_log(p_tenant, p_company, p_document, p_line_no, p_field, p_old, p_new, p_fiscal_year, p_fiscal_period,
                               case when p_line_no is null then 'DOCUMENT' else 'LINE' end)
$$;

-- ---------------------------------------------------------------------------------------------------------
-- Lock classes of the open item (02, 5A and 10): L1 never changes, the L2 columns change with a change_log row (entity type
-- LINE_OPEN_ITEM), the S columns change only with a clearing, which cannot exist yet.
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.guard_journal_line_open_item() returns trigger language plpgsql as $$
declare
    v_year int; v_period int;
    f text;
    l2 constant text[] := array['baseline_date', 'payment_terms_id', 'due_date', 'discount_due_date', 'discount_amount_tc',
                                'payment_block', 'dunning_block', 'payment_reference', 'bank_account_id'];
    s  constant text[] := array['clearing_status', 'cleared_amount_tc', 'cleared_amount_lc', 'cleared_amount_gc', 'cleared_amount_rc', 'last_clearing_id'];
begin
    if (to_jsonb(new) - l2 - s) is distinct from (to_jsonb(old) - l2 - s) then
        raise exception 'journal_line_open_item: an L1 column cannot change' using errcode = '23000';
    end if;
    if (to_jsonb(new) - l2) is distinct from (to_jsonb(old) - l2) then
        raise exception 'journal_line_open_item: the S columns change only with a clearing, and clearing is not built yet' using errcode = '23000';
    end if;
    select fiscal_year, fiscal_period into v_year, v_period from core.journal_line
     where tenant_id = new.tenant_id and company_id = new.company_id and document_id = new.document_id and line_no = new.line_no;
    foreach f in array l2 loop
        if (to_jsonb(new) ->> f) is distinct from (to_jsonb(old) ->> f) then
            perform core.require_l2_log(new.tenant_id, new.company_id, new.document_id, new.line_no, f,
                                        to_jsonb(old) ->> f, to_jsonb(new) ->> f, v_year, v_period, 'LINE_OPEN_ITEM');
        end if;
    end loop;
    return new;
end $$;
drop trigger if exists journal_line_open_item_guard on core.journal_line_open_item;
create trigger journal_line_open_item_guard before update on core.journal_line_open_item
    for each row execute function core.guard_journal_line_open_item();

-- ---------------------------------------------------------------------------------------------------------
-- Backstop at commit (02, 5A): a line on an open-item account has a row, a line on a NONE account has none, a CONTROL line has a
-- partner. Row existence is decided at posting, so the check reads the account once at commit. The lines of 02, 5A that are
-- exempt (REVAL_ADJUSTMENT, CLOSING, HISTORY_PL, OPENING) carry no row. With no partner table yet, a CONTROL line cannot pass.
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.check_open_item_rows() returns trigger language plpgsql as $$
declare
    v_type text; v_account uuid; v_mode text; v_partner uuid; v_has boolean;
begin
    select line_type, account_id into v_type, v_account from core.journal_line
     where tenant_id = new.tenant_id and company_id = new.company_id and document_id = new.document_id and line_no = new.line_no;
    if v_type in ('REVAL_ADJUSTMENT', 'CLOSING', 'HISTORY_PL', 'OPENING') then
        return null;
    end if;
    select open_item_mode into v_mode from core.gl_account
     where tenant_id = new.tenant_id and company_id = new.company_id and account_id = v_account;
    select true, partner_id into v_has, v_partner from core.journal_line_open_item
     where tenant_id = new.tenant_id and company_id = new.company_id and document_id = new.document_id and line_no = new.line_no;
    v_has := coalesce(v_has, false);
    if v_mode = 'NONE' and v_has then
        raise exception 'journal_line_open_item: line % of document % is on an account that is not open-item managed', new.line_no, new.document_id using errcode = '23514';
    end if;
    if v_mode <> 'NONE' and not v_has then
        raise exception 'journal_line_open_item: line % of document % is on an open-item account and has no open item row', new.line_no, new.document_id using errcode = '23514';
    end if;
    if v_mode = 'CONTROL' and v_partner is null then
        raise exception 'journal_line_open_item: line % of document % is on a control account and has no partner', new.line_no, new.document_id using errcode = '23514';
    end if;
    if v_mode = 'GL_OPEN_ITEM' and v_partner is not null then
        raise exception 'journal_line_open_item: line % of document % is on a GL open-item account, which takes no partner', new.line_no, new.document_id using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists journal_line_open_item_rows on core.journal_line;
create constraint trigger journal_line_open_item_rows after insert on core.journal_line
    deferrable initially deferred for each row execute function core.check_open_item_rows();
drop trigger if exists journal_line_open_item_rows_oi on core.journal_line_open_item;
create constraint trigger journal_line_open_item_rows_oi after insert on core.journal_line_open_item
    deferrable initially deferred for each row execute function core.check_open_item_rows();

insert into platform.schema_migration (version, description)
values ('0014', 'journal_line_open_item for GL_OPEN_ITEM accounts, with its guards')
on conflict (version) do nothing;

-- ==================== 0015_clearing.sql ====================
-- 0015 clearing (03): the clearing record, its items, the clearing chain, the clearing command role and the rule that the
-- S columns of an open item are a cache of the clearing items (03, 4.3). No command writes these tables yet: clearings:post
-- (03, 5) and clearings:reset come next. The hash is computed by the application (ADR-211, 03, 6.1), SQL checks the links.

-- ---------------------------------------------------------------------------------------------------------
-- The clearing command role (02, 10: "the clearing command role"). It is not a member of cmd_post: a restrictive policy
-- of 0006 limits cmd_post to the LEDGER head, and membership would make both policies apply. It gets the grants it needs
-- itself: its own chain, a CLEARING difference document with its number and its LEDGER head, and the S columns of open items.
-- ---------------------------------------------------------------------------------------------------------
do $$ begin
    if not exists (select 1 from pg_roles where rolname = 'cmd_clearing') then
        create role cmd_clearing nologin;
    end if;
end $$;
grant cmd_clearing to core_app;
do $$ begin
    if exists (select 1 from pg_roles where rolname = 'postgres') then
        grant cmd_clearing to postgres;
    end if;
end $$;

grant usage on schema platform, core to cmd_clearing;

-- ---------------------------------------------------------------------------------------------------------
-- clearing (03, 4.1)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.clearing (
    tenant_id            uuid not null,
    company_id           uuid not null,
    clearing_id          uuid not null default gen_random_uuid(),
    chain_seq            bigint not null check (chain_seq >= 1),
    clearing_type        core.code not null check (clearing_type in ('CLEAR', 'RESET')),
    clearing_date        date not null,
    fiscal_year          int not null,
    fiscal_period        int not null,
    cleared_at           timestamptz not null,
    account_id           uuid not null,
    partner_id           uuid,                 -- no FK until business_partner exists. Null only for GL_OPEN_ITEM accounts
    document_id          uuid,                 -- the difference document, if one was posted
    reset_of_clearing_id uuid,
    clearing_method      core.code not null check (clearing_method in ('MANUAL', 'AUTO_MATCH', 'PAYMENT_ALLOCATION', 'REVERSAL')),
    matching_ref         varchar(100),
    source_system        core.code not null,
    idempotency_key      varchar(100) not null,
    command_name         core.code not null,
    cleared_by           varchar(100) not null,
    correlation_id       varchar(100) not null,
    note                 varchar(200),         -- L2. Changes will be logged with entity type CLEARING (02, 8). Not changeable yet
    prev_hash            core.hash32 not null,
    row_hash             core.hash32 not null,
    hash_version         smallint not null check (hash_version in (1, 2)),
    primary key (tenant_id, company_id, clearing_id),
    unique (tenant_id, company_id, chain_seq),
    unique (tenant_id, idempotency_key),
    unique (tenant_id, company_id, clearing_id, clearing_date),    -- the target of the date copy of clearing_item
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, company_id, account_id) references core.gl_account (tenant_id, company_id, account_id),
    foreign key (tenant_id, company_id, document_id) references core.journal_document (tenant_id, company_id, document_id),
    foreign key (tenant_id, company_id, reset_of_clearing_id) references core.clearing (tenant_id, company_id, clearing_id),
    foreign key (tenant_id, company_id, fiscal_year, fiscal_period) references core.fiscal_period (tenant_id, company_id, fiscal_year, period_no),
    check ((reset_of_clearing_id is not null) = (clearing_type = 'RESET')),
    check (reset_of_clearing_id is distinct from clearing_id)
);
create unique index if not exists clearing_document on core.clearing (tenant_id, company_id, document_id) where document_id is not null;
create unique index if not exists clearing_reset_of on core.clearing (tenant_id, company_id, reset_of_clearing_id) where reset_of_clearing_id is not null;
create index if not exists clearing_account_partner on core.clearing (tenant_id, company_id, account_id, partner_id);

-- ---------------------------------------------------------------------------------------------------------
-- clearing_item (03, 4.2)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.clearing_item (
    tenant_id             uuid not null,
    company_id            uuid not null,
    clearing_id           uuid not null,
    item_no               int not null check (item_no >= 1),
    clearing_date         date not null,
    open_item_document_id uuid not null,
    open_item_line_no     int not null,
    currency_tc           char(3) not null references platform.ref_currency (currency_code),
    cleared_amount_tc     core.amt not null,
    cleared_amount_lc     core.amt not null,
    cleared_amount_gc     core.amt not null,
    cleared_amount_rc     core.amt,
    primary key (tenant_id, company_id, clearing_id, item_no),
    unique (tenant_id, company_id, clearing_id, open_item_document_id, open_item_line_no),
    foreign key (tenant_id, company_id, clearing_id, clearing_date) references core.clearing (tenant_id, company_id, clearing_id, clearing_date),
    foreign key (tenant_id, company_id, open_item_document_id, open_item_line_no)
        references core.journal_line_open_item (tenant_id, company_id, document_id, line_no)
);
create index if not exists clearing_item_open_item on core.clearing_item
    (tenant_id, company_id, open_item_document_id, open_item_line_no, clearing_date);

-- The open item points at the clearing that touched it last (S column of 0014).
do $$ begin
    if not exists (select 1 from pg_constraint where conname = 'journal_line_open_item_last_clearing_fk') then
        alter table core.journal_line_open_item add constraint journal_line_open_item_last_clearing_fk
            foreign key (tenant_id, company_id, last_clearing_id) references core.clearing (tenant_id, company_id, clearing_id);
    end if;
end $$;

-- ---------------------------------------------------------------------------------------------------------
-- Security: forced RLS, read for every command role, append-only, insert for the clearing role only.
-- ---------------------------------------------------------------------------------------------------------
do $$
declare t text;
begin
    foreach t in array array['clearing', 'clearing_item'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing', t);
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update or delete on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_change()', t || '_no_truncate', t);
    end loop;
end $$;
grant insert on core.clearing, core.clearing_item to cmd_clearing;

-- What the clearing role needs besides its own tables. A difference document (type CLEARING) is a journal document, so the role
-- inserts documents, lines and open item rows, takes a number, moves the LEDGER head and, for a reset, marks the mirrored
-- document as reversed. It locks the period rows in share mode (A1) and writes the command log and the outbox.
grant select on all tables in schema core to cmd_clearing;
grant select on all tables in schema platform to cmd_clearing;
grant insert on core.journal_document, core.journal_line, core.journal_line_open_item, core.command_log, core.command_log_result,
      core.outbox_event, core.chain_head to cmd_clearing;
grant update (status, reversed_by_document_id) on core.journal_document to cmd_clearing;
grant update (last_number, updated_at) on core.number_range_counter to cmd_clearing;
grant update (last_seq, last_hash, hash_version, updated_at) on core.chain_head to cmd_clearing;
grant update (last_position) on core.outbox_head to cmd_clearing;
grant update (last_event_id) on core.fiscal_period, core.fiscal_year to cmd_clearing;
-- The S columns of an open item (02, 5A, 10). Only the clearing role changes them.
grant update (clearing_status, cleared_amount_tc, cleared_amount_lc, cleared_amount_gc, cleared_amount_rc, last_clearing_id)
      on core.journal_line_open_item to cmd_clearing;

-- A command role moves only its own chain (02, 9.2). The clearing role moves CLEARING, and LEDGER for its difference documents.
drop policy if exists chain_head_clearing on core.chain_head;
create policy chain_head_clearing on core.chain_head as restrictive for update to cmd_clearing
    using (chain_type in ('LEDGER', 'CLEARING')) with check (chain_type in ('LEDGER', 'CLEARING'));

-- ---------------------------------------------------------------------------------------------------------
-- The S columns of an open item (03, 4.3). The guard of 0014 rejected every change. Now the clearing role may change them, and
-- the check at commit below makes sure that they are what the clearing items say. A change of an L1 column is still rejected.
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.guard_journal_line_open_item() returns trigger language plpgsql as $$
declare
    v_year int; v_period int;
    f text;
    l2 constant text[] := array['baseline_date', 'payment_terms_id', 'due_date', 'discount_due_date', 'discount_amount_tc',
                                'payment_block', 'dunning_block', 'payment_reference', 'bank_account_id'];
    s  constant text[] := array['clearing_status', 'cleared_amount_tc', 'cleared_amount_lc', 'cleared_amount_gc', 'cleared_amount_rc', 'last_clearing_id'];
begin
    if (to_jsonb(new) - l2 - s) is distinct from (to_jsonb(old) - l2 - s) then
        raise exception 'journal_line_open_item: an L1 column cannot change' using errcode = '23000';
    end if;
    if (to_jsonb(new) - l2) is distinct from (to_jsonb(old) - l2) and not pg_has_role(current_user, 'cmd_clearing', 'member') then
        raise exception 'journal_line_open_item: the S columns change only by the clearing role' using errcode = '23000';
    end if;
    select fiscal_year, fiscal_period into v_year, v_period from core.journal_line
     where tenant_id = new.tenant_id and company_id = new.company_id and document_id = new.document_id and line_no = new.line_no;
    foreach f in array l2 loop
        if (to_jsonb(new) ->> f) is distinct from (to_jsonb(old) ->> f) then
            perform core.require_l2_log(new.tenant_id, new.company_id, new.document_id, new.line_no, f,
                                        to_jsonb(old) ->> f, to_jsonb(new) ->> f, v_year, v_period, 'LINE_OPEN_ITEM');
        end if;
    end loop;
    return new;
end $$;

-- The cache of an open item is the sum of its clearing items (ADR-037, 03, 4.3): the cleared amounts, the status and the most
-- recent clearing. The cleared amount stays between 0 and the line amount, in transaction and in local currency, with the sign of
-- the line (never over-cleared, never negative, 4.2). Checked at commit, for the open item that a row of either table names.
create or replace function core.check_open_item_cache() returns trigger language plpgsql as $$
declare
    v_t uuid := new.tenant_id; v_c uuid := new.company_id; v_doc uuid; v_line int;
    l core.journal_line%rowtype; o core.journal_line_open_item%rowtype;
    s_tc numeric; s_lc numeric; s_gc numeric; s_rc numeric; n int; v_last uuid; v_status text;
begin
    if tg_table_name = 'clearing_item' then
        v_doc := new.open_item_document_id; v_line := new.open_item_line_no;
    else
        v_doc := new.document_id; v_line := new.line_no;
    end if;
    select * into o from core.journal_line_open_item where tenant_id = v_t and company_id = v_c and document_id = v_doc and line_no = v_line;
    select * into l from core.journal_line where tenant_id = v_t and company_id = v_c and document_id = v_doc and line_no = v_line;
    select coalesce(sum(cleared_amount_tc), 0), coalesce(sum(cleared_amount_lc), 0), coalesce(sum(cleared_amount_gc), 0),
           sum(cleared_amount_rc), count(*)
      into s_tc, s_lc, s_gc, s_rc, n
      from core.clearing_item
     where tenant_id = v_t and company_id = v_c and open_item_document_id = v_doc and open_item_line_no = v_line;
    select c.clearing_id into v_last from core.clearing c
      join core.clearing_item i on i.tenant_id = c.tenant_id and i.company_id = c.company_id and i.clearing_id = c.clearing_id
     where i.tenant_id = v_t and i.company_id = v_c and i.open_item_document_id = v_doc and i.open_item_line_no = v_line
     order by c.chain_seq desc limit 1;

    if s_tc not between least(0, l.amount_tc) and greatest(0, l.amount_tc)
       or s_lc not between least(0, l.amount_lc) and greatest(0, l.amount_lc) then
        raise exception 'open item % line %: cleared amounts (tc %, lc %) are outside the line amount (tc %, lc %)',
            v_doc, v_line, s_tc, s_lc, l.amount_tc, l.amount_lc using errcode = '23514';
    end if;
    if o.cleared_amount_tc <> s_tc or o.cleared_amount_lc <> s_lc or o.cleared_amount_gc <> s_gc
       or coalesce(o.cleared_amount_rc, 0) <> coalesce(s_rc, 0) then
        raise exception 'open item % line %: the cleared amounts differ from the sum of the clearing items', v_doc, v_line using errcode = '23514';
    end if;
    v_status := case when s_tc = 0 and s_lc = 0 then 'OPEN'
                     when s_tc = l.amount_tc and s_lc = l.amount_lc then 'CLEARED' else 'PARTIAL' end;
    if o.clearing_status <> v_status then
        raise exception 'open item % line %: clearing_status is % but the clearing items give %', v_doc, v_line, o.clearing_status, v_status using errcode = '23514';
    end if;
    if o.last_clearing_id is distinct from v_last then
        raise exception 'open item % line %: last_clearing_id is not the most recent clearing of the item', v_doc, v_line using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists journal_line_open_item_cache on core.journal_line_open_item;
create constraint trigger journal_line_open_item_cache after insert or update on core.journal_line_open_item
    deferrable initially deferred for each row execute function core.check_open_item_cache();
drop trigger if exists clearing_item_cache on core.clearing_item;
create constraint trigger clearing_item_cache after insert on core.clearing_item
    deferrable initially deferred for each row execute function core.check_open_item_cache();

-- ---------------------------------------------------------------------------------------------------------
-- A clearing at commit (03, 4.1, 4.2, 5.3): its items are on its account and partner, in the currency of their document, with a
-- reporting amount where the line has one. They net to zero in local and group currency and in reporting currency, and in transaction
-- currency when they share one. A CLEAR has at least two items (the offset line of a difference document is one of them), a
-- reset at least one. The difference document is of the type that belongs to the clearing type and has the date of the clearing.
-- A reset undoes a CLEAR of the same account and partner (5.4).
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.check_clearing_content() returns trigger language plpgsql as $$
declare
    c core.clearing%rowtype; n int; ccy int; s_tc numeric; s_lc numeric; s_gc numeric; s_rc numeric; bad int; d record; r record; v_type text;
begin
    select * into c from core.clearing where tenant_id = new.tenant_id and company_id = new.company_id and clearing_id = new.clearing_id;
    select count(*), count(distinct currency_tc), sum(cleared_amount_tc), sum(cleared_amount_lc), sum(cleared_amount_gc), sum(cleared_amount_rc)
      into n, ccy, s_tc, s_lc, s_gc, s_rc
      from core.clearing_item where tenant_id = c.tenant_id and company_id = c.company_id and clearing_id = c.clearing_id;
    if n < 1 or (c.clearing_type = 'CLEAR' and n < 2) then
        raise exception 'clearing %: a % has % item(s)', c.clearing_id, c.clearing_type, n using errcode = '23514';
    end if;
    if s_lc <> 0 or s_gc <> 0 or coalesce(s_rc, 0) <> 0 or (ccy = 1 and s_tc <> 0) then
        raise exception 'clearing %: the items do not net to zero (tc %, lc %, gc %, rc %)', c.clearing_id, s_tc, s_lc, s_gc, s_rc using errcode = '23514';
    end if;
    select count(*) into bad
      from core.clearing_item i
      join core.journal_line l on l.tenant_id = i.tenant_id and l.company_id = i.company_id and l.document_id = i.open_item_document_id and l.line_no = i.open_item_line_no
      join core.journal_document d2 on d2.tenant_id = l.tenant_id and d2.company_id = l.company_id and d2.document_id = l.document_id
      join core.journal_line_open_item o on o.tenant_id = l.tenant_id and o.company_id = l.company_id and o.document_id = l.document_id and o.line_no = l.line_no
     where i.tenant_id = c.tenant_id and i.company_id = c.company_id and i.clearing_id = c.clearing_id
       and (l.account_id <> c.account_id
            or o.partner_id is distinct from c.partner_id
            or i.currency_tc <> d2.transaction_currency
            or (i.cleared_amount_rc is null) <> (l.amount_rc is null));
    if bad > 0 then
        raise exception 'clearing %: % item(s) are not on the account and partner of the clearing, or differ in currency or reporting amount from their line', c.clearing_id, bad using errcode = '23514';
    end if;
    if c.document_id is not null then
        select document_type, posting_date into d from core.journal_document
         where tenant_id = c.tenant_id and company_id = c.company_id and document_id = c.document_id;
        v_type := case when c.clearing_type = 'CLEAR' then 'CLEARING' else 'CLEARING_RESET' end;
        if d.document_type <> v_type or d.posting_date <> c.clearing_date then
            raise exception 'clearing %: the difference document must be of type % and dated %', c.clearing_id, v_type, c.clearing_date using errcode = '23514';
        end if;
    end if;
    if c.clearing_type = 'RESET' then
        select clearing_type, account_id, partner_id into r from core.clearing
         where tenant_id = c.tenant_id and company_id = c.company_id and clearing_id = c.reset_of_clearing_id;
        if r.clearing_type <> 'CLEAR' or r.account_id <> c.account_id or r.partner_id is distinct from c.partner_id then
            raise exception 'clearing %: a reset undoes a CLEAR of the same account and partner', c.clearing_id using errcode = '23514';
        end if;
    end if;
    return null;
end $$;
drop trigger if exists clearing_content on core.clearing;
create constraint trigger clearing_content after insert on core.clearing
    deferrable initially deferred for each row execute function core.check_clearing_content();
drop trigger if exists clearing_item_content on core.clearing_item;
create constraint trigger clearing_item_content after insert on core.clearing_item
    deferrable initially deferred for each row execute function core.check_clearing_content();

-- The clearing chain (03, 6, 02, 9.2): the head equals the newest clearing, the clearing links to its predecessor, sequence 1
-- starts at the genesis value (from the same text as the application's library).
create or replace function core.check_clearing_chain() returns trigger language plpgsql as $$
declare h core.chain_head%rowtype; max_seq bigint; max_hash bytea; expected_prev bytea;
begin
    select * into h from core.chain_head
     where tenant_id = new.tenant_id and company_id = new.company_id and chain_type = 'CLEARING' and scope_key = '';
    if not found then
        raise exception 'no CLEARING chain head for company %', new.company_id using errcode = '23514';
    end if;
    select chain_seq, row_hash into max_seq, max_hash from core.clearing
     where tenant_id = new.tenant_id and company_id = new.company_id order by chain_seq desc limit 1;
    if h.last_seq <> max_seq or h.last_hash <> max_hash then
        raise exception 'CLEARING chain head (seq %) does not match the newest clearing (seq %)', h.last_seq, max_seq using errcode = '23514';
    end if;
    if new.chain_seq = 1 then
        expected_prev := sha256(convert_to('genesis|' || new.tenant_id::text || '|' || new.company_id::text || '|CLEARING|', 'UTF8'));
    else
        select row_hash into expected_prev from core.clearing
         where tenant_id = new.tenant_id and company_id = new.company_id and chain_seq = new.chain_seq - 1;
    end if;
    if expected_prev is distinct from new.prev_hash then
        raise exception 'clearing % does not link to its predecessor in the chain', new.clearing_id using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists clearing_chain on core.clearing;
create constraint trigger clearing_chain after insert on core.clearing
    deferrable initially deferred for each row execute function core.check_clearing_chain();

insert into platform.schema_migration (version, description)
values ('0015', 'clearing and clearing_item, the clearing chain and role, and the cache rule of the open item S columns')
on conflict (version) do nothing;

-- ==================== 0016_open_item_status.sql ====================
-- 0016 The status of an open item looks at every currency (03, 4.3, finding F-IMPL-20). 0015 used TC and LC: OPEN at TC 0 and LC 0,
-- CLEARED at the line's TC and LC. The offset line of a difference document that arises only in group or reporting currency has TC 0 and
-- LC 0 and could never be CLEARED. Now OPEN means nothing is cleared in any currency, CLEARED that every currency of the line is
-- cleared, and the cleared group amount stays between 0 and the line amount like TC and LC.

create or replace function core.check_open_item_cache() returns trigger language plpgsql as $$
declare
    v_t uuid := new.tenant_id; v_c uuid := new.company_id; v_doc uuid; v_line int;
    l core.journal_line%rowtype; o core.journal_line_open_item%rowtype;
    s_tc numeric; s_lc numeric; s_gc numeric; s_rc numeric; n int; v_last uuid; v_status text;
begin
    if tg_table_name = 'clearing_item' then
        v_doc := new.open_item_document_id; v_line := new.open_item_line_no;
    else
        v_doc := new.document_id; v_line := new.line_no;
    end if;
    select * into o from core.journal_line_open_item where tenant_id = v_t and company_id = v_c and document_id = v_doc and line_no = v_line;
    select * into l from core.journal_line where tenant_id = v_t and company_id = v_c and document_id = v_doc and line_no = v_line;
    select coalesce(sum(cleared_amount_tc), 0), coalesce(sum(cleared_amount_lc), 0), coalesce(sum(cleared_amount_gc), 0),
           sum(cleared_amount_rc), count(*)
      into s_tc, s_lc, s_gc, s_rc, n
      from core.clearing_item
     where tenant_id = v_t and company_id = v_c and open_item_document_id = v_doc and open_item_line_no = v_line;
    select c.clearing_id into v_last from core.clearing c
      join core.clearing_item i on i.tenant_id = c.tenant_id and i.company_id = c.company_id and i.clearing_id = c.clearing_id
     where i.tenant_id = v_t and i.company_id = v_c and i.open_item_document_id = v_doc and i.open_item_line_no = v_line
     order by c.chain_seq desc limit 1;

    if s_tc not between least(0, l.amount_tc) and greatest(0, l.amount_tc)
       or s_lc not between least(0, l.amount_lc) and greatest(0, l.amount_lc)
       or s_gc not between least(0, l.amount_gc) and greatest(0, l.amount_gc) then
        raise exception 'open item % line %: cleared amounts (tc %, lc %, gc %) are outside the line amount (tc %, lc %, gc %)',
            v_doc, v_line, s_tc, s_lc, s_gc, l.amount_tc, l.amount_lc, l.amount_gc using errcode = '23514';
    end if;
    if o.cleared_amount_tc <> s_tc or o.cleared_amount_lc <> s_lc or o.cleared_amount_gc <> s_gc
       or coalesce(o.cleared_amount_rc, 0) <> coalesce(s_rc, 0) then
        raise exception 'open item % line %: the cleared amounts differ from the sum of the clearing items', v_doc, v_line using errcode = '23514';
    end if;
    -- OPEN when nothing is cleared in any currency, CLEARED when every currency of the line is cleared, else PARTIAL. TC and LC alone
    -- would not do: the offset line of a difference document that arises only in group or reporting currency has TC 0 and LC 0.
    v_status := case when s_tc = 0 and s_lc = 0 and s_gc = 0 and coalesce(s_rc, 0) = 0 then 'OPEN'
                     when s_tc = l.amount_tc and s_lc = l.amount_lc and s_gc = l.amount_gc and coalesce(s_rc, 0) = coalesce(l.amount_rc, 0) then 'CLEARED'
                     else 'PARTIAL' end;
    if o.clearing_status <> v_status then
        raise exception 'open item % line %: clearing_status is % but the clearing items give %', v_doc, v_line, o.clearing_status, v_status using errcode = '23514';
    end if;
    if o.last_clearing_id is distinct from v_last then
        raise exception 'open item % line %: last_clearing_id is not the most recent clearing of the item', v_doc, v_line using errcode = '23514';
    end if;
    return null;
end $$;

insert into platform.schema_migration (version, description)
values ('0016', 'open item status looks at every currency')
on conflict (version) do nothing;

-- ==================== 0017_business_partner.sql ====================
-- 0017 The partner master (07, 9.1 to 9.3) and payment terms (07, 9.6): business_partner, business_partner_pii (anonymisable),
-- partner_company_relation and payment_terms, all pattern M (current state, row_version, every change in master_change_log).
-- Written by the commands of 07, 11.1 (write.master for the partner, write.config for the terms). Not in this migration: partner_tax_registration
-- (waits for tax), the bank accounts (07, 9.5), the anonymisation and the retention columns' writers (12). The foreign keys of the
-- columns that already carry a partner or terms (open items, clearings) are added with the posting of CONTROL accounts.

-- ---------------------------------------------------------------------------------------------------------
-- payment_terms (07, 9.6)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.payment_terms (
    tenant_id        uuid not null references platform.tenant (tenant_id),
    payment_terms_id uuid not null default gen_random_uuid(),
    code             core.code not null,
    description      varchar(100) not null,
    baseline_rule    core.code not null check (baseline_rule in ('DOCUMENT_DATE', 'POSTING_DATE', 'END_OF_MONTH')),
    net_days         smallint not null check (net_days >= 0),
    discount_days    smallint check (discount_days >= 0),
    discount_pct     core.rate check (discount_pct > 0 and discount_pct <= 100),
    active           boolean not null default true,
    row_version      bigint not null default 1,
    created_at       timestamptz not null default now(),
    created_by       varchar(100) not null,
    updated_at       timestamptz not null default now(),
    updated_by       varchar(100) not null,
    primary key (tenant_id, payment_terms_id),
    unique (tenant_id, code),
    check ((discount_days is null) = (discount_pct is null))
);

-- ---------------------------------------------------------------------------------------------------------
-- business_partner (07, 9.1): nothing in this table is personal data
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.business_partner (
    tenant_id                    uuid not null references platform.tenant (tenant_id),
    partner_id                   uuid not null default gen_random_uuid(),
    partner_code                 core.code not null,
    partner_kind                 core.code not null check (partner_kind in ('ORGANISATION', 'PERSON')),   -- IAP
    is_customer                  boolean not null default false,
    is_supplier                  boolean not null default false,
    ic_company_id                uuid,
    tenant_credit_limit          core.amt check (tenant_credit_limit >= 0),
    tenant_credit_limit_currency char(3) references platform.ref_currency (currency_code),
    status                       core.code not null default 'ACTIVE' check (status in ('ACTIVE', 'BLOCKED', 'ANONYMISED')),
    retention_until              date,                                 -- S, written by the retention job (12, 4.2)
    retention_floor              date,                                 -- S, written by retention:extend (12)
    restriction_status           core.code not null default 'NONE' check (restriction_status in ('NONE', 'RESTRICTED')),   -- S, data subject requests (12, 5.3)
    anonymised_at                timestamptz,                          -- S, written by the retention job
    row_version                  bigint not null default 1,
    created_at                   timestamptz not null default now(),
    created_by                   varchar(100) not null,
    updated_at                   timestamptz not null default now(),
    updated_by                   varchar(100) not null,
    primary key (tenant_id, partner_id),
    unique (tenant_id, partner_code),
    foreign key (tenant_id, ic_company_id) references core.company (tenant_id, company_id),
    check (tenant_credit_limit is null or tenant_credit_limit_currency is not null),
    check ((status = 'ANONYMISED') = (anonymised_at is not null))
);

-- ---------------------------------------------------------------------------------------------------------
-- business_partner_pii (07, 9.2): personal data, 1:1 with the partner, anonymised with it
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.business_partner_pii (
    tenant_id                uuid not null,
    partner_id               uuid not null,
    legal_name               varchar(200) not null,
    trade_name               varchar(200),
    address_line_1           varchar(200),
    address_line_2           varchar(200),
    postal_code              varchar(20),
    city                     varchar(100),
    country_code             char(2) not null references platform.ref_country (country_code),
    email                    varchar(200),
    phone                    varchar(50),
    contact_person           varchar(200),
    electronic_address       varchar(100),
    electronic_address_scheme core.code,
    legal_registration_id    varchar(50),
    row_version              bigint not null default 1,
    created_at               timestamptz not null default now(),
    created_by               varchar(100) not null,
    updated_at               timestamptz not null default now(),
    updated_by               varchar(100) not null,
    primary key (tenant_id, partner_id),
    foreign key (tenant_id, partner_id) references core.business_partner (tenant_id, partner_id)
);

-- ---------------------------------------------------------------------------------------------------------
-- partner_company_relation (07, 9.3)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.partner_company_relation (
    tenant_id                uuid not null,
    partner_id               uuid not null,
    company_id               uuid not null,
    is_customer              boolean not null default false,
    is_supplier              boolean not null default false,
    default_payment_terms_id uuid,
    credit_limit             core.amt check (credit_limit >= 0),
    credit_limit_currency    char(3) references platform.ref_currency (currency_code),
    default_currency         char(3) references platform.ref_currency (currency_code),
    payment_block            core.code,
    dunning_block            core.code,
    status                   core.code not null default 'ACTIVE' check (status in ('ACTIVE', 'BLOCKED')),
    row_version              bigint not null default 1,
    created_at               timestamptz not null default now(),
    created_by               varchar(100) not null,
    updated_at               timestamptz not null default now(),
    updated_by               varchar(100) not null,
    primary key (tenant_id, partner_id, company_id),
    foreign key (tenant_id, partner_id) references core.business_partner (tenant_id, partner_id),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, default_payment_terms_id) references core.payment_terms (tenant_id, payment_terms_id),
    check (credit_limit is null or credit_limit_currency is not null)
);
create index if not exists partner_company_relation_company on core.partner_company_relation (tenant_id, company_id);

-- ---------------------------------------------------------------------------------------------------------
-- Security: forced RLS, read for the command roles, write for the configuration role only, never delete.
-- The partner's S columns have no UPDATE grant: the retention job and the data subject commands get theirs with their commands (12).
-- ---------------------------------------------------------------------------------------------------------
do $$
declare t text;
begin
    foreach t in array array['payment_terms', 'business_partner', 'business_partner_pii', 'partner_company_relation'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
end $$;
-- the personal data is read by the roles that need it: the posting roles for the legal snapshot (02, 4) come with the invoice types
grant select on core.payment_terms, core.business_partner, core.partner_company_relation
      to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention;
grant select on core.business_partner_pii to cmd_read, cmd_config, cmd_retention;
grant insert on core.payment_terms, core.business_partner, core.business_partner_pii, core.partner_company_relation to cmd_config;
grant update (code, description, baseline_rule, net_days, discount_days, discount_pct, active, row_version, updated_at, updated_by)
      on core.payment_terms to cmd_config;
grant update (partner_code, partner_kind, is_customer, is_supplier, ic_company_id, tenant_credit_limit, tenant_credit_limit_currency, status,
              row_version, updated_at, updated_by) on core.business_partner to cmd_config;
grant update (legal_name, trade_name, address_line_1, address_line_2, postal_code, city, country_code, email, phone, contact_person,
              electronic_address, electronic_address_scheme, legal_registration_id, row_version, updated_at, updated_by)
      on core.business_partner_pii to cmd_config;
grant update (is_customer, is_supplier, default_payment_terms_id, credit_limit, credit_limit_currency, default_currency, payment_block,
              dunning_block, status, row_version, updated_at, updated_by) on core.partner_company_relation to cmd_config;

-- ---------------------------------------------------------------------------------------------------------
-- Guards (07, 2.3, 9.1): the kind of a partner is IAP, an anonymised partner changes no more, and only the retention job anonymises
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.guard_business_partner() returns trigger language plpgsql as $$
begin
    if old.status = 'ANONYMISED' and not pg_has_role(current_user, 'cmd_retention', 'member') then
        raise exception 'MASTER.PARTNER_ANONYMISED: an anonymised partner cannot change' using errcode = '23000';
    end if;
    if new.status = 'ANONYMISED' and old.status <> 'ANONYMISED' and not pg_has_role(current_user, 'cmd_retention', 'member') then
        raise exception 'business_partner: only the retention job anonymises a partner' using errcode = '23000';
    end if;
    if new.partner_kind <> old.partner_kind and exists (
        select 1 from core.journal_line_open_item o where o.tenant_id = old.tenant_id and o.partner_id = old.partner_id) then
        raise exception 'CONFIG.IMMUTABLE_AFTER_POSTING: partner_kind of a partner that open items refer to cannot change' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists business_partner_guard on core.business_partner;
create trigger business_partner_guard before update on core.business_partner
    for each row execute function core.guard_business_partner();

create or replace function core.guard_partner_dependents() returns trigger language plpgsql as $$
begin
    if exists (select 1 from core.business_partner p where p.tenant_id = new.tenant_id and p.partner_id = new.partner_id and p.status = 'ANONYMISED')
       and not pg_has_role(current_user, 'cmd_retention', 'member') then
        raise exception 'MASTER.PARTNER_ANONYMISED: the data of an anonymised partner cannot change' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists business_partner_pii_guard on core.business_partner_pii;
create trigger business_partner_pii_guard before update on core.business_partner_pii
    for each row execute function core.guard_partner_dependents();
drop trigger if exists partner_company_relation_guard on core.partner_company_relation;
create trigger partner_company_relation_guard before update on core.partner_company_relation
    for each row execute function core.guard_partner_dependents();

insert into platform.schema_migration (version, description)
values ('0017', 'business_partner, business_partner_pii, partner_company_relation and payment_terms')
on conflict (version) do nothing;

-- ==================== 0018_open_item_partner.sql ====================
-- 0018 Partners on open items (02, 5A, 07, 9). The partner and the payment terms of an open item, and the partner of a clearing, now refer to
-- their tables. A CONTROL line needs a partner (0014) and now also a due date, at posting and for good: the due date of such an open item cannot
-- be cleared by a change (06, 5.4). Whether a partner may be posted to (status, relation, restriction) is a rule of the command, not of a key.

do $$ begin
    if not exists (select 1 from pg_constraint where conname = 'journal_line_open_item_partner_fk') then
        alter table core.journal_line_open_item add constraint journal_line_open_item_partner_fk
            foreign key (tenant_id, partner_id) references core.business_partner (tenant_id, partner_id);
    end if;
    if not exists (select 1 from pg_constraint where conname = 'journal_line_open_item_terms_fk') then
        alter table core.journal_line_open_item add constraint journal_line_open_item_terms_fk
            foreign key (tenant_id, payment_terms_id) references core.payment_terms (tenant_id, payment_terms_id);
    end if;
    if not exists (select 1 from pg_constraint where conname = 'clearing_partner_fk') then
        alter table core.clearing add constraint clearing_partner_fk
            foreign key (tenant_id, partner_id) references core.business_partner (tenant_id, partner_id);
    end if;
end $$;

create or replace function core.guard_journal_line_open_item() returns trigger language plpgsql as $$
declare
    v_year int; v_period int;
    f text;
    l2 constant text[] := array['baseline_date', 'payment_terms_id', 'due_date', 'discount_due_date', 'discount_amount_tc',
                                'payment_block', 'dunning_block', 'payment_reference', 'bank_account_id'];
    s  constant text[] := array['clearing_status', 'cleared_amount_tc', 'cleared_amount_lc', 'cleared_amount_gc', 'cleared_amount_rc', 'last_clearing_id'];
begin
    if (to_jsonb(new) - l2 - s) is distinct from (to_jsonb(old) - l2 - s) then
        raise exception 'journal_line_open_item: an L1 column cannot change' using errcode = '23000';
    end if;
    if (to_jsonb(new) - l2) is distinct from (to_jsonb(old) - l2) and not pg_has_role(current_user, 'cmd_clearing', 'member') then
        raise exception 'journal_line_open_item: the S columns change only by the clearing role' using errcode = '23000';
    end if;
    -- the due date of an open item on a control account stays mandatory (02, 5A, 06, 5.4)
    if new.due_date is null and old.due_date is not null and exists (
        select 1 from core.journal_line l join core.gl_account a on a.tenant_id = l.tenant_id and a.company_id = l.company_id and a.account_id = l.account_id
         where l.tenant_id = new.tenant_id and l.company_id = new.company_id and l.document_id = new.document_id and l.line_no = new.line_no
           and a.open_item_mode = 'CONTROL') then
        raise exception 'ACCOUNT_RULE.DUE_DATE_REQUIRED: the due date of an open item on a control account cannot be cleared' using errcode = '23000';
    end if;
    select fiscal_year, fiscal_period into v_year, v_period from core.journal_line
     where tenant_id = new.tenant_id and company_id = new.company_id and document_id = new.document_id and line_no = new.line_no;
    foreach f in array l2 loop
        if (to_jsonb(new) ->> f) is distinct from (to_jsonb(old) ->> f) then
            perform core.require_l2_log(new.tenant_id, new.company_id, new.document_id, new.line_no, f,
                                        to_jsonb(old) ->> f, to_jsonb(new) ->> f, v_year, v_period, 'LINE_OPEN_ITEM');
        end if;
    end loop;
    return new;
end $$;

create or replace function core.check_open_item_rows() returns trigger language plpgsql as $$
declare
    v_type text; v_account uuid; v_mode text; v_partner uuid; v_due date; v_has boolean;
begin
    select line_type, account_id into v_type, v_account from core.journal_line
     where tenant_id = new.tenant_id and company_id = new.company_id and document_id = new.document_id and line_no = new.line_no;
    if v_type in ('REVAL_ADJUSTMENT', 'CLOSING', 'HISTORY_PL', 'OPENING') then
        return null;
    end if;
    select open_item_mode into v_mode from core.gl_account
     where tenant_id = new.tenant_id and company_id = new.company_id and account_id = v_account;
    select true, partner_id, due_date into v_has, v_partner, v_due from core.journal_line_open_item
     where tenant_id = new.tenant_id and company_id = new.company_id and document_id = new.document_id and line_no = new.line_no;
    v_has := coalesce(v_has, false);
    if v_mode = 'NONE' and v_has then
        raise exception 'journal_line_open_item: line % of document % is on an account that is not open-item managed', new.line_no, new.document_id using errcode = '23514';
    end if;
    if v_mode <> 'NONE' and not v_has then
        raise exception 'journal_line_open_item: line % of document % is on an open-item account and has no open item row', new.line_no, new.document_id using errcode = '23514';
    end if;
    if v_mode = 'CONTROL' and v_partner is null then
        raise exception 'journal_line_open_item: line % of document % is on a control account and has no partner', new.line_no, new.document_id using errcode = '23514';
    end if;
    if v_mode = 'CONTROL' and v_due is null then
        raise exception 'journal_line_open_item: line % of document % is on a control account and has no due date', new.line_no, new.document_id using errcode = '23514';
    end if;
    if v_mode = 'GL_OPEN_ITEM' and v_partner is not null then
        raise exception 'journal_line_open_item: line % of document % is on a GL open-item account, which takes no partner', new.line_no, new.document_id using errcode = '23514';
    end if;
    return null;
end $$;

insert into platform.schema_migration (version, description)
values ('0018', 'partner and payment terms of an open item refer to their tables, the due date of a control account item stays')
on conflict (version) do nothing;

-- ==================== 0019_retention_rule.sql ====================
-- 0019 retention_rule (12, 4.1): how long a record class is kept, per company and country, versioned. A rule change affects only records created
-- afterwards (12, Q13), so the table is insert-only (pattern V). The records that store a date take it from here at creation: the legal snapshot of
-- a document comes with the next step. Written by retention-rules:create-version (permission retention.manage), read by the posting commands.

create table if not exists core.retention_rule (
    tenant_id       uuid not null,
    company_id      uuid not null,
    rule_id         uuid not null,
    effective_from  timestamptz not null,
    record_class    core.code not null check (record_class in (
        'LEDGER', 'VAT_RETURN', 'STOCK', 'ORDER', 'FULFILMENT', 'INVOICE_ISSUE', 'LEGAL_SNAPSHOT', 'ADDRESS_SNAPSHOT', 'AUDIT_LOG', 'READ_LOG')),
    country_code    char(2) not null references platform.ref_country (country_code),
    retention_years smallint not null check (retention_years between 1 and 100),
    start_event     core.code not null check (start_event in (
        'FISCAL_YEAR_END', 'RECORD_DATE', 'CALENDAR_YEAR_END_OF_RECORD', 'CALENDAR_YEAR_END_OF_FISCAL_YEAR')),
    legal_basis     varchar(200),
    created_at      timestamptz not null default now(),
    created_by      varchar(100) not null,
    primary key (tenant_id, company_id, rule_id, effective_from),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    -- one version of a rule at a time: a rule is a (company, class, country)
    unique (tenant_id, company_id, record_class, country_code, effective_from)
);
create index if not exists retention_rule_class on core.retention_rule (tenant_id, company_id, record_class, effective_from);

-- All versions of a rule_id are versions of the same rule: the class and the country never change (12, 4.1)
create or replace function core.guard_retention_rule() returns trigger language plpgsql as $$
begin
    if exists (select 1 from core.retention_rule r
                where r.tenant_id = new.tenant_id and r.company_id = new.company_id and r.rule_id = new.rule_id
                  and (r.record_class <> new.record_class or r.country_code <> new.country_code)) then
        raise exception 'retention_rule: the class and the country of a rule do not change between its versions' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists retention_rule_guard on core.retention_rule;
create trigger retention_rule_guard before insert on core.retention_rule
    for each row execute function core.guard_retention_rule();

alter table core.retention_rule enable row level security;
alter table core.retention_rule force row level security;
do $$ begin
    if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = 'retention_rule' and policyname = 'tenant_isolation') then
        create policy tenant_isolation on core.retention_rule using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id());
    end if;
end $$;
revoke all on core.retention_rule from public;
grant select on core.retention_rule to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention;
grant insert on core.retention_rule to cmd_config;
drop trigger if exists retention_rule_append_only on core.retention_rule;
create trigger retention_rule_append_only before update or delete on core.retention_rule
    for each row execute function core.reject_change();
drop trigger if exists retention_rule_no_truncate on core.retention_rule;
create trigger retention_rule_no_truncate before truncate on core.retention_rule
    for each statement execute function core.reject_change();

insert into platform.schema_migration (version, description)
values ('0019', 'retention_rule, versioned and insert-only')
on conflict (version) do nothing;

-- ==================== 0020_document_legal_snapshot.sql ====================
-- 0020 document_legal_snapshot (02, 4): the legal name, address and retention date of a document, 1:1 with journal_document and outside the hash
-- (P8, ADR-008). Every document has one, whoever writes it (posting, reversal, clearing difference document, reset mirror): the deferred trigger
-- below is the backstop. The personal columns stay empty until the header partner exists (step 3): the snapshot of a document without a partner
-- carries only its retention date. retention_until comes from the retention rules at creation (12, 4.1, consistency rule). The table is insert-only
-- here: the retention job (overwrite of the L1* columns, anonymised_at) and retention:extend (retention_until) come with their own commands.

create table if not exists core.document_legal_snapshot (
    tenant_id                 uuid not null,
    company_id                uuid not null,
    document_id               uuid not null,
    partner_id                uuid,
    legal_name                varchar(200),
    address_line_1            varchar(200),
    address_line_2            varchar(200),
    postal_code               varchar(20),
    city                      varchar(100),
    country_code              char(2) references platform.ref_country (country_code),
    partner_vat_id            varchar(30),
    electronic_address        varchar(100),
    electronic_address_scheme core.code,
    legal_registration_id     varchar(50),
    anonymised_at             timestamptz,
    retention_until           date not null,
    primary key (tenant_id, company_id, document_id),
    foreign key (tenant_id, company_id, document_id) references core.journal_document (tenant_id, company_id, document_id),
    foreign key (tenant_id, partner_id) references core.business_partner (tenant_id, partner_id)
);

alter table core.document_legal_snapshot enable row level security;
alter table core.document_legal_snapshot force row level security;
do $$ begin
    if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = 'document_legal_snapshot' and policyname = 'tenant_isolation') then
        create policy tenant_isolation on core.document_legal_snapshot
            using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id());
    end if;
end $$;
revoke all on core.document_legal_snapshot from public;
grant select on core.document_legal_snapshot to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention;
grant insert on core.document_legal_snapshot to cmd_post, cmd_clearing;
drop trigger if exists document_legal_snapshot_append_only on core.document_legal_snapshot;
create trigger document_legal_snapshot_append_only before update or delete on core.document_legal_snapshot
    for each row execute function core.reject_change();
drop trigger if exists document_legal_snapshot_no_truncate on core.document_legal_snapshot;
create trigger document_legal_snapshot_no_truncate before truncate on core.document_legal_snapshot
    for each statement execute function core.reject_change();

-- Backstop: a document without a snapshot cannot be committed (02, 4: 1:1)
create or replace function core.check_document_has_snapshot() returns trigger language plpgsql as $$
begin
    if not exists (select 1 from core.document_legal_snapshot where tenant_id = new.tenant_id and company_id = new.company_id
                   and document_id = new.document_id) then
        raise exception 'document % has no legal snapshot', new.document_id using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists journal_document_has_snapshot on core.journal_document;
create constraint trigger journal_document_has_snapshot after insert on core.journal_document
    deferrable initially deferred for each row execute function core.check_document_has_snapshot();

insert into platform.schema_migration (version, description)
values ('0020', 'document_legal_snapshot, one per document')
on conflict (version) do nothing;

-- ==================== 0021_posting_reads_partner.sql ====================
-- 0021 The posting role reads the partner for the legal snapshot of a document (02, 4, 06, 5.2): the name, address, country, electronic address and
-- registration id of business_partner_pii. Column grants: the contact data (email, phone, contact person) stays out of reach of the posting role.

-- 0006 and 0015 grant select on all tables of the schema to these roles. They did not reach this table on a fresh database (it came later in 0017),
-- but they do when the schema file is applied again over an existing database, and a table grant would make the column grant below meaningless.
-- Found on Supabase (F-IMPL-32): the posting role could read the contact data.
revoke all on core.business_partner_pii from cmd_period, cmd_post, cmd_clearing;

grant select (tenant_id, partner_id, legal_name, address_line_1, address_line_2, postal_code, city, country_code,
              electronic_address, electronic_address_scheme, legal_registration_id)
    on core.business_partner_pii to cmd_post;

insert into platform.schema_migration (version, description)
values ('0021', 'the posting role reads the partner for the legal snapshot')
on conflict (version) do nothing;

-- ==================== 0022_dimensions.sql ====================
-- 0022 Dimensions (02, 5.3 and 6, 07, 6.2 and 6.5, ADR-010, ADR-034, ADR-067): dimension_type and dimension_value (pattern M),
-- account_dimension_rule (M), journal_line_dimension (the free dimensions of a line), the keys of the four typed columns of journal_line,
-- and the opening of the L2 columns cost_center_id, project_id, profit_center_id, business_unit_id and journal_line_dimension.dimension_value_id
-- (a change needs a change_log row of the same transaction, as for line_text in 0013).
-- The four standard types exist in every tenant: a trigger on platform.tenant creates them, and this script creates them for the tenants that exist.
-- What is validated where: the command checks the rules of the account, the validity of a value at the posting date and its state (06, 5.2 P2 and P4).
-- The database checks what never depends on a date: the type of a value against the column or the type it is used for, the company restriction,
-- the hierarchy, and who may change what.

-- ---------------------------------------------------------------------------------------------------------
-- dimension_type (07, 6.5)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.dimension_type (
    tenant_id         uuid not null references platform.tenant (tenant_id),
    dimension_type_id uuid not null default gen_random_uuid(),
    type_code         core.code not null,
    name              varchar(100) not null,
    kind              core.code not null check (kind in ('STANDARD', 'FREE')),                                                 -- IAP
    standard_role     core.code check (standard_role in ('COST_CENTER', 'PROJECT', 'PROFIT_CENTER', 'BUSINESS_UNIT')),         -- IAP
    active            boolean not null default true,
    row_version       bigint not null default 1,
    created_at        timestamptz not null default now(),
    created_by        varchar(100) not null,
    updated_at        timestamptz not null default now(),
    updated_by        varchar(100) not null,
    primary key (tenant_id, dimension_type_id),
    unique (tenant_id, type_code),
    check ((kind = 'STANDARD') = (standard_role is not null)),
    check (kind = 'FREE' or active)                                                                                        -- a standard type is never deactivated
);
create unique index if not exists dimension_type_standard_role on core.dimension_type (tenant_id, standard_role) where standard_role is not null;

-- ---------------------------------------------------------------------------------------------------------
-- dimension_value (07, 6.5): tenant-wide with an optional company restriction (ADR-067)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.dimension_value (
    tenant_id          uuid not null references platform.tenant (tenant_id),
    dimension_value_id uuid not null default gen_random_uuid(),
    dimension_type_id  uuid not null,                                                                                      -- IAP
    company_id         uuid,                                                                                               -- null = all companies of the tenant, IAP once referenced
    value_code         core.code not null,
    name               varchar(100) not null,
    parent_value_id    uuid,
    valid_from         date not null,
    valid_to           date,
    active             boolean not null default true,
    row_version        bigint not null default 1,
    created_at         timestamptz not null default now(),
    created_by         varchar(100) not null,
    updated_at         timestamptz not null default now(),
    updated_by         varchar(100) not null,
    primary key (tenant_id, dimension_value_id),
    unique (tenant_id, dimension_type_id, value_code),
    unique (tenant_id, dimension_value_id, dimension_type_id),
    foreign key (tenant_id, dimension_type_id) references core.dimension_type (tenant_id, dimension_type_id),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, parent_value_id, dimension_type_id) references core.dimension_value (tenant_id, dimension_value_id, dimension_type_id),
    check (valid_to is null or valid_to >= valid_from),
    check (parent_value_id is null or parent_value_id <> dimension_value_id)
);
create index if not exists dimension_value_type on core.dimension_value (tenant_id, dimension_type_id);

-- ---------------------------------------------------------------------------------------------------------
-- account_dimension_rule (07, 6.2): absence of a row means OPTIONAL. The rule in force at command time counts (Q8), no versions.
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.account_dimension_rule (
    tenant_id         uuid not null,
    company_id        uuid not null,
    account_id        uuid not null,
    dimension_type_id uuid not null,
    rule              core.code not null check (rule in ('MANDATORY', 'OPTIONAL', 'FORBIDDEN')),
    row_version       bigint not null default 1,
    created_at        timestamptz not null default now(),
    created_by        varchar(100) not null,
    updated_at        timestamptz not null default now(),
    updated_by        varchar(100) not null,
    primary key (tenant_id, company_id, account_id, dimension_type_id),
    foreign key (tenant_id, company_id, account_id) references core.gl_account (tenant_id, company_id, account_id),
    foreign key (tenant_id, dimension_type_id) references core.dimension_type (tenant_id, dimension_type_id)
);

-- ---------------------------------------------------------------------------------------------------------
-- journal_line_dimension (02, 6): the free dimensions of a line. The row is never deleted, clearing a value sets it to null (Q6).
-- The foreign key to (value, type) makes the value belong to the type of the row.
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.journal_line_dimension (
    tenant_id          uuid not null,
    company_id         uuid not null,
    document_id        uuid not null,
    line_no            int not null,
    dimension_type_id  uuid not null,                                                                                      -- L1
    dimension_value_id uuid,                                                                                               -- L2
    primary key (tenant_id, company_id, document_id, line_no, dimension_type_id),
    foreign key (tenant_id, company_id, document_id, line_no) references core.journal_line (tenant_id, company_id, document_id, line_no),
    foreign key (tenant_id, dimension_type_id) references core.dimension_type (tenant_id, dimension_type_id),
    foreign key (tenant_id, dimension_value_id, dimension_type_id) references core.dimension_value (tenant_id, dimension_value_id, dimension_type_id)
);
create index if not exists journal_line_dimension_value on core.journal_line_dimension (tenant_id, dimension_value_id);

-- the four typed columns of journal_line (0005) get their keys
do $$
declare c text;
begin
    foreach c in array array['cost_center_id', 'project_id', 'profit_center_id', 'business_unit_id'] loop
        if not exists (select 1 from pg_constraint where conname = 'journal_line_' || c || '_fkey') then
            execute format('alter table core.journal_line add constraint %I foreign key (tenant_id, %I) references core.dimension_value (tenant_id, dimension_value_id)',
                           'journal_line_' || c || '_fkey', c);
        end if;
    end loop;
end $$;
create index if not exists journal_line_cost_center on core.journal_line (tenant_id, cost_center_id) where cost_center_id is not null;
create index if not exists journal_line_project on core.journal_line (tenant_id, project_id) where project_id is not null;
create index if not exists journal_line_profit_center on core.journal_line (tenant_id, profit_center_id) where profit_center_id is not null;
create index if not exists journal_line_business_unit on core.journal_line (tenant_id, business_unit_id) where business_unit_id is not null;

-- ---------------------------------------------------------------------------------------------------------
-- Security: forced RLS, read for the command roles, write for the configuration role (the commands of 07, 11.1) and the posting roles
-- (journal_line_dimension), never delete.
-- ---------------------------------------------------------------------------------------------------------
do $$
declare t text;
begin
    foreach t in array array['dimension_type', 'dimension_value', 'account_dimension_rule', 'journal_line_dimension'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
end $$;
grant select on core.dimension_type, core.dimension_value, core.account_dimension_rule, core.journal_line_dimension
      to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention;
grant insert on core.dimension_type, core.dimension_value, core.account_dimension_rule to cmd_config;
grant update (type_code, name, active, row_version, updated_at, updated_by) on core.dimension_type to cmd_config;
grant update (company_id, value_code, name, parent_value_id, valid_from, valid_to, active, row_version, updated_at, updated_by)
      on core.dimension_value to cmd_config;
grant update (rule, row_version, updated_at, updated_by) on core.account_dimension_rule to cmd_config;
grant insert on core.journal_line_dimension to cmd_post, cmd_clearing;
grant update (dimension_value_id) on core.journal_line_dimension to cmd_post;
grant update (cost_center_id, project_id, profit_center_id, business_unit_id) on core.journal_line to cmd_post;

-- ---------------------------------------------------------------------------------------------------------
-- The four standard types of every tenant (ADR-010): created with the tenant, and now for the tenants that exist
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.seed_standard_dimension_types() returns trigger language plpgsql security definer
set search_path = pg_catalog, core as $$
begin
    insert into core.dimension_type (tenant_id, type_code, name, kind, standard_role, created_by, updated_by)
    select new.tenant_id, v.code, v.name, 'STANDARD', v.code, 'system', 'system'
      from (values ('COST_CENTER', 'Cost center'), ('PROJECT', 'Project'), ('PROFIT_CENTER', 'Profit center'), ('BUSINESS_UNIT', 'Business unit')) v (code, name)
    on conflict (tenant_id, type_code) do nothing;
    return new;
end $$;
drop trigger if exists tenant_standard_dimension_types on platform.tenant;
create trigger tenant_standard_dimension_types after insert on platform.tenant
    for each row execute function core.seed_standard_dimension_types();

insert into core.dimension_type (tenant_id, type_code, name, kind, standard_role, created_by, updated_by)
select t.tenant_id, v.code, v.name, 'STANDARD', v.code, 'system', 'system'
  from platform.tenant t
 cross join (values ('COST_CENTER', 'Cost center'), ('PROJECT', 'Project'), ('PROFIT_CENTER', 'Profit center'), ('BUSINESS_UNIT', 'Business unit')) v (code, name)
on conflict (tenant_id, type_code) do nothing;

-- ---------------------------------------------------------------------------------------------------------
-- Guards of the master tables (07, 2.3, 6.5)
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.guard_dimension_type() returns trigger language plpgsql as $$
begin
    if new.kind <> old.kind or new.standard_role is distinct from old.standard_role then
        raise exception 'CONFIG.IMMUTABLE_AFTER_POSTING: the kind and the standard role of a dimension type never change' using errcode = '23000';
    end if;
    if old.kind = 'STANDARD' and new.type_code <> old.type_code then
        raise exception 'CONFIG.IMMUTABLE_AFTER_POSTING: the code of a standard dimension type never changes' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists dimension_type_guard on core.dimension_type;
create trigger dimension_type_guard before update on core.dimension_type
    for each row execute function core.guard_dimension_type();

create or replace function core.dimension_value_referenced(p_tenant uuid, p_value uuid) returns boolean language sql stable as $$
    select exists (select 1 from core.journal_line l
                    where l.tenant_id = p_tenant and p_value in (l.cost_center_id, l.project_id, l.profit_center_id, l.business_unit_id))
        or exists (select 1 from core.journal_line_dimension d where d.tenant_id = p_tenant and d.dimension_value_id = p_value)
$$;

create or replace function core.guard_dimension_value() returns trigger language plpgsql as $$
declare
    v_up uuid;
    v_depth int := 0;
begin
    if tg_op = 'UPDATE' then
        if new.dimension_type_id <> old.dimension_type_id and core.dimension_value_referenced(old.tenant_id, old.dimension_value_id) then
            raise exception 'CONFIG.IMMUTABLE_AFTER_POSTING: the type of a dimension value that lines refer to cannot change' using errcode = '23000';
        end if;
        if new.company_id is distinct from old.company_id and new.company_id is not null
           and exists (select 1 from core.journal_line l
                        where l.tenant_id = old.tenant_id and l.company_id <> new.company_id
                          and old.dimension_value_id in (l.cost_center_id, l.project_id, l.profit_center_id, l.business_unit_id)
                       union all
                       select 1 from core.journal_line_dimension d
                        where d.tenant_id = old.tenant_id and d.company_id <> new.company_id and d.dimension_value_id = old.dimension_value_id) then
            raise exception 'CONFIG.DIMENSION_COMPANY_MISMATCH: lines of another company refer to this value' using errcode = '23000';
        end if;
    end if;
    -- no cycle in the rollup hierarchy (07, 6.5)
    v_up := new.parent_value_id;
    while v_up is not null loop
        if v_up = new.dimension_value_id then
            raise exception 'CONFIG.HIERARCHY_CYCLE: the parent chain of a dimension value leads back to the value' using errcode = '23000';
        end if;
        v_depth := v_depth + 1;
        if v_depth > 1000 then
            raise exception 'CONFIG.HIERARCHY_CYCLE: the hierarchy is deeper than 1000 levels' using errcode = '23000';
        end if;
        select parent_value_id into v_up from core.dimension_value where tenant_id = new.tenant_id and dimension_value_id = v_up;
    end loop;
    return new;
end $$;
drop trigger if exists dimension_value_guard on core.dimension_value;
create trigger dimension_value_guard before insert or update on core.dimension_value
    for each row execute function core.guard_dimension_value();

-- ---------------------------------------------------------------------------------------------------------
-- What a line may carry (02, 5.3 and 6): the value of a typed column belongs to a type with the matching standard role, the value of a free
-- dimension belongs to a FREE type, and a value restricted to a company is used by that company only. Dates and states are the command's.
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.check_line_dimension(p_tenant uuid, p_company uuid, p_value uuid, p_role text, p_column text) returns void
language plpgsql as $$
declare
    v_company uuid;
    v_kind text;
    v_role text;
begin
    if p_value is null then return; end if;
    select v.company_id, t.kind, t.standard_role into v_company, v_kind, v_role
      from core.dimension_value v join core.dimension_type t on t.tenant_id = v.tenant_id and t.dimension_type_id = v.dimension_type_id
     where v.tenant_id = p_tenant and v.dimension_value_id = p_value;
    if not found then
        raise exception 'ACCOUNT_RULE.DIMENSION_VALUE_INVALID: % does not name a dimension value', p_column using errcode = '23000';
    end if;
    if p_role is null and v_kind <> 'FREE' or p_role is not null and v_role is distinct from p_role then
        raise exception 'ACCOUNT_RULE.DIMENSION_VALUE_INVALID: the value of % belongs to a dimension type of another kind or role', p_column using errcode = '23000';
    end if;
    if v_company is not null and v_company <> p_company then
        raise exception 'ACCOUNT_RULE.DIMENSION_VALUE_INVALID: the value of % is restricted to another company', p_column using errcode = '23000';
    end if;
end $$;

create or replace function core.check_journal_line_dimensions() returns trigger language plpgsql as $$
begin
    perform core.check_line_dimension(new.tenant_id, new.company_id, new.cost_center_id, 'COST_CENTER', 'cost_center_id');
    perform core.check_line_dimension(new.tenant_id, new.company_id, new.project_id, 'PROJECT', 'project_id');
    perform core.check_line_dimension(new.tenant_id, new.company_id, new.profit_center_id, 'PROFIT_CENTER', 'profit_center_id');
    perform core.check_line_dimension(new.tenant_id, new.company_id, new.business_unit_id, 'BUSINESS_UNIT', 'business_unit_id');
    return new;
end $$;
drop trigger if exists journal_line_dimensions_check on core.journal_line;
create trigger journal_line_dimensions_check before insert or update on core.journal_line
    for each row execute function core.check_journal_line_dimensions();

-- ---------------------------------------------------------------------------------------------------------
-- The lock classes of a line now open the four typed columns (02, 8, 10), each with its change_log row (entity type LINE)
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.guard_journal_line() returns trigger language plpgsql as $$
declare
    f text;
    open_columns constant text[] := array['line_text', 'cost_center_id', 'project_id', 'profit_center_id', 'business_unit_id'];
begin
    if (to_jsonb(new) - open_columns) is distinct from (to_jsonb(old) - open_columns) then
        raise exception 'journal_line: only line_text and the typed dimensions can change, and only through the change command' using errcode = '23000';
    end if;
    foreach f in array open_columns loop
        if (to_jsonb(new) ->> f) is distinct from (to_jsonb(old) ->> f) then
            perform core.require_l2_log(new.tenant_id, new.company_id, new.document_id, new.line_no, f,
                                        to_jsonb(old) ->> f, to_jsonb(new) ->> f, new.fiscal_year, new.fiscal_period);
        end if;
    end loop;
    return new;
end $$;

-- journal_line_dimension: the key and the type are L1, the value is L2 and changes with a change_log row (LINE_DIMENSION, sub_key = the type)
create or replace function core.guard_journal_line_dimension() returns trigger language plpgsql as $$
declare
    v_year int; v_period int; v_status text;
begin
    if tg_op = 'INSERT' then
        perform core.check_line_dimension(new.tenant_id, new.company_id, new.dimension_value_id, null, 'dimension_value_id');
        if not exists (select 1 from core.dimension_type t where t.tenant_id = new.tenant_id and t.dimension_type_id = new.dimension_type_id and t.kind = 'FREE') then
            raise exception 'journal_line_dimension: the type of a free dimension must be of kind FREE' using errcode = '23000';
        end if;
        return new;
    end if;
    if (to_jsonb(new) - 'dimension_value_id') is distinct from (to_jsonb(old) - 'dimension_value_id') then
        raise exception 'journal_line_dimension: an L1 column cannot change' using errcode = '23000';
    end if;
    perform core.check_line_dimension(new.tenant_id, new.company_id, new.dimension_value_id, null, 'dimension_value_id');
    select fiscal_year, fiscal_period into v_year, v_period from core.journal_line
     where tenant_id = new.tenant_id and company_id = new.company_id and document_id = new.document_id and line_no = new.line_no;
    select status into v_status from core.fiscal_period
     where tenant_id = new.tenant_id and company_id = new.company_id and fiscal_year = v_year and period_no = v_period;
    if v_status = 'HARD_CLOSED' then
        raise exception 'LOCK.FIELD_LOCKED_L3: a dimension cannot change in a hard-closed period' using errcode = '23000';
    end if;
    if not exists (
        select 1 from core.change_log c
         where c.tenant_id = new.tenant_id and c.company_id = new.company_id and c.document_id = new.document_id and c.line_no = new.line_no
           and c.entity_type = 'LINE_DIMENSION' and c.sub_key = new.dimension_type_id::text and c.field_name = 'dimension_value_id'
           and c.old_value is not distinct from old.dimension_value_id::text and c.new_value is not distinct from new.dimension_value_id::text
           and c.lock_class = 'L2' and c.period_status = v_status and c.changed_at = transaction_timestamp()) then
        raise exception 'journal_line_dimension: the L2 column dimension_value_id cannot change without a matching change_log row in this transaction'
            using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists journal_line_dimension_guard on core.journal_line_dimension;
create trigger journal_line_dimension_guard before insert or update on core.journal_line_dimension
    for each row execute function core.guard_journal_line_dimension();

insert into platform.schema_migration (version, description)
values ('0022', 'dimensions: types, values, account rules, journal_line_dimension, the L2 guard of the typed columns')
on conflict (version) do nothing;

-- ==================== 0023_vat_configuration.sql ====================
-- 0023 VAT configuration (07, 4, 6.1, 8.1 to 8.3, 08, 4.1, 6.2, 6.7, 19, 3.1): the EU membership of a country, tax classes, return boxes, the
-- VAT registrations of a company, tax codes with their versions and the boxes a version maps to.
-- Written by the commands of 07, 11.1 (write.config). Not in this migration: the determination rules (8.4), the deduction keys and rates (8.6), the
-- partner registrations (9.4), the tax lines of a document (02, 7) and the return snapshots (08, 6). A tax code is not used by any posting yet.

-- ---------------------------------------------------------------------------------------------------------
-- ref_country_eu_membership (07, 4): reference data, maintained by platform releases, readable by every command role
-- ---------------------------------------------------------------------------------------------------------
create table if not exists platform.ref_country_eu_membership (
    country_code char(2) not null references platform.ref_country (country_code),
    valid_from   date not null,
    valid_to     date,
    primary key (country_code, valid_from),
    check (valid_to is null or valid_to > valid_from)
);
alter table platform.ref_country_eu_membership enable row level security;
drop policy if exists ref_read on platform.ref_country_eu_membership;
create policy ref_read on platform.ref_country_eu_membership for select using (true);
revoke all on platform.ref_country_eu_membership from public;
grant select on platform.ref_country_eu_membership to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention;

-- ---------------------------------------------------------------------------------------------------------
-- tax_class (07, 8.1)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.tax_class (
    tenant_id    uuid not null references platform.tenant (tenant_id),
    tax_class_id uuid not null default gen_random_uuid(),
    code         core.code not null,
    name         varchar(100) not null,
    active       boolean not null default true,
    row_version  bigint not null default 1,
    created_at   timestamptz not null default now(),
    created_by   varchar(100) not null,
    updated_at   timestamptz not null default now(),
    updated_by   varchar(100) not null,
    primary key (tenant_id, tax_class_id),
    unique (tenant_id, code)
);

do $$ begin
    if not exists (select 1 from pg_constraint where conname = 'gl_account_default_tax_class_fkey') then
        alter table core.gl_account add constraint gl_account_default_tax_class_fkey
            foreign key (tenant_id, default_tax_class_id) references core.tax_class (tenant_id, tax_class_id);
    end if;
end $$;

-- ---------------------------------------------------------------------------------------------------------
-- tax_return_box (07, 8.2, 08, 6.2): the boxes of the VAT returns of a country, per return type
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.tax_return_box (
    tenant_id    uuid not null references platform.tenant (tenant_id),
    country_code char(2) not null references platform.ref_country (country_code),
    return_type  core.code not null check (return_type in ('STANDARD', 'EC_LIST', 'OSS', 'IOSS')),
    box_code     core.code not null,
    name         varchar(100) not null,
    box_group    core.code,
    active       boolean not null default true,
    row_version  bigint not null default 1,
    created_at   timestamptz not null default now(),
    created_by   varchar(100) not null,
    updated_at   timestamptz not null default now(),
    updated_by   varchar(100) not null,
    primary key (tenant_id, country_code, return_type, box_code)
);

-- ---------------------------------------------------------------------------------------------------------
-- company_vat_registration (08, 4.1). The status ACTIVE or INACTIVE of the spec is the flag `active`.
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.company_vat_registration (
    tenant_id          uuid not null references platform.tenant (tenant_id),
    company_id         uuid not null,
    registration_id    uuid not null default gen_random_uuid(),
    country_code       char(2) not null references platform.ref_country (country_code),                                          -- IAP
    vat_id             varchar(30) not null,
    scheme             core.code not null check (scheme in ('STANDARD', 'OSS_UNION', 'OSS_NON_UNION', 'IOSS')),                  -- IAP
    filing_frequency   core.code not null check (filing_frequency in ('MONTHLY', 'QUARTERLY', 'HALF_YEARLY', 'YEARLY')),
    ec_list_frequency  core.code check (ec_list_frequency in ('MONTHLY', 'QUARTERLY')),
    correction_method  core.code not null check (correction_method in ('ADJUST_NEXT', 'SUPPLEMENTARY', 'REPLACEMENT')),
    return_currency    char(3) not null references platform.ref_currency (currency_code),
    vat_rate_type      core.code not null default 'BOOKING' check (vat_rate_type in ('BOOKING', 'VAT')),
    valid_from         date not null,
    valid_to           date,
    active             boolean not null default true,
    row_version        bigint not null default 1,
    created_at         timestamptz not null default now(),
    created_by         varchar(100) not null,
    updated_at         timestamptz not null default now(),
    updated_by         varchar(100) not null,
    primary key (tenant_id, company_id, registration_id),
    unique (tenant_id, company_id, country_code, scheme, valid_from),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    check (valid_to is null or valid_to >= valid_from)
);

-- ---------------------------------------------------------------------------------------------------------
-- tax_code (07, 8.3) and tax_code_version: a version is insert-only, the one with the latest valid_from not after a date is in force at it
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.tax_code (
    tenant_id           uuid not null references platform.tenant (tenant_id),
    company_id          uuid not null,
    tax_code_id         uuid not null default gen_random_uuid(),
    code                core.code not null,
    description         varchar(100) not null,
    tax_type            core.code not null check (tax_type in ('OUTPUT', 'INPUT', 'EXEMPT', 'ZERO_RATED')),   -- IAP once a version exists
    vat_registration_id uuid not null,                                                                      -- IAP once a version exists
    active              boolean not null default true,
    row_version         bigint not null default 1,
    created_at          timestamptz not null default now(),
    created_by          varchar(100) not null,
    updated_at          timestamptz not null default now(),
    updated_by          varchar(100) not null,
    primary key (tenant_id, company_id, tax_code_id),
    unique (tenant_id, company_id, code),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, company_id, vat_registration_id) references core.company_vat_registration (tenant_id, company_id, registration_id)
);

create table if not exists core.tax_code_version (
    tenant_id                 uuid not null,
    company_id                uuid not null,
    tax_code_id               uuid not null,
    valid_from                date not null,
    valid_to                  date,
    tax_code_version_id       uuid not null default gen_random_uuid(),   -- what a tax line stores (02, 7.1)
    rate                      core.rate not null check (rate >= 0 and rate <= 100),
    vat_account_id            uuid not null,
    reverse_charge            boolean not null default false,
    reverse_charge_account_id uuid,
    en16931_vat_category      core.code check (en16931_vat_category in ('S', 'Z', 'E', 'AE', 'K', 'G', 'O', 'L', 'M')),
    exemption_reason_code     core.code,
    exemption_reason_text     varchar(200),
    ec_list_category          core.code check (ec_list_category in ('GOODS', 'SERVICES', 'TRIANGULATION')),
    supply_kind               core.code check (supply_kind in ('GOODS', 'SERVICES')),
    evidence_required_type    core.code check (evidence_required_type in ('CUSTOMS_DECLARATION', 'PROOF_OF_EXPORT', 'TRANSPORT_DOCUMENT', 'PARTNER_VAT_CHECK', 'OTHER')),
    deductible_pct            core.rate not null default 100 check (deductible_pct >= 0 and deductible_pct <= 100),
    deduction_key             core.code,   -- no foreign key until the deduction keys exist (08, 8.6)
    deduction_cap             core.code not null default 'NONE' check (deduction_cap in ('NONE', 'SUPPLIED_AMOUNT')),
    created_at                timestamptz not null default now(),
    created_by                varchar(100) not null,
    primary key (tenant_id, company_id, tax_code_id, valid_from),
    unique (tenant_id, tax_code_version_id),
    foreign key (tenant_id, company_id, tax_code_id) references core.tax_code (tenant_id, company_id, tax_code_id),
    foreign key (tenant_id, company_id, vat_account_id) references core.gl_account (tenant_id, company_id, account_id),
    foreign key (tenant_id, company_id, reverse_charge_account_id) references core.gl_account (tenant_id, company_id, account_id),
    check (valid_to is null or valid_to >= valid_from),
    check (not reverse_charge or reverse_charge_account_id is not null),
    check (reverse_charge or reverse_charge_account_id is null)
);

create table if not exists core.tax_code_version_box (
    tenant_id    uuid not null,
    company_id   uuid not null,
    tax_code_id  uuid not null,
    valid_from   date not null,
    line_side    core.code not null check (line_side in ('PRIMARY', 'COUNTER')),
    return_type  core.code not null check (return_type in ('STANDARD', 'EC_LIST', 'OSS', 'IOSS')),
    box_code     core.code not null,
    amount_kind  core.code not null check (amount_kind in ('BASE', 'TAX')),
    sign         smallint not null check (sign in (1, -1)),
    primary key (tenant_id, company_id, tax_code_id, valid_from, line_side, return_type, box_code),
    foreign key (tenant_id, company_id, tax_code_id, valid_from) references core.tax_code_version (tenant_id, company_id, tax_code_id, valid_from)
);

-- ---------------------------------------------------------------------------------------------------------
-- Security: forced RLS, read for the command roles, write for the configuration role only, never delete
-- ---------------------------------------------------------------------------------------------------------
do $$
declare t text;
begin
    foreach t in array array['tax_class', 'tax_return_box', 'company_vat_registration', 'tax_code', 'tax_code_version', 'tax_code_version_box'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
    -- versions and their boxes are insert-only (pattern V, 07, 2.1)
    foreach t in array array['tax_code_version', 'tax_code_version_box'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
    end loop;
end $$;
grant select on core.tax_class, core.tax_return_box, core.company_vat_registration, core.tax_code, core.tax_code_version, core.tax_code_version_box
      to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention;
grant insert on core.tax_class, core.tax_return_box, core.company_vat_registration, core.tax_code, core.tax_code_version, core.tax_code_version_box to cmd_config;
grant update (code, name, active, row_version, updated_at, updated_by) on core.tax_class to cmd_config;
grant update (name, box_group, active, row_version, updated_at, updated_by) on core.tax_return_box to cmd_config;
grant update (country_code, vat_id, scheme, filing_frequency, ec_list_frequency, correction_method, return_currency, vat_rate_type, valid_from, valid_to, active,
              row_version, updated_at, updated_by) on core.company_vat_registration to cmd_config;
grant update (code, description, tax_type, vat_registration_id, active, row_version, updated_at, updated_by) on core.tax_code to cmd_config;

-- ---------------------------------------------------------------------------------------------------------
-- Guards
-- ---------------------------------------------------------------------------------------------------------
-- the country and the scheme of a registration are IAP once a tax code uses it (07, 2.3)
create or replace function core.guard_company_vat_registration() returns trigger language plpgsql as $$
begin
    if (new.country_code <> old.country_code or new.scheme <> old.scheme) and exists (
        select 1 from core.tax_code c where c.tenant_id = old.tenant_id and c.company_id = old.company_id and c.vat_registration_id = old.registration_id) then
        raise exception 'CONFIG.IMMUTABLE_AFTER_POSTING: the country and the scheme of a registration that a tax code uses cannot change' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists company_vat_registration_guard on core.company_vat_registration;
create trigger company_vat_registration_guard before update on core.company_vat_registration
    for each row execute function core.guard_company_vat_registration();

-- the type and the registration of a code are fixed once it has a version: what a version may hold depends on them
create or replace function core.guard_tax_code() returns trigger language plpgsql as $$
begin
    if (new.tax_type <> old.tax_type or new.vat_registration_id <> old.vat_registration_id) and exists (
        select 1 from core.tax_code_version v where v.tenant_id = old.tenant_id and v.company_id = old.company_id and v.tax_code_id = old.tax_code_id) then
        raise exception 'CONFIG.IMMUTABLE_AFTER_POSTING: the type and the registration of a tax code that has a version cannot change' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists tax_code_guard on core.tax_code;
create trigger tax_code_guard before update on core.tax_code
    for each row execute function core.guard_tax_code();

-- what a version holds (07, 8.3, 19, 3.1): the rate of an exempt or zero-rated code is 0, a share of the deduction belongs to input codes, the accounts are
-- balance sheet accounts, a version starts after the latest one. The system marks the accounts as tax accounts (07, 6.1, 08, 6.7): from then on only
-- tax lines post to them. The trigger runs with the rights of the migration role, because no command role may update that column.
create or replace function core.guard_tax_code_version() returns trigger language plpgsql security definer set search_path = pg_catalog, core as $$
declare
    v_type text;
    v_latest date;
    a uuid;
begin
    select tax_type into v_type from core.tax_code where tenant_id = new.tenant_id and company_id = new.company_id and tax_code_id = new.tax_code_id;
    if v_type in ('EXEMPT', 'ZERO_RATED') and new.rate <> 0 then
        raise exception 'SCHEMA.INVALID_VALUE: the rate of an exempt or zero-rated code is 0' using errcode = '23514';
    end if;
    if v_type <> 'INPUT' and (new.deductible_pct <> 100 or new.deduction_key is not null or new.deduction_cap <> 'NONE') then
        raise exception 'CONFIG.DEDUCTION_ON_NON_INPUT_CODE: only an input code has a deductible share, a deduction key or a cap' using errcode = '23514';
    end if;
    select max(valid_from) into v_latest from core.tax_code_version
     where tenant_id = new.tenant_id and company_id = new.company_id and tax_code_id = new.tax_code_id;
    if v_latest is not null and new.valid_from <= v_latest then
        raise exception 'CONFIG.VALID_FROM_NOT_LATER: a version starts after the latest one (%)', v_latest using errcode = '23514';
    end if;
    foreach a in array array[new.vat_account_id, new.reverse_charge_account_id] loop
        continue when a is null;
        if not exists (select 1 from core.gl_account g where g.tenant_id = new.tenant_id and g.company_id = new.company_id and g.account_id = a
                          and g.account_type in ('ASSET', 'LIABILITY', 'EQUITY')) then
            raise exception 'CONFIG.INVALID_REFERENCE: a VAT account is a balance sheet account' using errcode = '23514';
        end if;
        update core.gl_account set tax_account = true
         where tenant_id = new.tenant_id and company_id = new.company_id and account_id = a and not tax_account;
    end loop;
    return new;
end $$;
drop trigger if exists tax_code_version_guard on core.tax_code_version;
create trigger tax_code_version_guard before insert on core.tax_code_version
    for each row execute function core.guard_tax_code_version();

-- a box of a version: the box exists for the country of the registration, and the counter side belongs to a reverse-charge version (08, 6.2)
create or replace function core.guard_tax_code_version_box() returns trigger language plpgsql as $$
declare
    v_country char(2);
    v_type text;
    v_reverse boolean;
begin
    select r.country_code, c.tax_type into v_country, v_type
      from core.tax_code c join core.company_vat_registration r
        on r.tenant_id = c.tenant_id and r.company_id = c.company_id and r.registration_id = c.vat_registration_id
     where c.tenant_id = new.tenant_id and c.company_id = new.company_id and c.tax_code_id = new.tax_code_id;
    select reverse_charge into v_reverse from core.tax_code_version
     where tenant_id = new.tenant_id and company_id = new.company_id and tax_code_id = new.tax_code_id and valid_from = new.valid_from;
    if not exists (select 1 from core.tax_return_box b where b.tenant_id = new.tenant_id and b.country_code = v_country
                      and b.return_type = new.return_type and b.box_code = new.box_code) then
        raise exception 'CONFIG.INVALID_REFERENCE: the box % does not exist for the country of the registration', new.box_code using errcode = '23514';
    end if;
    if new.line_side = 'COUNTER' and not (v_reverse and v_type = 'INPUT') then
        raise exception 'CONFIG.INVALID_REFERENCE: the counter side belongs to a reverse-charge version of an input code' using errcode = '23514';
    end if;
    return new;
end $$;
drop trigger if exists tax_code_version_box_guard on core.tax_code_version_box;
create trigger tax_code_version_box_guard before insert on core.tax_code_version_box
    for each row execute function core.guard_tax_code_version_box();

insert into platform.schema_migration (version, description)
values ('0023', 'VAT configuration: EU membership, tax classes, return boxes, VAT registrations, tax codes with versions and boxes')
on conflict (version) do nothing;

-- ==================== 0024_vat_determination_and_tax_lines.sql ====================
-- 0024 VAT determination and tax lines (07, 8.4, 9.4, 02, 7.1 and 7.2, 08, 6.7): the VAT registrations of a partner, the rules that determine a tax code
-- with their alternatives, and the tax lines of a document with the base lines they cover.
-- Written by the commands of 07, 11.1 (write.config for the rules and the partner registrations) and by the posting commands (the tax lines).
-- Not in this migration: the evidence rows of a tax line (08, 5.3), the deduction keys (07, 8.6), the return snapshots (08, 6). The columns of a tax line for
-- partial deduction exist (hash_version 2 hashes them) and hold the values of "no partial deduction" until that is built.

-- ---------------------------------------------------------------------------------------------------------
-- partner_tax_registration (07, 9.4). A surrogate id is added to the key of the spec, so that the commands of a master table address a row by one id.
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.partner_tax_registration (
    tenant_id                    uuid not null references platform.tenant (tenant_id),
    partner_id                   uuid not null,
    country_code                 char(2) not null references platform.ref_country (country_code),
    valid_from                   date not null,
    partner_tax_registration_id  uuid not null default gen_random_uuid(),
    vat_status                   core.code not null check (vat_status in ('REGISTERED', 'NOT_REGISTERED')),
    vat_id                       varchar(30),
    valid_to                     date,
    active                       boolean not null default true,
    row_version                  bigint not null default 1,
    created_at                   timestamptz not null default now(),
    created_by                   varchar(100) not null,
    updated_at                   timestamptz not null default now(),
    updated_by                   varchar(100) not null,
    primary key (tenant_id, partner_id, country_code, valid_from),
    unique (tenant_id, partner_tax_registration_id),
    foreign key (tenant_id, partner_id) references core.business_partner (tenant_id, partner_id),
    check (valid_to is null or valid_to >= valid_from)
);

-- ---------------------------------------------------------------------------------------------------------
-- tax_determination_rule (07, 8.4, V) and its alternatives. A rule is a rule_id with versions. Every key column is nullable, null means any.
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.tax_determination_rule (
    tenant_id            uuid not null,
    company_id           uuid not null,
    rule_id              uuid not null,
    valid_from           date not null,
    valid_to             date,
    transaction_type     core.code check (transaction_type in ('SALES', 'PURCHASE')),
    origin_country       char(2) references platform.ref_country (country_code),
    destination_country  char(2) references platform.ref_country (country_code),
    origin_eu            boolean,
    destination_eu       boolean,
    partner_vat_status   core.code check (partner_vat_status in ('REGISTERED', 'NOT_REGISTERED')),
    account_id           uuid,
    tax_class_id         uuid,
    priority             smallint not null check (priority >= 0),
    tax_code_id          uuid not null,
    created_at           timestamptz not null default now(),
    created_by           varchar(100) not null,
    primary key (tenant_id, company_id, rule_id, valid_from),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, company_id, account_id) references core.gl_account (tenant_id, company_id, account_id),
    foreign key (tenant_id, tax_class_id) references core.tax_class (tenant_id, tax_class_id),
    foreign key (tenant_id, company_id, tax_code_id) references core.tax_code (tenant_id, company_id, tax_code_id),
    check (valid_to is null or valid_to >= valid_from)
);
create index if not exists tdr_company_validity on core.tax_determination_rule (tenant_id, company_id, valid_from);

create table if not exists core.tax_determination_alternative (
    tenant_id        uuid not null,
    company_id       uuid not null,
    rule_id          uuid not null,
    valid_from       date not null,
    alt_tax_code_id  uuid not null,
    primary key (tenant_id, company_id, rule_id, valid_from, alt_tax_code_id),
    foreign key (tenant_id, company_id, rule_id, valid_from) references core.tax_determination_rule (tenant_id, company_id, rule_id, valid_from),
    foreign key (tenant_id, company_id, alt_tax_code_id) references core.tax_code (tenant_id, company_id, tax_code_id)
);

-- ---------------------------------------------------------------------------------------------------------
-- journal_line_tax (02, 7.1) and journal_line_tax_base (02, 7.2): L1 rows, written with the document, never changed
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.journal_line_tax (
    tenant_id                uuid not null,
    company_id               uuid not null,
    document_id              uuid not null,
    line_no                  int not null,
    tax_code_id              uuid not null,
    tax_code_version_id      uuid not null,
    tax_type                 core.code not null check (tax_type in ('OUTPUT', 'INPUT', 'EXEMPT', 'ZERO_RATED')),
    tax_rate                 core.rate not null check (tax_rate >= 0 and tax_rate <= 100),
    base_amount_tc           core.amt not null,
    base_amount_lc           core.amt not null,
    base_amount_gc           core.amt not null,
    base_amount_rc           core.amt,
    determined_tax_code_id   uuid not null,
    tax_class_id             uuid,
    origin_country           char(2) not null,
    destination_country      char(2) not null,
    partner_vat_status       core.code check (partner_vat_status in ('REGISTERED', 'NOT_REGISTERED')),
    tax_date                 date not null,
    vat_currency             char(3) not null references platform.ref_currency (currency_code),
    vat_base_amount          core.amt not null,
    vat_tax_amount           core.amt not null,
    vat_rate                 core.rate not null check (vat_rate > 0),
    vat_rate_date            date,
    is_override              boolean not null,
    tax_amount_supplied_tc   core.amt,
    rounding_mode            core.code not null check (rounding_mode in ('PER_DOCUMENT', 'PER_LINE')),
    origin_eu                boolean not null,
    destination_eu           boolean not null,
    deductible_pct           core.rate not null check (deductible_pct >= 0 and deductible_pct <= 100),
    deduction_key            core.code,
    deduction_key_rate       core.rate,
    deduction_share          core.rate not null check (deduction_share >= 0 and deduction_share <= 100),
    deduction_cap_amount_tc  core.amt,
    gross_tax_amount_tc      core.amt not null,
    primary key (tenant_id, company_id, document_id, line_no),
    foreign key (tenant_id, company_id, document_id, line_no) references core.journal_line (tenant_id, company_id, document_id, line_no),
    foreign key (tenant_id, tax_code_version_id) references core.tax_code_version (tenant_id, tax_code_version_id),
    foreign key (tenant_id, company_id, tax_code_id) references core.tax_code (tenant_id, company_id, tax_code_id),
    foreign key (tenant_id, company_id, determined_tax_code_id) references core.tax_code (tenant_id, company_id, tax_code_id)
);
create index if not exists jlt_tax_date on core.journal_line_tax (tenant_id, company_id, tax_date);

create table if not exists core.journal_line_tax_base (
    tenant_id              uuid not null,
    company_id             uuid not null,
    document_id            uuid not null,
    tax_line_no            int not null,
    base_line_no           int not null,
    base_amount_tc         core.amt not null,
    nondeductible_tax_tc   core.amt not null default 0,
    nondeductible_line_no  int,
    primary key (tenant_id, company_id, document_id, tax_line_no, base_line_no),
    foreign key (tenant_id, company_id, document_id, tax_line_no) references core.journal_line_tax (tenant_id, company_id, document_id, line_no),
    foreign key (tenant_id, company_id, document_id, base_line_no) references core.journal_line (tenant_id, company_id, document_id, line_no)
);

-- ---------------------------------------------------------------------------------------------------------
-- Security: forced RLS, read for the command roles, never delete. The rules and the partner registrations are written by the configuration role,
-- the tax lines by the posting role.
-- ---------------------------------------------------------------------------------------------------------
do $$
declare t text;
begin
    foreach t in array array['partner_tax_registration', 'tax_determination_rule', 'tax_determination_alternative', 'journal_line_tax', 'journal_line_tax_base'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
    -- versions of a rule and the rows of a tax line are insert-only
    foreach t in array array['tax_determination_rule', 'tax_determination_alternative', 'journal_line_tax', 'journal_line_tax_base'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
    end loop;
end $$;
grant select on core.partner_tax_registration, core.tax_determination_rule, core.tax_determination_alternative, core.journal_line_tax, core.journal_line_tax_base
      to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention;
grant insert on core.partner_tax_registration, core.tax_determination_rule, core.tax_determination_alternative to cmd_config;
grant update (vat_status, vat_id, valid_to, active, row_version, updated_at, updated_by) on core.partner_tax_registration to cmd_config;
grant insert on core.journal_line_tax, core.journal_line_tax_base to cmd_post;

-- ---------------------------------------------------------------------------------------------------------
-- Guards
-- ---------------------------------------------------------------------------------------------------------
-- a rule version starts after the latest one of its rule, and the code is a code of the company (07, 8.3)
create or replace function core.guard_tax_determination_rule() returns trigger language plpgsql as $$
declare v_latest date;
begin
    select max(valid_from) into v_latest from core.tax_determination_rule
     where tenant_id = new.tenant_id and company_id = new.company_id and rule_id = new.rule_id;
    if v_latest is not null and new.valid_from <= v_latest then
        raise exception 'CONFIG.VALID_FROM_NOT_LATER: a version starts after the latest one (%)', v_latest using errcode = '23514';
    end if;
    return new;
end $$;
drop trigger if exists tax_determination_rule_guard on core.tax_determination_rule;
create trigger tax_determination_rule_guard before insert on core.tax_determination_rule
    for each row execute function core.guard_tax_determination_rule();

-- a partner is registered for VAT in a country once at a time, and the VAT id of a private person is not kept here (07, 9.4, Q3)
create or replace function core.guard_partner_tax_registration() returns trigger language plpgsql as $$
begin
    if new.vat_id is not null and exists (select 1 from core.business_partner p where p.tenant_id = new.tenant_id and p.partner_id = new.partner_id and p.partner_kind = 'PERSON') then
        raise exception 'SCHEMA.INVALID_VALUE: the VAT id of a private person is personal data and is not kept in this table' using errcode = '23514';
    end if;
    return new;
end $$;
drop trigger if exists partner_tax_registration_guard on core.partner_tax_registration;
create trigger partner_tax_registration_guard before insert or update on core.partner_tax_registration
    for each row execute function core.guard_partner_tax_registration();

-- a tax line is the detail of a TAX line, and its base rows lie in the same document (02, 7.1 and 7.2)
create or replace function core.guard_journal_line_tax() returns trigger language plpgsql as $$
begin
    if not exists (select 1 from core.journal_line l where l.tenant_id = new.tenant_id and l.company_id = new.company_id and l.document_id = new.document_id
                      and l.line_no = new.line_no and l.line_type = 'TAX') then
        raise exception 'journal_line_tax: the line % is not a TAX line', new.line_no using errcode = '23514';
    end if;
    return new;
end $$;
drop trigger if exists journal_line_tax_guard on core.journal_line_tax;
create trigger journal_line_tax_guard before insert on core.journal_line_tax
    for each row execute function core.guard_journal_line_tax();

-- every TAX line has its detail, checked at commit (the line is inserted before its detail)
create or replace function core.check_tax_line_has_detail() returns trigger language plpgsql as $$
begin
    if new.line_type = 'TAX' and not exists (select 1 from core.journal_line_tax t where t.tenant_id = new.tenant_id and t.company_id = new.company_id
                                                and t.document_id = new.document_id and t.line_no = new.line_no) then
        raise exception 'journal_line: the TAX line % of the document has no tax detail', new.line_no using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists journal_line_tax_detail_check on core.journal_line;
create constraint trigger journal_line_tax_detail_check after insert on core.journal_line
    deferrable initially deferred for each row execute function core.check_tax_line_has_detail();

-- an account that tax codes use accepts only tax lines (08, 6.7). The reversal of such a document carries the line type TAX too. The document types of the
-- VAT settlement are added when they exist.
create or replace function core.guard_tax_account_posting() returns trigger language plpgsql as $$
begin
    if new.line_type <> 'TAX' and exists (select 1 from core.gl_account a where a.tenant_id = new.tenant_id and a.company_id = new.company_id
                                             and a.account_id = new.account_id and a.tax_account) then
        raise exception 'ACCOUNT_RULE.TAX_ACCOUNT_DIRECT_POSTING: a tax account accepts only tax lines' using errcode = '23514';
    end if;
    return new;
end $$;
drop trigger if exists journal_line_tax_account_guard on core.journal_line;
create trigger journal_line_tax_account_guard before insert on core.journal_line
    for each row execute function core.guard_tax_account_posting();

insert into platform.schema_migration (version, description)
values ('0024', 'VAT determination rules, partner tax registrations and the tax lines of a document')
on conflict (version) do nothing;

-- ==================== 0025_vat_deduction_keys.sql ====================
-- 0025 Deduction keys and rates (07, 8.6, 19, 3.2): a deduction key is a named variable rate of a VAT registration (pro rata, estimate, sector, area), a rate is
-- a version of it. The core never computes a rate, it is loaded like an exchange rate. A tax code version that names a key needs a key of its registration.
-- The columns of the split of an input tax line exist since 0024 (journal_line_tax, journal_line_tax_base) and are written from this migration on.

-- ---------------------------------------------------------------------------------------------------------
-- vat_deduction_key (M). A surrogate id is added to the key of the spec, so that the commands of a master table address a row by one id.
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.vat_deduction_key (
    tenant_id          uuid not null references platform.tenant (tenant_id),
    company_id         uuid not null,
    registration_id    uuid not null,
    key_code           core.code not null,
    deduction_key_id   uuid not null default gen_random_uuid(),
    kind               core.code not null check (kind in ('PRO_RATA', 'ESTIMATE', 'SECTOR', 'AREA')),   -- IAP once a rate of the key has been used
    description        varchar(200),
    active             boolean not null default true,
    row_version        bigint not null default 1,
    created_at         timestamptz not null default now(),
    created_by         varchar(100) not null,
    updated_at         timestamptz not null default now(),
    updated_by         varchar(100) not null,
    primary key (tenant_id, company_id, registration_id, key_code),
    unique (tenant_id, deduction_key_id),
    foreign key (tenant_id, company_id, registration_id) references core.company_vat_registration (tenant_id, company_id, registration_id)
);

-- ---------------------------------------------------------------------------------------------------------
-- vat_deduction_rate (V, insert only)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.vat_deduction_rate (
    tenant_id        uuid not null,
    company_id       uuid not null,
    registration_id  uuid not null,
    key_code         core.code not null,
    valid_from       date not null,
    valid_to         date,
    rate_pct         core.rate not null check (rate_pct >= 0 and rate_pct <= 100),
    rate_status      core.code not null check (rate_status in ('PROVISIONAL', 'FINAL')),
    basis_note       varchar(200),
    created_at       timestamptz not null default now(),
    created_by       varchar(100) not null,
    primary key (tenant_id, company_id, registration_id, key_code, valid_from),
    foreign key (tenant_id, company_id, registration_id, key_code) references core.vat_deduction_key (tenant_id, company_id, registration_id, key_code),
    check (valid_to is null or valid_to >= valid_from)
);

-- the non-deductible part of a base line is posted as a line of its own: the link is a key (02, 7.2)
do $$ begin
    if not exists (select 1 from pg_constraint where conname = 'journal_line_tax_base_nondeductible_fkey') then
        alter table core.journal_line_tax_base add constraint journal_line_tax_base_nondeductible_fkey
            foreign key (tenant_id, company_id, document_id, nondeductible_line_no) references core.journal_line (tenant_id, company_id, document_id, line_no);
    end if;
end $$;

-- ---------------------------------------------------------------------------------------------------------
-- Security
-- ---------------------------------------------------------------------------------------------------------
do $$
declare t text;
begin
    foreach t in array array['vat_deduction_key', 'vat_deduction_rate'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
end $$;
drop trigger if exists vat_deduction_rate_append_only on core.vat_deduction_rate;
create trigger vat_deduction_rate_append_only before update on core.vat_deduction_rate for each row execute function core.reject_change();
grant select on core.vat_deduction_key, core.vat_deduction_rate to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention;
grant insert on core.vat_deduction_key, core.vat_deduction_rate to cmd_config;
grant update (kind, description, active, row_version, updated_at, updated_by) on core.vat_deduction_key to cmd_config;

-- ---------------------------------------------------------------------------------------------------------
-- Guards
-- ---------------------------------------------------------------------------------------------------------
-- the kind of a key is fixed once a rate of it exists (07, 8.6)
create or replace function core.guard_vat_deduction_key() returns trigger language plpgsql as $$
begin
    if new.kind <> old.kind and exists (select 1 from core.vat_deduction_rate r where r.tenant_id = old.tenant_id and r.company_id = old.company_id
                                           and r.registration_id = old.registration_id and r.key_code = old.key_code) then
        raise exception 'CONFIG.DEDUCTION_KEY_REFERENCED: the kind of a key that has a rate cannot change' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists vat_deduction_key_guard on core.vat_deduction_key;
create trigger vat_deduction_key_guard before update on core.vat_deduction_key for each row execute function core.guard_vat_deduction_key();

-- a rate version starts after the latest one of its key
create or replace function core.guard_vat_deduction_rate() returns trigger language plpgsql as $$
declare v_latest date;
begin
    select max(valid_from) into v_latest from core.vat_deduction_rate
     where tenant_id = new.tenant_id and company_id = new.company_id and registration_id = new.registration_id and key_code = new.key_code;
    if v_latest is not null and new.valid_from <= v_latest then
        raise exception 'CONFIG.VALID_FROM_NOT_LATER: a rate starts after the latest one (%)', v_latest using errcode = '23514';
    end if;
    return new;
end $$;
drop trigger if exists vat_deduction_rate_guard on core.vat_deduction_rate;
create trigger vat_deduction_rate_guard before insert on core.vat_deduction_rate for each row execute function core.guard_vat_deduction_rate();

-- a version of a tax code that names a key needs the key of the registration of the code (07, 8.3, 8.6). The rest of the guard is that of 0023.
create or replace function core.guard_tax_code_version() returns trigger language plpgsql security definer set search_path = pg_catalog, core as $$
declare
    v_type text;
    v_registration uuid;
    v_latest date;
    a uuid;
begin
    select tax_type, vat_registration_id into v_type, v_registration from core.tax_code where tenant_id = new.tenant_id and company_id = new.company_id and tax_code_id = new.tax_code_id;
    if v_type in ('EXEMPT', 'ZERO_RATED') and new.rate <> 0 then
        raise exception 'SCHEMA.INVALID_VALUE: the rate of an exempt or zero-rated code is 0' using errcode = '23514';
    end if;
    if v_type <> 'INPUT' and (new.deductible_pct <> 100 or new.deduction_key is not null or new.deduction_cap <> 'NONE') then
        raise exception 'CONFIG.DEDUCTION_ON_NON_INPUT_CODE: only an input code has a deductible share, a deduction key or a cap' using errcode = '23514';
    end if;
    if new.deduction_key is not null and not exists (select 1 from core.vat_deduction_key k where k.tenant_id = new.tenant_id and k.company_id = new.company_id
                                                        and k.registration_id = v_registration and k.key_code = new.deduction_key and k.active) then
        raise exception 'CONFIG.DEDUCTION_KEY_UNKNOWN: the registration of the code has no active key %', new.deduction_key using errcode = '23514';
    end if;
    select max(valid_from) into v_latest from core.tax_code_version
     where tenant_id = new.tenant_id and company_id = new.company_id and tax_code_id = new.tax_code_id;
    if v_latest is not null and new.valid_from <= v_latest then
        raise exception 'CONFIG.VALID_FROM_NOT_LATER: a version starts after the latest one (%)', v_latest using errcode = '23514';
    end if;
    foreach a in array array[new.vat_account_id, new.reverse_charge_account_id] loop
        continue when a is null;
        if not exists (select 1 from core.gl_account g where g.tenant_id = new.tenant_id and g.company_id = new.company_id and g.account_id = a
                          and g.account_type in ('ASSET', 'LIABILITY', 'EQUITY')) then
            raise exception 'CONFIG.INVALID_REFERENCE: a VAT account is a balance sheet account' using errcode = '23514';
        end if;
        update core.gl_account set tax_account = true
         where tenant_id = new.tenant_id and company_id = new.company_id and account_id = a and not tax_account;
    end loop;
    return new;
end $$;

insert into platform.schema_migration (version, description)
values ('0025', 'VAT deduction keys and rates')
on conflict (version) do nothing;

-- ==================== 0026_vat_returns_and_settlement.sql ====================
-- 0026 VAT returns and settlement (08, 6.3 to 6.7, 7.1 to 7.3a): the frozen snapshot of a return with its lines and tax lines, the VAT_RETURN
-- chain, the line type of a settlement line, and the registration of the role VAT_SETTLEMENT.
-- Written by the posting role (cmd_post): preparing a return, recording its filing, posting the VAT_SETTLE document and reversing it.
-- Not in this migration: the EC list, OSS and IOSS rows (the table takes them, the commands build STANDARD only), the legacy tax summary of a
-- migration (13, 3.6) and the tax evidence (5.3).

-- ---------------------------------------------------------------------------------------------------------
-- A settlement line is a line of its own type (08, 6.7, 7.3). Only a VAT_SETTLE document has such lines and has nothing else.
-- ---------------------------------------------------------------------------------------------------------
do $$
declare c record;
begin
    for c in select conname from pg_constraint
              where conrelid = 'core.journal_line'::regclass and contype = 'c' and pg_get_constraintdef(oid) like '%line_type%' loop
        execute format('alter table core.journal_line drop constraint %I', c.conname);
    end loop;
    alter table core.journal_line add constraint journal_line_line_type_check check (line_type in (
        'BASE', 'TAX', 'TAX_NONDEDUCTIBLE', 'ROUNDING', 'FX_REALISED', 'FX_UNREALISED', 'REVAL_ADJUSTMENT',
        'TAX_ROUNDING', 'CLOSING', 'OPENING', 'CLEARING_DIFF', 'HISTORY_PL', 'VAT_SETTLEMENT'));
end $$;

create or replace function core.guard_tax_account_posting() returns trigger language plpgsql as $$
begin
    if new.line_type not in ('TAX', 'VAT_SETTLEMENT') and exists (select 1 from core.gl_account a where a.tenant_id = new.tenant_id and a.company_id = new.company_id
                                             and a.account_id = new.account_id and a.tax_account) then
        raise exception 'ACCOUNT_RULE.TAX_ACCOUNT_DIRECT_POSTING: a tax account accepts only tax lines and settlement lines' using errcode = '23514';
    end if;
    return new;
end $$;

create or replace function core.guard_vat_settlement_line() returns trigger language plpgsql as $$
declare v_type text;
begin
    select document_type into v_type from core.journal_document where tenant_id = new.tenant_id and company_id = new.company_id and document_id = new.document_id;
    if (new.line_type = 'VAT_SETTLEMENT') <> (v_type = 'VAT_SETTLE') then
        raise exception 'journal_line: a VAT_SETTLEMENT line belongs to a VAT_SETTLE document and a VAT_SETTLE document has no other line' using errcode = '23514';
    end if;
    return new;
end $$;
drop trigger if exists journal_line_vat_settlement_guard on core.journal_line;
create trigger journal_line_vat_settlement_guard before insert on core.journal_line
    for each row execute function core.guard_vat_settlement_line();

-- The role VAT_SETTLEMENT is per VAT registration (07, 6.3): now that the registrations exist the column has its key
do $$ begin
    if not exists (select 1 from pg_constraint where conname = 'account_role_assignment_vat_registration_fkey') then
        alter table core.account_role_assignment add constraint account_role_assignment_vat_registration_fkey
            foreign key (tenant_id, company_id, vat_registration_id) references core.company_vat_registration (tenant_id, company_id, registration_id);
    end if;
end $$;

-- the account of a VAT_SETTLEMENT role becomes a tax account (08, 6.7): it takes only tax lines and settlement lines from now on
create or replace function core.guard_vat_settlement_role() returns trigger language plpgsql as $$
begin
    if new.role_code = 'VAT_SETTLEMENT' then
        if new.vat_registration_id is null then
            raise exception 'CONFIG.ROLE_ACCOUNT_RULE_VIOLATED: VAT_SETTLEMENT is per VAT registration (VAT_REGISTRATION)' using errcode = '23514';
        end if;
        update core.gl_account set tax_account = true
         where tenant_id = new.tenant_id and company_id = new.company_id and account_id = new.account_id and not tax_account;
    end if;
    return new;
end $$;
drop trigger if exists account_role_assignment_vat_settlement on core.account_role_assignment;
create trigger account_role_assignment_vat_settlement before insert on core.account_role_assignment
    for each row execute function core.guard_vat_settlement_role();

-- ---------------------------------------------------------------------------------------------------------
-- vat_return (08, 6.3): L1 columns never change, the S columns are set once (filing) or while the return lives (settlement, replacement)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.vat_return (
    tenant_id                  uuid not null,
    company_id                 uuid not null,
    return_id                  uuid not null default gen_random_uuid(),
    registration_id            uuid not null,
    return_type                core.code not null check (return_type in ('STANDARD', 'EC_LIST', 'OSS', 'IOSS')),
    fiscal_year                int not null,
    vat_period_no              smallint not null check (vat_period_no >= 1),
    period_start_date          date not null,
    period_end_date            date not null,
    return_kind                core.code not null check (return_kind in ('ORIGINAL', 'SUPPLEMENTARY', 'REPLACEMENT')),
    return_seq                 int not null check (return_seq >= 1),
    replaces_return_id         uuid,
    superseded_by_return_id    uuid,                                  -- S
    prepared_at                timestamptz not null,
    prepared_by                varchar(100) not null,
    correlation_id             varchar(100) not null,
    idempotency_key            varchar(100) not null,
    tax_line_count             int not null check (tax_line_count >= 0),
    late_line_count            int not null check (late_line_count >= 0),
    snapshot_digest            core.hash32 not null,
    chain_seq                  bigint not null check (chain_seq >= 1),
    prev_hash                  core.hash32 not null,
    row_hash                   core.hash32 not null,
    hash_version               smallint not null check (hash_version = 2),
    filing_reference           varchar(100),                          -- S
    filed_at                   timestamptz,                           -- S
    filed_by                   varchar(100),                          -- S
    settled_document_id        uuid,                                  -- S
    primary key (tenant_id, company_id, return_id),
    unique (tenant_id, company_id, registration_id, return_type, fiscal_year, vat_period_no, return_seq),
    unique (tenant_id, idempotency_key),
    unique (tenant_id, company_id, chain_seq),
    foreign key (tenant_id, company_id, registration_id) references core.company_vat_registration (tenant_id, company_id, registration_id),
    foreign key (tenant_id, company_id, replaces_return_id) references core.vat_return (tenant_id, company_id, return_id),
    foreign key (tenant_id, company_id, superseded_by_return_id) references core.vat_return (tenant_id, company_id, return_id),
    foreign key (tenant_id, company_id, settled_document_id) references core.journal_document (tenant_id, company_id, document_id),
    check (period_end_date >= period_start_date),
    check ((return_kind = 'REPLACEMENT') = (replaces_return_id is not null)),
    check ((return_kind = 'ORIGINAL') = (return_seq = 1)),
    check ((filing_reference is null) = (filed_at is null) and (filed_at is null) = (filed_by is null))
);
create index if not exists vat_return_period on core.vat_return (tenant_id, company_id, registration_id, return_type, fiscal_year, vat_period_no);

create table if not exists core.vat_return_line (
    tenant_id           uuid not null,
    company_id          uuid not null,
    return_id           uuid not null,
    line_no             int not null check (line_no >= 1),
    row_type            core.code not null check (row_type in ('BOX', 'EC_LIST', 'OSS')),
    box_code            core.code,
    partner_id          uuid,
    partner_vat_id      varchar(30),
    country_code        char(2),
    category            core.code check (category in ('GOODS', 'SERVICES', 'TRIANGULATION')),
    rate                core.rate,
    supply_kind         core.code check (supply_kind in ('GOODS', 'SERVICES')),
    currency_code       char(3) not null references platform.ref_currency (currency_code),
    base_amount         core.amt not null,
    tax_amount          core.amt not null,
    line_count          int not null check (line_count >= 1),
    legacy_base_amount  core.amt not null default 0,
    legacy_tax_amount   core.amt not null default 0,
    primary key (tenant_id, company_id, return_id, line_no),
    foreign key (tenant_id, company_id, return_id) references core.vat_return (tenant_id, company_id, return_id),
    check (row_type <> 'BOX' or (box_code is not null and partner_id is null and partner_vat_id is null and country_code is null and category is null and rate is null and supply_kind is null)),
    check (row_type <> 'EC_LIST' or (box_code is null and partner_id is not null and country_code is not null and category is not null and rate is null and supply_kind is null)),
    check (row_type <> 'OSS' or (box_code is null and partner_id is null and partner_vat_id is null and country_code is not null and category is null and rate is not null and supply_kind is not null))
);

create table if not exists core.vat_return_tax_line (
    tenant_id            uuid not null,
    company_id           uuid not null,
    return_id            uuid not null,
    document_id          uuid not null,
    line_no              int not null,
    registration_id      uuid not null,
    return_type          core.code not null,
    tax_date             date not null,
    is_late              boolean not null,
    tax_code_version_id  uuid not null,
    vat_base_amount      core.amt not null,
    vat_tax_amount       core.amt not null,
    is_current           boolean not null,                              -- S
    primary key (tenant_id, company_id, return_id, document_id, line_no),
    foreign key (tenant_id, company_id, return_id) references core.vat_return (tenant_id, company_id, return_id),
    foreign key (tenant_id, company_id, document_id, line_no) references core.journal_line_tax (tenant_id, company_id, document_id, line_no),
    foreign key (tenant_id, tax_code_version_id) references core.tax_code_version (tenant_id, tax_code_version_id)
);
-- A tax line is currently reported at most once per registration and return type (08, 6.5)
create unique index if not exists vat_return_tax_line_current on core.vat_return_tax_line
    (tenant_id, company_id, registration_id, return_type, document_id, line_no) where is_current;

-- ---------------------------------------------------------------------------------------------------------
-- Security: forced RLS, read for the command roles, written by the posting role, never deleted
-- ---------------------------------------------------------------------------------------------------------
do $$
declare t text;
begin
    foreach t in array array['vat_return', 'vat_return_line', 'vat_return_tax_line'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
end $$;
grant insert on core.vat_return, core.vat_return_line, core.vat_return_tax_line to cmd_post;
grant update (superseded_by_return_id, filing_reference, filed_at, filed_by, settled_document_id) on core.vat_return to cmd_post;
grant update (is_current) on core.vat_return_tax_line to cmd_post;
-- the settlement document is a journal document: the posting role already inserts documents and lines, takes numbers and moves the LEDGER head.
-- It now also moves the VAT_RETURN head.
drop policy if exists chain_head_post on core.chain_head;
create policy chain_head_post on core.chain_head as restrictive for update to cmd_post
    using (chain_type in ('LEDGER', 'VAT_RETURN')) with check (chain_type in ('LEDGER', 'VAT_RETURN'));

-- The L1 columns of a return never change. The S columns: filing once, supersession once, settlement while the return lives.
create or replace function core.guard_vat_return() returns trigger language plpgsql as $$
declare s constant text[] := array['superseded_by_return_id', 'filing_reference', 'filed_at', 'filed_by', 'settled_document_id'];
begin
    if (to_jsonb(new) - s) is distinct from (to_jsonb(old) - s) then
        raise exception 'vat_return: an L1 column cannot change' using errcode = '23000';
    end if;
    if old.filed_at is not null and (new.filing_reference is distinct from old.filing_reference or new.filed_at is distinct from old.filed_at
                                     or new.filed_by is distinct from old.filed_by) then
        raise exception 'VAT.ALREADY_FILED: a filing is recorded once' using errcode = '23000';
    end if;
    if old.superseded_by_return_id is not null and new.superseded_by_return_id is distinct from old.superseded_by_return_id then
        raise exception 'vat_return: a return is superseded once' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists vat_return_guard on core.vat_return;
create trigger vat_return_guard before update on core.vat_return for each row execute function core.guard_vat_return();

create or replace function core.guard_vat_return_tax_line() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - 'is_current') is distinct from (to_jsonb(old) - 'is_current') then
        raise exception 'vat_return_tax_line: only is_current changes' using errcode = '23000';
    end if;
    if new.is_current and not old.is_current then
        raise exception 'vat_return_tax_line: a line that is no longer current does not become current again' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists vat_return_tax_line_guard on core.vat_return_tax_line;
create trigger vat_return_tax_line_guard before update on core.vat_return_tax_line for each row execute function core.guard_vat_return_tax_line();

create or replace function core.guard_vat_return_line() returns trigger language plpgsql as $$
begin
    raise exception 'vat_return_line is append-only' using errcode = '23000';
end $$;
drop trigger if exists vat_return_line_guard on core.vat_return_line;
create trigger vat_return_line_guard before update on core.vat_return_line for each row execute function core.guard_vat_return_line();

-- The return chain (08, 6.6, 6.8): the head equals the newest return, a return links to its predecessor, sequence 1 starts at the genesis value
create or replace function core.check_vat_return_chain() returns trigger language plpgsql as $$
declare h core.chain_head%rowtype; max_seq bigint; max_hash bytea; expected_prev bytea;
begin
    select * into h from core.chain_head
     where tenant_id = new.tenant_id and company_id = new.company_id and chain_type = 'VAT_RETURN' and scope_key = '';
    if not found then
        raise exception 'no VAT_RETURN chain head for company %', new.company_id using errcode = '23514';
    end if;
    select chain_seq, row_hash into max_seq, max_hash from core.vat_return
     where tenant_id = new.tenant_id and company_id = new.company_id order by chain_seq desc limit 1;
    if h.last_seq <> max_seq or h.last_hash <> max_hash then
        raise exception 'VAT_RETURN chain head (seq %) does not match the newest return (seq %)', h.last_seq, max_seq using errcode = '23514';
    end if;
    if new.chain_seq = 1 then
        expected_prev := sha256(convert_to('genesis|' || new.tenant_id::text || '|' || new.company_id::text || '|VAT_RETURN|', 'UTF8'));
    else
        select row_hash into expected_prev from core.vat_return
         where tenant_id = new.tenant_id and company_id = new.company_id and chain_seq = new.chain_seq - 1;
    end if;
    if expected_prev is distinct from new.prev_hash then
        raise exception 'vat return % does not link to its predecessor in the chain', new.return_id using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists vat_return_chain on core.vat_return;
create constraint trigger vat_return_chain after insert on core.vat_return
    deferrable initially deferred for each row execute function core.check_vat_return_chain();

-- The tax_line_count and late_line_count of a return are what its tax line rows say (checked at commit)
create or replace function core.check_vat_return_counts() returns trigger language plpgsql as $$
declare r core.vat_return%rowtype; n int; l int;
begin
    select * into r from core.vat_return where tenant_id = new.tenant_id and company_id = new.company_id and return_id = new.return_id;
    select count(*), count(*) filter (where is_late) into n, l from core.vat_return_tax_line
     where tenant_id = r.tenant_id and company_id = r.company_id and return_id = r.return_id;
    if n <> r.tax_line_count or l <> r.late_line_count then
        raise exception 'vat return %: the counts (%, %) differ from its tax lines (%, %)', r.return_id, r.tax_line_count, r.late_line_count, n, l using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists vat_return_counts on core.vat_return;
create constraint trigger vat_return_counts after insert on core.vat_return
    deferrable initially deferred for each row execute function core.check_vat_return_counts();
drop trigger if exists vat_return_tax_line_counts on core.vat_return_tax_line;
create constraint trigger vat_return_tax_line_counts after insert on core.vat_return_tax_line
    deferrable initially deferred for each row execute function core.check_vat_return_counts();

insert into platform.schema_migration (version, description)
values ('0026', 'VAT returns: the snapshot of a return, its chain, the settlement line type and the registration of the role VAT_SETTLEMENT')
on conflict (version) do nothing;

-- ==================== 0027_tax_evidence.sql ====================
-- 0027 Tax evidence (08, 5.3): references that prove a tax line (customs declaration, proof of export, transport document, partner VAT check).
-- An evidence row is added by journal-documents:change-open-fields (entity type TAX_EVIDENCE) after posting, in every period status, and is never
-- changed or deleted. It is not part of any hash. Each field of a new row has its change_log row in the same transaction.

create table if not exists core.journal_line_tax_evidence (
    tenant_id      uuid not null,
    company_id     uuid not null,
    document_id    uuid not null,
    line_no        int not null,                      -- the line number of the tax line
    evidence_no    int not null check (evidence_no >= 1),
    evidence_type  core.code not null check (evidence_type in ('CUSTOMS_DECLARATION', 'PROOF_OF_EXPORT', 'TRANSPORT_DOCUMENT', 'PARTNER_VAT_CHECK', 'OTHER')),
    reference      varchar(100) not null,
    evidence_date  date,
    note           varchar(200),
    created_at     timestamptz not null default now(),
    primary key (tenant_id, company_id, document_id, line_no, evidence_no),
    foreign key (tenant_id, company_id, document_id, line_no) references core.journal_line_tax (tenant_id, company_id, document_id, line_no)
);

alter table core.journal_line_tax_evidence enable row level security;
alter table core.journal_line_tax_evidence force row level security;
do $$ begin
    if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = 'journal_line_tax_evidence' and policyname = 'tenant_isolation') then
        create policy tenant_isolation on core.journal_line_tax_evidence using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id());
    end if;
end $$;
revoke all on core.journal_line_tax_evidence from public;
grant select on core.journal_line_tax_evidence to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing;
grant insert on core.journal_line_tax_evidence to cmd_post;
drop trigger if exists journal_line_tax_evidence_append_only on core.journal_line_tax_evidence;
create trigger journal_line_tax_evidence_append_only before update or delete on core.journal_line_tax_evidence
    for each row execute function core.reject_change();
drop trigger if exists journal_line_tax_evidence_no_truncate on core.journal_line_tax_evidence;
create trigger journal_line_tax_evidence_no_truncate before truncate on core.journal_line_tax_evidence
    for each statement execute function core.reject_change();

-- The next number of the tax line, and a change_log row of this transaction for the row (the L2 rule of 0013)
create or replace function core.guard_journal_line_tax_evidence() returns trigger language plpgsql as $$
declare v_max int;
begin
    select coalesce(max(evidence_no), 0) into v_max from core.journal_line_tax_evidence
     where tenant_id = new.tenant_id and company_id = new.company_id and document_id = new.document_id and line_no = new.line_no;
    if new.evidence_no <> v_max + 1 then
        raise exception 'journal_line_tax_evidence: the next evidence_no of the tax line is %', v_max + 1 using errcode = '23514';
    end if;
    if not exists (select 1 from core.change_log c
                    where c.tenant_id = new.tenant_id and c.company_id = new.company_id and c.document_id = new.document_id and c.line_no = new.line_no
                      and c.entity_type = 'TAX_EVIDENCE' and c.sub_key = new.evidence_no::text and c.field_name = 'reference'
                      and c.new_value = new.reference and c.changed_at = transaction_timestamp()) then
        raise exception 'journal_line_tax_evidence: a row is added only with a change_log row in this transaction' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists journal_line_tax_evidence_guard on core.journal_line_tax_evidence;
create trigger journal_line_tax_evidence_guard before insert on core.journal_line_tax_evidence
    for each row execute function core.guard_journal_line_tax_evidence();

-- Evidence is added in a hard-closed period too (08, 5.3, a controlled exception to L3): the log row says so
do $$
declare c record;
begin
    for c in select conname from pg_constraint where conrelid = 'core.change_log'::regclass and contype = 'c' and pg_get_constraintdef(oid) like '%period_status%' loop
        execute format('alter table core.change_log drop constraint %I', c.conname);
    end loop;
    alter table core.change_log add constraint change_log_period_status_check check (period_status in ('OPEN', 'SOFT_CLOSED', 'HARD_CLOSED', 'NONE'));
    alter table core.change_log add constraint change_log_lock_class_period_check check (
           (lock_class = 'L2' and reason_code <> 'SYSTEM' and (period_status in ('OPEN', 'SOFT_CLOSED') or (period_status = 'HARD_CLOSED' and entity_type = 'TAX_EVIDENCE')))
        or (lock_class = 'L1*' and period_status = 'NONE' and reason_code = 'SYSTEM' and entity_type = 'LEGAL_SNAPSHOT'));
end $$;

insert into platform.schema_migration (version, description)
values ('0027', 'tax evidence of a tax line, added by change-open-fields in every period status')
on conflict (version) do nothing;

-- ==================== 0028_applied_config_package.sql ====================
-- 0028 The record of a package apply (18, 7.1, 07, 10.2): one row per apply of a package to a company and one row per object that the apply created or
-- skipped. Insert-only: the record is the audit trail from an object to the package item it came from, and what a later version may extend.
-- Written by the platform operation that applies a package (the migration role), read by every command role.

create table if not exists core.applied_config_package (
    tenant_id        uuid not null,
    applied_id       uuid not null default gen_random_uuid(),
    company_id       uuid not null,
    package_code     core.code not null,
    package_version  varchar(30) not null,
    country_code     char(2) not null references platform.ref_country (country_code),
    kind             core.code not null check (kind in ('STANDARD', 'REGIME', 'COUNTRY')),
    state            core.code not null check (state in ('DRAFT', 'REVIEWED', 'RELEASED', 'DEPRECATED')),
    manifest_digest  varchar(64) not null,       -- SHA-256 over package.json and the core files in fixed order
    inputs_digest    varchar(64) not null,       -- the inputs are recorded by digest, never as content (18, 4.3)
    requires_snapshot varchar(500),              -- the packages that were read besides this one: code and version
    scope            core.code not null default 'VAT' check (scope in ('VAT')),   -- which content was applied: the VAT content only, so far
    item_count       int not null check (item_count >= 0),
    created_count    int not null check (created_count >= 0),
    applied_at       timestamptz not null default now(),
    applied_by       varchar(100) not null,
    primary key (tenant_id, applied_id),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id)
);
create index if not exists applied_config_package_company on core.applied_config_package (tenant_id, company_id, applied_at);

create table if not exists core.applied_config_package_item (
    tenant_id    uuid not null,
    applied_id   uuid not null,
    item_no      int not null check (item_no >= 1),
    item_id      varchar(100) not null,            -- the stable id of the package item, the key of its verification record
    entity_type  core.code not null,
    entity_id    varchar(100),                      -- the id of the object, where the command returned one
    action       core.code not null check (action in ('CREATED', 'VERSIONED', 'SKIPPED_EXISTS', 'SKIPPED_MODIFIED', 'SKIPPED_NOT_SELECTED')),
    primary key (tenant_id, applied_id, item_no),
    foreign key (tenant_id, applied_id) references core.applied_config_package (tenant_id, applied_id)
);

do $$
declare t text;
begin
    foreach t in array array['applied_config_package', 'applied_config_package_item'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing', t);
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update or delete on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_change()', t || '_no_truncate', t);
    end loop;
end $$;

insert into platform.schema_migration (version, description)
values ('0028', 'the record of a package apply and its items')
on conflict (version) do nothing;

-- ==================== 0029_closing.sql ====================
-- 0029 revaluation, year-end and anchors (05, 02 9.5): the closing command role, the lock function for chain heads (F-IMPL-13), chain_anchor and the three
-- tables of a revaluation run. The closing role posts the REVALUATION, REVAL_REVERSAL and YEAR_END documents and, for year-end, changes the status of the
-- closing period and the year with the period events. Hashes are computed by the application (ADR-211), SQL checks the links.

-- ---------------------------------------------------------------------------------------------------------
-- The closing command role. Like the clearing role it is not a member of cmd_post or cmd_period (their restrictive policies of 0006 would both apply).
-- It moves the LEDGER head (its documents) and the PERIOD_EVENT head (year-end), and locks the other heads through core.lock_chain_heads.
-- ---------------------------------------------------------------------------------------------------------
do $$ begin
    if not exists (select 1 from pg_roles where rolname = 'cmd_closing') then
        create role cmd_closing nologin;
    end if;
end $$;
grant cmd_closing to core_app;
do $$ begin
    if exists (select 1 from pg_roles where rolname = 'postgres') then
        grant cmd_closing to postgres;
    end if;
end $$;
grant usage on schema platform, core to cmd_closing;

-- ---------------------------------------------------------------------------------------------------------
-- The status guard of 0006 read new.period_no also for fiscal_year, which has no such column, so no status change of a year could ever pass
-- (found when year-end:close first changed one). Same checks, with the period_no test only on fiscal_period.
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.guard_period_status() returns trigger language plpgsql as $$
declare ev core.period_event%rowtype; latest bigint;
begin
    if tg_table_name = 'fiscal_period' then
        if (to_jsonb(new) - array['status', 'last_event_id']) is distinct from (to_jsonb(old) - array['status', 'last_event_id']) then
            raise exception 'fiscal_period: an L1 column cannot change' using errcode = '23000';
        end if;
    else
        if (to_jsonb(new) - array['status', 'last_event_id', 'year_end_document_id'])
           is distinct from (to_jsonb(old) - array['status', 'last_event_id', 'year_end_document_id']) then
            raise exception 'fiscal_year: an L1 column cannot change' using errcode = '23000';
        end if;
    end if;
    if new.status is distinct from old.status or new.last_event_id is distinct from old.last_event_id then
        select * into ev from core.period_event where tenant_id = new.tenant_id and event_id = new.last_event_id;
        if not found then
            raise exception '%: status change without a period_event', tg_table_name using errcode = '23000';
        end if;
        select max(event_seq) into latest from core.period_event where tenant_id = new.tenant_id and company_id = new.company_id;
        if ev.company_id <> new.company_id or ev.fiscal_year <> new.fiscal_year or ev.to_status <> new.status or ev.event_seq <> latest then
            raise exception '%: the period_event does not match the status change', tg_table_name using errcode = '23000';
        end if;
        if tg_table_name = 'fiscal_period' then
            if ev.period_no is distinct from (to_jsonb(new) ->> 'period_no')::int then
                raise exception 'fiscal_period: the period_event does not match the status change' using errcode = '23000';
            end if;
        end if;
    end if;
    return new;
end $$;

-- ---------------------------------------------------------------------------------------------------------
-- chain_anchor (02, 9.5)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.chain_anchor (
    tenant_id        uuid not null,
    anchor_id        uuid not null default gen_random_uuid(),
    company_id       uuid not null,
    chain_type       core.code not null check (chain_type in ('LEDGER', 'CLEARING', 'PERIOD_EVENT', 'VAT_RETURN', 'STOCK', 'FULFILMENT')),
    scope_key        varchar(50) not null,
    chain_seq        bigint not null check (chain_seq >= 0),
    row_hash         core.hash32 not null,
    anchored_at      timestamptz not null,
    anchor_digest    core.hash32 not null,
    anchor_state     core.code not null default 'PENDING' check (anchor_state in ('PENDING', 'STAMPED')),   -- S
    timestamp_token  bytea,                                                                                  -- S
    tsa_id           varchar(100),                                                                           -- S
    stamped_at       timestamptz,                                                                            -- S
    anchor_ref       varchar(200),                                                                           -- S
    primary key (tenant_id, anchor_id),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    check ((anchor_state = 'STAMPED') = (timestamp_token is not null and tsa_id is not null and stamped_at is not null))
);
create index if not exists chain_anchor_chain on core.chain_anchor (tenant_id, company_id, chain_type, scope_key, chain_seq);

-- The S columns change once, PENDING to STAMPED, and nothing else changes (02, 10). No role has the update grant yet: the job that stamps comes later.
create or replace function core.guard_chain_anchor() returns trigger language plpgsql as $$
begin
    if tg_op = 'DELETE' then
        raise exception 'core.chain_anchor has no hard delete (ADR-073)' using errcode = '23000';
    end if;
    if (to_jsonb(new) - array['anchor_state', 'timestamp_token', 'tsa_id', 'stamped_at', 'anchor_ref'])
       is distinct from (to_jsonb(old) - array['anchor_state', 'timestamp_token', 'tsa_id', 'stamped_at', 'anchor_ref']) then
        raise exception 'chain_anchor: an L1 column cannot change' using errcode = '23000';
    end if;
    if not (old.anchor_state = 'PENDING' and new.anchor_state = 'STAMPED') then
        raise exception 'chain_anchor: the state changes once, from PENDING to STAMPED' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists chain_anchor_guard on core.chain_anchor;
create trigger chain_anchor_guard before update or delete on core.chain_anchor
    for each row execute function core.guard_chain_anchor();
drop trigger if exists chain_anchor_no_truncate on core.chain_anchor;
create trigger chain_anchor_no_truncate before truncate on core.chain_anchor
    for each statement execute function core.reject_delete();

-- ---------------------------------------------------------------------------------------------------------
-- revaluation_run, revaluation_run_rate, revaluation_run_item (05, 3.5)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.revaluation_run (
    tenant_id            uuid not null,
    company_id           uuid not null,
    run_id               uuid not null default gen_random_uuid(),
    fiscal_year          int not null,
    fiscal_period        int not null,
    valuation_date       date not null,
    run_no               int not null check (run_no >= 1),
    supersedes_run_id    uuid,
    status               core.code not null default 'ACTIVE' check (status in ('ACTIVE', 'SUPERSEDED')),   -- S
    superseded_by_run_id uuid,                                                                             -- S
    document_id          uuid,
    reversal_document_id uuid,
    item_count           int not null check (item_count >= 0),
    items_digest         core.hash32 not null,
    run_at               timestamptz not null,
    run_by               varchar(100) not null,
    correlation_id       varchar(100) not null,
    idempotency_key      varchar(100) not null,
    primary key (tenant_id, company_id, run_id),
    unique (tenant_id, idempotency_key),
    foreign key (tenant_id, company_id, fiscal_year, fiscal_period) references core.fiscal_period (tenant_id, company_id, fiscal_year, period_no),
    foreign key (tenant_id, company_id, document_id) references core.journal_document (tenant_id, company_id, document_id),
    foreign key (tenant_id, company_id, reversal_document_id) references core.journal_document (tenant_id, company_id, document_id),
    foreign key (tenant_id, company_id, supersedes_run_id) references core.revaluation_run (tenant_id, company_id, run_id),
    -- The old run is set SUPERSEDED before the new row exists (05, 3.6, step 0), so this key is checked at commit
    foreign key (tenant_id, company_id, superseded_by_run_id) references core.revaluation_run (tenant_id, company_id, run_id) deferrable initially deferred,
    check ((status = 'SUPERSEDED') = (superseded_by_run_id is not null)),
    check ((document_id is null) = (reversal_document_id is null))
);
create unique index if not exists revaluation_run_active on core.revaluation_run (tenant_id, company_id, fiscal_year, fiscal_period) where status = 'ACTIVE';

create table if not exists core.revaluation_run_rate (
    tenant_id     uuid not null,
    company_id    uuid not null,
    run_id        uuid not null,
    from_currency char(3) not null references platform.ref_currency (currency_code),
    to_currency   char(3) not null references platform.ref_currency (currency_code),
    rate          core.rate not null check (rate > 0),
    rate_date     date not null,
    primary key (tenant_id, company_id, run_id, from_currency, to_currency),
    foreign key (tenant_id, company_id, run_id) references core.revaluation_run (tenant_id, company_id, run_id)
);

create table if not exists core.revaluation_run_item (
    tenant_id              uuid not null,
    company_id             uuid not null,
    run_id                 uuid not null,
    item_no                int not null check (item_no >= 1),
    basis_type             core.code not null check (basis_type in ('OPEN_ITEM', 'ACCOUNT_BALANCE')),
    account_id             uuid not null,
    partner_id             uuid,
    ic_counterpart_company_id uuid,
    currency_tc            char(3) not null references platform.ref_currency (currency_code),
    open_item_document_id  uuid,
    open_item_line_no      int,
    remaining_tc           core.amt not null,
    carried_lc             core.amt not null,
    carried_gc             core.amt not null,
    carried_rc             core.amt,
    revalued_lc            core.amt not null,
    revalued_gc            core.amt not null,
    revalued_rc            core.amt,
    adjustment_lc          core.amt not null,
    adjustment_gc          core.amt not null,
    adjustment_rc          core.amt,
    adjustment_line_no     int,
    primary key (tenant_id, company_id, run_id, item_no),
    foreign key (tenant_id, company_id, run_id) references core.revaluation_run (tenant_id, company_id, run_id),
    foreign key (tenant_id, company_id, account_id) references core.gl_account (tenant_id, company_id, account_id),
    check ((basis_type = 'OPEN_ITEM') = (open_item_document_id is not null)),
    check ((open_item_document_id is null) = (open_item_line_no is null))
);
create index if not exists revaluation_run_item_open_item on core.revaluation_run_item (tenant_id, company_id, open_item_document_id, open_item_line_no);
create index if not exists revaluation_run_item_partner on core.revaluation_run_item (tenant_id, company_id, partner_id, run_id);

-- S columns of a run (05, 6): ACTIVE to SUPERSEDED once, with the id of the new run. Nothing else changes.
create or replace function core.guard_revaluation_run() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - array['status', 'superseded_by_run_id']) is distinct from (to_jsonb(old) - array['status', 'superseded_by_run_id']) then
        raise exception 'revaluation_run: an L1 column cannot change' using errcode = '23000';
    end if;
    if not (old.status = 'ACTIVE' and new.status = 'SUPERSEDED') then
        raise exception 'revaluation_run: the status changes once, from ACTIVE to SUPERSEDED' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists revaluation_run_guard on core.revaluation_run;
create trigger revaluation_run_guard before update on core.revaluation_run
    for each row execute function core.guard_revaluation_run();

do $$
declare t text;
begin
    foreach t in array array['chain_anchor', 'revaluation_run', 'revaluation_run_rate', 'revaluation_run_item'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_closing', t);
    end loop;
    foreach t in array array['revaluation_run', 'revaluation_run_rate', 'revaluation_run_item'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
    foreach t in array array['revaluation_run_rate', 'revaluation_run_item'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
    end loop;
end $$;

-- ---------------------------------------------------------------------------------------------------------
-- Grants. The closing role: documents, lines, dimensions, snapshot, number, LEDGER and PERIOD_EVENT heads, period events, the period and year
-- status, anchors, the run tables. The period role writes anchor requests at a hard-close.
-- ---------------------------------------------------------------------------------------------------------
grant select on all tables in schema core to cmd_closing;
grant select on all tables in schema platform to cmd_closing;
revoke all on core.business_partner_pii from cmd_closing;   -- the closing role posts no partner document (F-IMPL-32)
grant insert on core.journal_document, core.journal_line, core.journal_line_dimension, core.document_legal_snapshot, core.command_log,
      core.command_log_result, core.outbox_event, core.chain_head, core.period_event, core.chain_anchor,
      core.revaluation_run, core.revaluation_run_rate, core.revaluation_run_item to cmd_closing;
grant update (status, reversed_by_document_id) on core.journal_document to cmd_closing;
grant update (last_number, updated_at) on core.number_range_counter to cmd_closing;
grant update (last_seq, last_hash, hash_version, updated_at) on core.chain_head to cmd_closing;
grant update (last_position) on core.outbox_head to cmd_closing;
grant update (status, last_event_id) on core.fiscal_period to cmd_closing;
grant update (status, year_end_document_id, last_event_id) on core.fiscal_year to cmd_closing;
grant update (status, superseded_by_run_id) on core.revaluation_run to cmd_closing;
grant update (first_used_at) on core.exchange_rate to cmd_closing;   -- a closing rate that a run used never changes (ADR-019)
grant insert on core.chain_anchor to cmd_period;

drop policy if exists chain_head_closing on core.chain_head;
create policy chain_head_closing on core.chain_head as restrictive for update to cmd_closing
    using (chain_type in ('LEDGER', 'PERIOD_EVENT')) with check (chain_type in ('LEDGER', 'PERIOD_EVENT'));

-- ---------------------------------------------------------------------------------------------------------
-- Locking the heads that a command does not move (F-IMPL-13, decided 2026-11-11: a read-only lock function). A command role may lock
-- only its own chain (0006), so hard-close and year-end take the LEDGER and CLEARING heads through these functions. They lock and return
-- nothing and are owned by the migration role, so the restrictive policies do not apply inside them. They read the tenant of the transaction.
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.lock_chain_heads(p_company_id uuid) returns void language plpgsql security definer set search_path = core, pg_temp as $$
begin
    -- 04, 6.3: LEDGER, then CLEARING. A company without a head has nothing to lock.
    perform 1 from core.chain_head h
     where h.tenant_id = core.current_tenant_id() and h.company_id = p_company_id and h.chain_type = 'LEDGER'
     order by h.scope_key for update;
    perform 1 from core.chain_head h
     where h.tenant_id = core.current_tenant_id() and h.company_id = p_company_id and h.chain_type = 'CLEARING'
     order by h.scope_key for update;
end $$;

create or replace function core.lock_anchor_heads(p_company_id uuid) returns void language plpgsql security definer set search_path = core, pg_temp as $$
begin
    -- after the PERIOD_EVENT head: the heads that anchors read, in share mode (02, 9.5)
    perform 1 from core.chain_head h
     where h.tenant_id = core.current_tenant_id() and h.company_id = p_company_id and h.chain_type in ('VAT_RETURN', 'STOCK', 'FULFILMENT')
     order by h.chain_type, h.scope_key for share;
end $$;

revoke all on function core.lock_chain_heads(uuid), core.lock_anchor_heads(uuid) from public;
grant execute on function core.lock_chain_heads(uuid), core.lock_anchor_heads(uuid) to cmd_period, cmd_closing;

insert into platform.schema_migration (version, description)
values ('0029', 'revaluation, year-end and anchors: the closing role, the head lock functions, chain_anchor and the revaluation run tables')
on conflict (version) do nothing;

-- ==================== 0030_event_feed.sql ====================
-- 0030 the event feed (15, 3.1, 3.3, 3.4, 5): app registrations, their subscriptions, their consumer offsets, the settings of the purge and the purge mark.
-- The registry is configuration (cmd_config writes it, with master_change_log rows and audit events). An offset moves forward by an ack and backward only by
-- the rewind command. The purge of app events is a job of the retention role (15, 5.4). Namespaces and extension attributes (15, 3.2, 3.5) are not built.

alter table core.tenant_setting add column if not exists outbox_app_event_retention_days int not null default 30 check (outbox_app_event_retention_days >= 1);
alter table core.tenant_setting add column if not exists outbox_consumer_max_lag_days int not null default 90 check (outbox_consumer_max_lag_days >= 1);

create table if not exists core.app_registration (
    tenant_id     uuid not null,
    app_id        uuid not null default gen_random_uuid(),
    app_code      core.code not null,
    name          varchar(100) not null,
    active        boolean not null default true,
    company_scope jsonb,                                  -- null = all companies, else a list of company ids
    row_version   int not null default 1,
    created_at    timestamptz not null default now(),
    primary key (tenant_id, app_id),
    unique (tenant_id, app_code),
    foreign key (tenant_id) references platform.tenant (tenant_id),
    check (company_scope is null or jsonb_typeof(company_scope) = 'array'),
    check (app_code = lower(app_code) and app_code <> 'core')
);

create table if not exists core.app_event_subscription (
    tenant_id  uuid not null,
    app_id     uuid not null,
    event_type varchar(100) not null,                     -- an exact type or a family ending in .*
    primary key (tenant_id, app_id, event_type),
    foreign key (tenant_id, app_id) references core.app_registration (tenant_id, app_id)
);

create table if not exists core.app_consumer_offset (
    tenant_id     uuid not null,
    app_id        uuid not null,
    consumer_id   core.code not null,
    last_position bigint not null check (last_position >= 0),      -- S
    updated_at    timestamptz not null default now(),
    primary key (tenant_id, app_id, consumer_id),
    foreign key (tenant_id, app_id) references core.app_registration (tenant_id, app_id)
);

-- What the purge has removed: a consumer whose position lies below it has missed events and must resynchronise (15, 5.4, EVENT.POSITION_EXPIRED).
create table if not exists core.outbox_purge_state (
    tenant_id     uuid not null,
    purged_through bigint not null check (purged_through >= 0),
    purged_at     timestamptz not null default now(),
    primary key (tenant_id),
    foreign key (tenant_id) references platform.tenant (tenant_id)
);

create or replace function core.guard_app_registration() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - array['name', 'active', 'company_scope', 'row_version']) is distinct from (to_jsonb(old) - array['name', 'active', 'company_scope', 'row_version']) then
        raise exception 'app_registration: the code and the identity of an app never change' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists app_registration_guard on core.app_registration;
create trigger app_registration_guard before update on core.app_registration
    for each row execute function core.guard_app_registration();

-- An offset moves forward. A move backward is allowed only inside the rewind command, which says so for its transaction (a backstop, not an access rule).
create or replace function core.guard_app_consumer_offset() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - array['last_position', 'updated_at']) is distinct from (to_jsonb(old) - array['last_position', 'updated_at']) then
        raise exception 'app_consumer_offset: the key never changes' using errcode = '23000';
    end if;
    if new.last_position < old.last_position and coalesce(current_setting('app.allow_rewind', true), '') <> 'on' then
        raise exception 'app_consumer_offset: an offset moves forward, a rewind is its own command' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists app_consumer_offset_guard on core.app_consumer_offset;
create trigger app_consumer_offset_guard before update on core.app_consumer_offset
    for each row execute function core.guard_app_consumer_offset();

do $$
declare t text;
begin
    foreach t in array array['app_registration', 'app_event_subscription', 'app_consumer_offset', 'outbox_purge_state'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_closing, cmd_retention', t);
    end loop;
    foreach t in array array['app_registration', 'app_consumer_offset', 'outbox_purge_state'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
end $$;

-- The configuration role writes the registry and the offsets (an ack and a rewind are configuration of the consumer, not ledger writes). A subscription set is
-- replaced as a whole, so the subscription rows may be deleted. The retention role writes the purge mark.
grant insert on core.app_registration, core.app_event_subscription, core.app_consumer_offset to cmd_config;
grant update (name, active, company_scope, row_version) on core.app_registration to cmd_config;
grant update (last_position, updated_at) on core.app_consumer_offset to cmd_config;
grant delete on core.app_event_subscription to cmd_config;
grant insert, update on core.outbox_purge_state to cmd_retention;
grant select on core.tenant_setting to cmd_retention;

insert into platform.schema_migration (version, description)
values ('0030', 'the event feed: apps, subscriptions, consumer offsets, the purge settings and mark')
on conflict (version) do nothing;

-- ==================== 0031_signed_package_record.sql ====================
-- 0031 The record of a package apply keeps what proves where the package came from (20, 11, ADR-217): the SHA-256 of the signed archive, the id of the key that
-- signed it and the SHA-256 of the signing manifest. Null for an apply from a directory, which only a non-PRODUCTION tenant accepts.

alter table core.applied_config_package add column if not exists archive_sha256 varchar(64);
alter table core.applied_config_package add column if not exists signer_key_id varchar(100);
alter table core.applied_config_package add column if not exists signing_manifest_sha256 varchar(64);

insert into platform.schema_migration (version, description)
values ('0031', 'the archive digest, the signer key and the signing manifest digest in the record of a package apply')
on conflict (version) do nothing;

-- ==================== 0032_migration_batches.sql ====================
-- 0032 migration batches (13): the batch, its control totals, its staged records, its reconciliation runs and its commit chunks, the migration command role and the
-- link from a document to its batch. First slice: the opening balances and the open items of the general ledger. History, stock, orders and the legacy tax summary
-- are not built and have no table here (legacy_id_map and legacy_tax_summary come with them).

do $$ begin
    if not exists (select 1 from pg_roles where rolname = 'cmd_migration') then
        create role cmd_migration nologin;
    end if;
end $$;
grant cmd_migration to core_app;
do $$ begin
    if exists (select 1 from pg_roles where rolname = 'postgres') then
        grant cmd_migration to postgres;
    end if;
end $$;
grant usage on schema platform, core to cmd_migration;

alter table core.tenant_setting add column if not exists migration_commit_chunk_documents int not null default 20000 check (migration_commit_chunk_documents >= 1);
alter table core.tenant_setting add column if not exists migration_document_max_lines int not null default 5000 check (migration_document_max_lines >= 2);

create table if not exists core.migration_batch (
    tenant_id           uuid not null,
    batch_id            uuid not null default gen_random_uuid(),
    company_id          uuid not null,
    cutover_date        date not null,
    source_system       core.code not null,
    status              core.code not null default 'OPEN'
                        check (status in ('OPEN', 'VALIDATED', 'RECONCILED', 'COMMITTING', 'COMMITTED', 'SEALED', 'ABORTED', 'ROLLED_BACK')),   -- S
    opened_by           varchar(100) not null,
    opened_at           timestamptz not null default now(),
    committed_at        timestamptz,                  -- S
    committed_by        varchar(100),                 -- S
    sealed_at           timestamptz,                  -- S
    sealed_by           varchar(100),                 -- S
    accepted_reconciliation_id uuid,                  -- S
    correlation_id      varchar(100) not null,
    idempotency_key     varchar(100) not null,
    row_version         int not null default 1,
    primary key (tenant_id, batch_id),
    unique (tenant_id, idempotency_key),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id)
);
-- one batch per company that is not ABORTED and not ROLLED_BACK (D6)
create unique index if not exists migration_batch_active on core.migration_batch (tenant_id, company_id) where status not in ('ABORTED', 'ROLLED_BACK');

create table if not exists core.migration_control_total (
    tenant_id     uuid not null,
    batch_id      uuid not null,
    control_no    int not null check (control_no >= 1),
    control_kind  core.code not null check (control_kind in ('TB_BY_ACCOUNT', 'PL_YTD_BY_ACCOUNT', 'HISTORY_PL_BY_PERIOD_ACCOUNT', 'OPEN_ITEMS_BY_ACCOUNT', 'STOCK_VALUE_BY_ACCOUNT',
                                                           'STOCK_QTY_BY_ITEM', 'OPEN_ORDER_LINES', 'DELIVERED_NOT_INVOICED', 'RECEIVED_NOT_INVOICED')),
    key_1         varchar(100),
    key_2         varchar(100),
    amount_lc     core.amt,
    amount_gc     core.amt,
    amount_rc     core.amt,
    source_report_ref varchar(200),
    declared_at   timestamptz not null default now(),
    declared_by   varchar(100) not null,
    primary key (tenant_id, batch_id, control_no),
    foreign key (tenant_id, batch_id) references core.migration_batch (tenant_id, batch_id)
);

create table if not exists core.migration_record (
    tenant_id      uuid not null,
    batch_id       uuid not null,
    record_no      bigint not null check (record_no >= 1),
    record_type    core.code not null,
    legacy_ref     varchar(100) not null,
    payload        jsonb not null,
    payload_digest core.hash32 not null,
    status         core.code not null check (status in ('RECEIVED', 'VALID', 'INVALID')),
    errors         jsonb,
    received_at    timestamptz not null default now(),
    received_by    varchar(100) not null,
    superseded     boolean not null default false,        -- S
    primary key (tenant_id, batch_id, record_no),
    foreign key (tenant_id, batch_id) references core.migration_batch (tenant_id, batch_id)
);
create index if not exists migration_record_ref on core.migration_record (tenant_id, batch_id, record_type, legacy_ref, record_no);

create table if not exists core.migration_reconciliation (
    tenant_id         uuid not null,
    batch_id          uuid not null,
    reconciliation_id uuid not null,
    check_no          int not null check (check_no >= 1),
    check_code        core.code not null,
    key               varchar(100),
    declared_lc       core.amt, declared_gc core.amt, declared_rc core.amt,
    computed_lc       core.amt, computed_gc core.amt, computed_rc core.amt,
    difference_lc     core.amt, difference_gc core.amt, difference_rc core.amt,
    result            core.code not null check (result in ('PASS', 'FAIL', 'WARNING')),
    detail            varchar(500),
    run_at            timestamptz not null default now(),
    run_by            varchar(100) not null,
    primary key (tenant_id, batch_id, reconciliation_id, check_no),
    foreign key (tenant_id, batch_id) references core.migration_batch (tenant_id, batch_id)
);

create table if not exists core.migration_commit_chunk (
    tenant_id      uuid not null,
    batch_id       uuid not null,
    chunk_no       int not null check (chunk_no >= 1),
    area           core.code not null check (area in ('HISTORY', 'OPENING_GL', 'OPEN_ITEMS', 'STOCK', 'ORDERS', 'FULFILMENT', 'RESERVATIONS', 'LEGACY_TAX')),
    document_count int not null default 0,
    status         core.code not null default 'PENDING' check (status in ('PENDING', 'DONE', 'FAILED')),   -- S
    failure_codes  varchar(500),
    started_at     timestamptz,
    completed_at   timestamptz,
    primary key (tenant_id, batch_id, chunk_no),
    foreign key (tenant_id, batch_id) references core.migration_batch (tenant_id, batch_id)
);

-- A migration document knows its batch, and only a migration document does (02, 3, X5).
do $$ begin
    if not exists (select 1 from pg_constraint where conname = 'journal_document_migration_batch_fk') then
        alter table core.journal_document add constraint journal_document_migration_batch_fk
            foreign key (tenant_id, migration_batch_id) references core.migration_batch (tenant_id, batch_id);
        alter table core.journal_document add constraint journal_document_migration_origin_check
            check ((origin = 'MIGRATION') = (migration_batch_id is not null));
    end if;
end $$;

-- The S columns of a batch move forward along the statuses of 13, 3.1. Nothing else changes.
create or replace function core.guard_migration_batch() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - array['status', 'committed_at', 'committed_by', 'sealed_at', 'sealed_by', 'accepted_reconciliation_id', 'row_version'])
       is distinct from (to_jsonb(old) - array['status', 'committed_at', 'committed_by', 'sealed_at', 'sealed_by', 'accepted_reconciliation_id', 'row_version']) then
        raise exception 'migration_batch: an L1 column cannot change' using errcode = '23000';
    end if;
    if new.status is distinct from old.status and not (
        (old.status = 'OPEN' and new.status in ('VALIDATED', 'RECONCILED', 'ABORTED')) or
        (old.status = 'VALIDATED' and new.status in ('OPEN', 'RECONCILED', 'ABORTED')) or
        (old.status = 'RECONCILED' and new.status in ('OPEN', 'VALIDATED', 'COMMITTING', 'ABORTED')) or
        (old.status = 'COMMITTING' and new.status in ('COMMITTED', 'ABORTED', 'ROLLED_BACK')) or
        (old.status = 'COMMITTED' and new.status in ('SEALED', 'ROLLED_BACK'))) then
        raise exception 'migration_batch: the status cannot change from % to %', old.status, new.status using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists migration_batch_guard on core.migration_batch;
create trigger migration_batch_guard before update on core.migration_batch
    for each row execute function core.guard_migration_batch();

-- A staged record is replaced by a later one of the same type and legacy_ref: only the S column superseded changes.
create or replace function core.guard_migration_record() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - 'superseded') is distinct from (to_jsonb(old) - 'superseded') or (old.superseded and not new.superseded) then
        raise exception 'migration_record: only superseded changes, and only to true' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists migration_record_guard on core.migration_record;
create trigger migration_record_guard before update on core.migration_record
    for each row execute function core.guard_migration_record();

do $$
declare t text;
begin
    foreach t in array array['migration_batch', 'migration_control_total', 'migration_record', 'migration_reconciliation', 'migration_commit_chunk'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_closing, cmd_retention, cmd_migration', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
    foreach t in array array['migration_control_total', 'migration_reconciliation'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
    end loop;
end $$;

-- The migration role: its own tables, documents with their lines and open item rows, the number, the LEDGER head, the outbox and the anchor requests.
grant select on all tables in schema core to cmd_migration;
grant select on all tables in schema platform to cmd_migration;
revoke all on core.business_partner_pii from cmd_migration;
grant insert on core.migration_batch, core.migration_control_total, core.migration_record, core.migration_reconciliation, core.migration_commit_chunk,
      core.journal_document, core.journal_line, core.journal_line_open_item, core.document_legal_snapshot, core.command_log, core.command_log_result,
      core.outbox_event, core.chain_head, core.chain_anchor to cmd_migration;
grant update (status, committed_at, committed_by, sealed_at, sealed_by, accepted_reconciliation_id, row_version) on core.migration_batch to cmd_migration;
grant update (superseded) on core.migration_record to cmd_migration;
grant update (status, failure_codes, document_count, started_at, completed_at) on core.migration_commit_chunk to cmd_migration;
grant update (last_number, updated_at) on core.number_range_counter to cmd_migration;
grant update (last_seq, last_hash, hash_version, updated_at) on core.chain_head to cmd_migration;
grant update (last_position) on core.outbox_head to cmd_migration;
grant update (last_event_id) on core.fiscal_period, core.fiscal_year to cmd_migration;   -- a share lock on the period rows needs one column (0007)

drop policy if exists chain_head_migration on core.chain_head;
create policy chain_head_migration on core.chain_head as restrictive for update to cmd_migration
    using (chain_type = 'LEDGER') with check (chain_type = 'LEDGER');

insert into platform.schema_migration (version, description)
values ('0032', 'migration batches: batch, control totals, staged records, reconciliation, commit chunks, the migration role')
on conflict (version) do nothing;

-- ==================== 0033_read_access_log.sql ====================
-- 0033 read_access_log (09, 5.2): the log of the reads that return personal data. Insert-only, written in the transaction of the read by the read role,
-- so a response is never returned without its log row. It holds only ids, so the anonymisation of a partner does not touch it. It is not part of a hash chain
-- (operational audit) and a read writes no outbox event (A6). The one DELETE the system performs on it is the retention job's (12, 4.6), under cmd_retention.
-- Not here: the setting read_log_retention_days (Q6) and the job that purges and that writes access.summary, the search column of 2.4.1.

create table if not exists core.read_access_log (
    tenant_id      uuid not null references platform.tenant (tenant_id),
    read_id        uuid not null default gen_random_uuid(),
    read_at        timestamptz not null default now(),
    actor          varchar(100) not null,
    operation      core.code not null,
    company_id     uuid,
    partner_id     uuid,
    partner_count  int check (partner_count >= 0),
    export_job_id  uuid,
    document_id    uuid,
    field_group    core.code not null check (field_group in (
        'PII_IDENTITY', 'PII_ADDRESS', 'PII_CONTACT', 'PII_BANK', 'PII_TAX_ID', 'PII_CREDIT', 'ORDER_ADDRESS', 'SEARCH', 'PII_EXTENSION', 'LEGAL_SNAPSHOT')),
    purpose_code   core.code,
    correlation_id varchar(100) not null,
    result_position int check (result_position >= 1),
    primary key (tenant_id, read_id),
    -- an export job logs one row per job and field group, never per partner (5.2): no partner, a partner count, no result position
    check (export_job_id is null or (partner_id is null and partner_count is not null and result_position is null)),
    check (partner_count is null or export_job_id is not null),
    -- the legal snapshot of a document names the document
    check ((field_group = 'LEGAL_SNAPSHOT') = (document_id is not null))
);
create index if not exists read_access_log_partner on core.read_access_log (tenant_id, partner_id, read_at);
create index if not exists read_access_log_actor on core.read_access_log (tenant_id, actor, read_at);
create index if not exists read_access_log_export on core.read_access_log (tenant_id, export_job_id);

alter table core.read_access_log enable row level security;
alter table core.read_access_log force row level security;
do $$ begin
    if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = 'read_access_log' and policyname = 'tenant_isolation') then
        create policy tenant_isolation on core.read_access_log
            using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id());
    end if;
end $$;
revoke all on core.read_access_log from public;
grant select, insert on core.read_access_log to cmd_read;
grant select, delete on core.read_access_log to cmd_retention;

create or replace function core.guard_read_access_log() returns trigger language plpgsql as $$
begin
    if tg_op = 'DELETE' and pg_has_role(current_user, 'cmd_retention', 'member') then
        return old;
    end if;
    raise exception 'core.read_access_log is insert-only: % is not allowed', tg_op using errcode = '23000';
end $$;
drop trigger if exists read_access_log_guard on core.read_access_log;
create trigger read_access_log_guard before update or delete on core.read_access_log
    for each row execute function core.guard_read_access_log();
drop trigger if exists read_access_log_no_truncate on core.read_access_log;
create trigger read_access_log_no_truncate before truncate on core.read_access_log
    for each statement execute function core.reject_change();

insert into platform.schema_migration (version, description)
values ('0033', 'read_access_log: the insert-only log of reads of personal data')
on conflict (version) do nothing;

-- ==================== 0034_migration_four_eyes.sql ====================
-- 0034 migration batches, second slice (13): the four-eyes request and approval of commit and seal in a PRODUCTION tenant (13, 3.1, 7, Q13), and what the rollback needs.
-- The rollback reverses the documents of a batch as the clearing role (a document with open items is reversed together with the automatic clearing of its mirror, 03, 5.7),
-- so that role gets no new grant: it already inserts documents, lines, open item rows and clearings, and it reads the migration tables (0032).

alter table core.migration_batch
    add column if not exists commit_requested_by  varchar(100),
    add column if not exists commit_requested_at  timestamptz,
    add column if not exists commit_approved_by   varchar(100),
    add column if not exists commit_approved_at   timestamptz,
    add column if not exists seal_requested_by    varchar(100),
    add column if not exists seal_requested_at    timestamptz,
    add column if not exists seal_approved_by     varchar(100),
    add column if not exists seal_approved_at     timestamptz;

do $$ begin
    if not exists (select 1 from pg_constraint where conname = 'migration_batch_four_eyes_check') then
        alter table core.migration_batch add constraint migration_batch_four_eyes_check check (
            (commit_approved_by is null or (commit_requested_by is not null and commit_approved_by <> commit_requested_by)) and
            (seal_approved_by is null or (seal_requested_by is not null and seal_approved_by <> seal_requested_by)));
    end if;
end $$;

grant update (commit_requested_by, commit_requested_at, commit_approved_by, commit_approved_at,
              seal_requested_by, seal_requested_at, seal_approved_by, seal_approved_at) on core.migration_batch to cmd_migration;

-- The S columns of a batch: the status, the commit and seal marks and, new here, the four-eyes columns (13, 3.1).
create or replace function core.guard_migration_batch() returns trigger language plpgsql as $$
declare
    s constant text[] := array['status', 'committed_at', 'committed_by', 'sealed_at', 'sealed_by', 'accepted_reconciliation_id', 'row_version',
                               'commit_requested_by', 'commit_requested_at', 'commit_approved_by', 'commit_approved_at',
                               'seal_requested_by', 'seal_requested_at', 'seal_approved_by', 'seal_approved_at'];
begin
    if (to_jsonb(new) - s) is distinct from (to_jsonb(old) - s) then
        raise exception 'migration_batch: an L1 column cannot change' using errcode = '23000';
    end if;
    if new.status is distinct from old.status and not (
        (old.status = 'OPEN' and new.status in ('VALIDATED', 'RECONCILED', 'ABORTED')) or
        (old.status = 'VALIDATED' and new.status in ('OPEN', 'RECONCILED', 'ABORTED')) or
        (old.status = 'RECONCILED' and new.status in ('OPEN', 'VALIDATED', 'COMMITTING', 'ABORTED')) or
        (old.status = 'COMMITTING' and new.status in ('COMMITTED', 'ABORTED', 'ROLLED_BACK')) or
        (old.status = 'COMMITTED' and new.status in ('SEALED', 'ROLLED_BACK'))) then
        raise exception 'migration_batch: the status cannot change from % to %', old.status, new.status using errcode = '23000';
    end if;
    return new;
end $$;

insert into platform.schema_migration (version, description)
values ('0034', 'migration batches: the four-eyes columns of commit and seal')
on conflict (version) do nothing;

-- ==================== 0035_inventory_master.sql ====================
-- 0035 inventory, first slice (10, 3): the master data of items and warehouses. platform.ref_unit (3.1), item_group, item, item_company, warehouse, warehouse_location,
-- item_warehouse, item_unit_conversion and unit_conversion, all pattern M (current state, row_version, every change in master_change_log), written by cmd_config.
-- Not here: item_tracking (written by the stock commands), account_determination, and everything of section 4 (the stock ledger). Where 10 keys a table by the business
-- keys of its parents (item_company, item_warehouse, item_unit_conversion) the table has a surrogate id as well, because the generic master commands address a row by one id.

-- ---------------------------------------------------------------------------------------------------------
-- platform.ref_unit (10, 3.1): UN/ECE Recommendation 20 codes, platform-maintained like ref_currency
-- ---------------------------------------------------------------------------------------------------------
create table if not exists platform.ref_unit (
    unit_code  varchar(3) primary key check (unit_code = upper(unit_code)),
    name       varchar(100) not null,
    dimension  text not null check (dimension in ('COUNT', 'MASS', 'VOLUME', 'LENGTH', 'AREA', 'TIME', 'OTHER')),
    valid_from date not null default date '1900-01-01',
    valid_to   date,
    check (valid_to is null or valid_to > valid_from)
);
insert into platform.ref_unit (unit_code, name, dimension) values
    ('C62', 'Piece (one)', 'COUNT'), ('PR', 'Pair', 'COUNT'), ('DZN', 'Dozen', 'COUNT'), ('SET', 'Set', 'COUNT'),
    ('BX', 'Box', 'COUNT'), ('CT', 'Carton', 'COUNT'), ('PF', 'Pallet', 'COUNT'), ('PK', 'Pack', 'COUNT'),
    ('KGM', 'Kilogram', 'MASS'), ('GRM', 'Gram', 'MASS'), ('TNE', 'Tonne', 'MASS'), ('LBR', 'Pound', 'MASS'),
    ('LTR', 'Litre', 'VOLUME'), ('MLT', 'Millilitre', 'VOLUME'), ('MTQ', 'Cubic metre', 'VOLUME'),
    ('MTR', 'Metre', 'LENGTH'), ('CMT', 'Centimetre', 'LENGTH'), ('MMT', 'Millimetre', 'LENGTH'), ('KMT', 'Kilometre', 'LENGTH'),
    ('MTK', 'Square metre', 'AREA'), ('HUR', 'Hour', 'TIME'), ('DAY', 'Day', 'TIME')
on conflict (unit_code) do nothing;
revoke all on platform.ref_unit from public;
grant select on platform.ref_unit to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention;
do $$ begin
    if exists (select 1 from pg_roles where rolname = 'cmd_closing') then grant select on platform.ref_unit to cmd_closing; end if;
    if exists (select 1 from pg_roles where rolname = 'cmd_migration') then grant select on platform.ref_unit to cmd_migration; end if;
end $$;

-- ---------------------------------------------------------------------------------------------------------
-- item_group (10, 3.2)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.item_group (
    tenant_id                  uuid not null references platform.tenant (tenant_id),
    item_group_id              uuid not null default gen_random_uuid(),
    code                       core.code not null,
    name                       varchar(100) not null,
    default_cost_center_id     uuid,
    default_profit_center_id   uuid,
    default_business_unit_id   uuid,
    active                     boolean not null default true,
    row_version                bigint not null default 1,
    created_at                 timestamptz not null default now(),
    created_by                 varchar(100) not null,
    updated_at                 timestamptz not null default now(),
    updated_by                 varchar(100) not null,
    primary key (tenant_id, item_group_id),
    unique (tenant_id, code),
    foreign key (tenant_id, default_cost_center_id) references core.dimension_value (tenant_id, dimension_value_id),
    foreign key (tenant_id, default_profit_center_id) references core.dimension_value (tenant_id, dimension_value_id),
    foreign key (tenant_id, default_business_unit_id) references core.dimension_value (tenant_id, dimension_value_id)
);

-- ---------------------------------------------------------------------------------------------------------
-- item (10, 3.3). The status INACTIVE of the spec is the flag `active`: status is ACTIVE or BLOCKED.
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.item (
    tenant_id                  uuid not null references platform.tenant (tenant_id),
    item_id                    uuid not null default gen_random_uuid(),
    item_no                    core.code not null,
    name                       varchar(200) not null,
    description                varchar(1000),
    item_type                  core.code not null check (item_type in ('GOODS', 'SERVICE', 'NON_STOCK')),                      -- IAP
    base_unit                  varchar(3) not null references platform.ref_unit (unit_code),                                    -- IAP
    quantity_scale             smallint not null check (quantity_scale between 0 and 6),                                        -- IAP
    item_group_id              uuid not null,
    tax_class_id               uuid,
    tracking_mode              core.code not null default 'NONE' check (tracking_mode in ('NONE', 'LOT', 'SERIAL')),            -- IAP
    expiry_tracked             boolean not null default false,                                                                  -- IAP
    weight_kg                  core.amt check (weight_kg >= 0),
    volume_m3                  core.amt check (volume_m3 >= 0),
    standard_identifier        varchar(50),
    standard_identifier_scheme core.code,
    commodity_code             varchar(20),
    status                     core.code not null default 'ACTIVE' check (status in ('ACTIVE', 'BLOCKED')),
    active                     boolean not null default true,
    row_version                bigint not null default 1,
    created_at                 timestamptz not null default now(),
    created_by                 varchar(100) not null,
    updated_at                 timestamptz not null default now(),
    updated_by                 varchar(100) not null,
    primary key (tenant_id, item_id),
    unique (tenant_id, item_no),
    foreign key (tenant_id, item_group_id) references core.item_group (tenant_id, item_group_id),
    foreign key (tenant_id, tax_class_id) references core.tax_class (tenant_id, tax_class_id),
    -- a service and a non-stock item are never tracked, and only a lot has an expiry date (3.3, 3.8.1)
    check (item_type = 'GOODS' or (tracking_mode = 'NONE' and not expiry_tracked)),
    check (not expiry_tracked or tracking_mode = 'LOT'),
    check (standard_identifier_scheme is null or standard_identifier is not null)
);

-- ---------------------------------------------------------------------------------------------------------
-- item_unit_conversion and unit_conversion (10, 3.4)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.item_unit_conversion (
    tenant_id                  uuid not null references platform.tenant (tenant_id),
    item_unit_conversion_id    uuid not null default gen_random_uuid(),
    item_id                    uuid not null,
    unit_code                  varchar(3) not null references platform.ref_unit (unit_code),
    factor_to_base             core.rate not null check (factor_to_base > 0),
    active                     boolean not null default true,
    row_version                bigint not null default 1,
    created_at                 timestamptz not null default now(),
    created_by                 varchar(100) not null,
    updated_at                 timestamptz not null default now(),
    updated_by                 varchar(100) not null,
    primary key (tenant_id, item_unit_conversion_id),
    unique (tenant_id, item_id, unit_code),
    foreign key (tenant_id, item_id) references core.item (tenant_id, item_id)
);

create table if not exists core.unit_conversion (
    tenant_id                  uuid not null references platform.tenant (tenant_id),
    unit_conversion_id         uuid not null default gen_random_uuid(),
    from_unit                  varchar(3) not null references platform.ref_unit (unit_code),
    to_unit                    varchar(3) not null references platform.ref_unit (unit_code),
    factor                     core.rate not null check (factor > 0),
    active                     boolean not null default true,
    row_version                bigint not null default 1,
    created_at                 timestamptz not null default now(),
    created_by                 varchar(100) not null,
    updated_at                 timestamptz not null default now(),
    updated_by                 varchar(100) not null,
    primary key (tenant_id, unit_conversion_id),
    unique (tenant_id, from_unit, to_unit),
    check (from_unit <> to_unit)
);

-- ---------------------------------------------------------------------------------------------------------
-- warehouse, warehouse_location (10, 3.6)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.warehouse (
    tenant_id                  uuid not null references platform.tenant (tenant_id),
    company_id                 uuid not null,
    warehouse_id               uuid not null default gen_random_uuid(),
    code                       core.code not null,
    name                       varchar(100) not null,
    country_code               char(2) not null references platform.ref_country (country_code),
    address                    varchar(500),
    default_cost_center_id     uuid,
    default_profit_center_id   uuid,
    default_business_unit_id   uuid,
    active                     boolean not null default true,
    row_version                bigint not null default 1,
    created_at                 timestamptz not null default now(),
    created_by                 varchar(100) not null,
    updated_at                 timestamptz not null default now(),
    updated_by                 varchar(100) not null,
    primary key (tenant_id, company_id, warehouse_id),
    unique (tenant_id, warehouse_id),
    unique (tenant_id, company_id, code),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, default_cost_center_id) references core.dimension_value (tenant_id, dimension_value_id),
    foreign key (tenant_id, default_profit_center_id) references core.dimension_value (tenant_id, dimension_value_id),
    foreign key (tenant_id, default_business_unit_id) references core.dimension_value (tenant_id, dimension_value_id)
);

create table if not exists core.warehouse_location (
    tenant_id                  uuid not null references platform.tenant (tenant_id),
    company_id                 uuid not null,
    warehouse_id               uuid not null,
    location_id                uuid not null default gen_random_uuid(),
    location_code              core.code not null,
    name                       varchar(100) not null,
    location_type              core.code not null default 'STANDARD' check (location_type in ('STANDARD', 'TRANSIT', 'QUARANTINE')),   -- L1 once a movement refers to it
    active                     boolean not null default true,
    row_version                bigint not null default 1,
    created_at                 timestamptz not null default now(),
    created_by                 varchar(100) not null,
    updated_at                 timestamptz not null default now(),
    updated_by                 varchar(100) not null,
    primary key (tenant_id, company_id, warehouse_id, location_id),
    unique (tenant_id, location_id),
    unique (tenant_id, company_id, warehouse_id, location_code),
    foreign key (tenant_id, company_id, warehouse_id) references core.warehouse (tenant_id, company_id, warehouse_id)
);

-- ---------------------------------------------------------------------------------------------------------
-- item_company (10, 3.5, the lock row of an item in a company) and item_warehouse (10, 3.7)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.item_company (
    tenant_id                  uuid not null references platform.tenant (tenant_id),
    company_id                 uuid not null,
    item_id                    uuid not null,
    item_company_id            uuid not null default gen_random_uuid(),
    valuation_method           core.code not null check (valuation_method in ('MOVING_AVERAGE', 'FIFO')),                       -- IAP once a stock document exists
    default_warehouse_id       uuid,
    active                     boolean not null default true,
    row_version                bigint not null default 1,
    created_at                 timestamptz not null default now(),
    created_by                 varchar(100) not null,
    updated_at                 timestamptz not null default now(),
    updated_by                 varchar(100) not null,
    primary key (tenant_id, company_id, item_id),
    unique (tenant_id, item_company_id),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, item_id) references core.item (tenant_id, item_id),
    foreign key (tenant_id, company_id, default_warehouse_id) references core.warehouse (tenant_id, company_id, warehouse_id)
);

create table if not exists core.item_warehouse (
    tenant_id                  uuid not null references platform.tenant (tenant_id),
    company_id                 uuid not null,
    warehouse_id               uuid not null,
    item_id                    uuid not null,
    item_warehouse_id          uuid not null default gen_random_uuid(),
    allow_negative_stock       boolean not null default false,
    min_quantity               core.amt check (min_quantity >= 0),
    reorder_quantity           core.amt check (reorder_quantity >= 0),
    active                     boolean not null default true,
    row_version                bigint not null default 1,
    created_at                 timestamptz not null default now(),
    created_by                 varchar(100) not null,
    updated_at                 timestamptz not null default now(),
    updated_by                 varchar(100) not null,
    primary key (tenant_id, company_id, warehouse_id, item_id),
    unique (tenant_id, item_warehouse_id),
    foreign key (tenant_id, company_id, warehouse_id) references core.warehouse (tenant_id, company_id, warehouse_id),
    foreign key (tenant_id, item_id) references core.item (tenant_id, item_id)
);

-- ---------------------------------------------------------------------------------------------------------
-- Security: forced RLS, read for the command roles, write for the configuration role only, never delete
-- ---------------------------------------------------------------------------------------------------------
do $$
declare t text;
begin
    foreach t in array array['item_group', 'item', 'item_unit_conversion', 'unit_conversion', 'warehouse', 'warehouse_location', 'item_company', 'item_warehouse'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention', t);
        if exists (select 1 from pg_roles where rolname = 'cmd_closing') then execute format('grant select on core.%I to cmd_closing', t); end if;
        if exists (select 1 from pg_roles where rolname = 'cmd_migration') then execute format('grant select on core.%I to cmd_migration', t); end if;
        execute format('grant insert on core.%I to cmd_config', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
end $$;

grant update (code, name, default_cost_center_id, default_profit_center_id, default_business_unit_id, active, row_version, updated_at, updated_by) on core.item_group to cmd_config;
grant update (item_no, name, description, item_type, base_unit, quantity_scale, item_group_id, tax_class_id, tracking_mode, expiry_tracked, weight_kg, volume_m3,
              standard_identifier, standard_identifier_scheme, commodity_code, status, active, row_version, updated_at, updated_by) on core.item to cmd_config;
grant update (factor_to_base, active, row_version, updated_at, updated_by) on core.item_unit_conversion to cmd_config;
grant update (factor, active, row_version, updated_at, updated_by) on core.unit_conversion to cmd_config;
grant update (code, name, country_code, address, default_cost_center_id, default_profit_center_id, default_business_unit_id, active, row_version, updated_at, updated_by) on core.warehouse to cmd_config;
grant update (location_code, name, location_type, active, row_version, updated_at, updated_by) on core.warehouse_location to cmd_config;
grant update (valuation_method, default_warehouse_id, active, row_version, updated_at, updated_by) on core.item_company to cmd_config;
grant update (allow_negative_stock, min_quantity, reorder_quantity, active, row_version, updated_at, updated_by) on core.item_warehouse to cmd_config;

insert into platform.schema_migration (version, description)
values ('0035', 'inventory master data: ref_unit, item group, item, unit conversions, warehouse, location, item company and item warehouse')
on conflict (version) do nothing;

-- ==================== 0036_account_determination.sql ====================
-- 0036 account_determination (10, 3.9, pattern V): the accounts that the inventory and order events post to, by role and the keys item group, warehouse, partner and item.
-- A determination is a determination_id with versions, every version is a row, rows are never changed or deleted. Every key column is nullable, null means any. The version
-- holds until the next version of its determination starts (or its valid_to). Written by cmd_config. The stock commands (next slices of 10) read it through
-- AccountDeterminationResolver.

create table if not exists core.account_determination (
    tenant_id        uuid not null references platform.tenant (tenant_id),
    company_id       uuid not null,
    determination_id uuid not null,
    valid_from       date not null,
    valid_to         date,
    role_code        core.code not null check (role_code in (
        'INVENTORY', 'COGS', 'GR_IR', 'PRICE_VARIANCE', 'ADJUSTMENT_GAIN', 'ADJUSTMENT_LOSS', 'NEG_STOCK_VARIANCE', 'LANDED_COST_CLEARING', 'STOCK_TRANSFER_CLEARING',
        'AR_CONTROL', 'AP_CONTROL', 'REVENUE', 'PURCHASE_EXPENSE', 'DROPSHIP_CLEARING', 'GR_IR_WRITE_OFF')),
    item_group_id    uuid,
    warehouse_id     uuid,
    partner_id       uuid,
    item_id          uuid,
    priority         smallint not null check (priority >= 0),
    account_id       uuid not null,
    created_at       timestamptz not null default now(),
    created_by       varchar(100) not null,
    primary key (tenant_id, company_id, determination_id, valid_from),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, company_id, account_id) references core.gl_account (tenant_id, company_id, account_id),
    foreign key (tenant_id, item_group_id) references core.item_group (tenant_id, item_group_id),
    foreign key (tenant_id, company_id, warehouse_id) references core.warehouse (tenant_id, company_id, warehouse_id),
    foreign key (tenant_id, partner_id) references core.business_partner (tenant_id, partner_id),
    foreign key (tenant_id, item_id) references core.item (tenant_id, item_id),
    check (valid_to is null or valid_to >= valid_from)
);
create index if not exists account_determination_role on core.account_determination (tenant_id, company_id, role_code, valid_from);

alter table core.account_determination enable row level security;
alter table core.account_determination force row level security;
do $$ begin
    if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = 'account_determination' and policyname = 'tenant_isolation') then
        create policy tenant_isolation on core.account_determination
            using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id());
    end if;
end $$;
revoke all on core.account_determination from public;
grant select on core.account_determination to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention;
do $$ begin
    if exists (select 1 from pg_roles where rolname = 'cmd_closing') then grant select on core.account_determination to cmd_closing; end if;
    if exists (select 1 from pg_roles where rolname = 'cmd_migration') then grant select on core.account_determination to cmd_migration; end if;
end $$;
grant insert on core.account_determination to cmd_config;
drop trigger if exists account_determination_append_only on core.account_determination;
create trigger account_determination_append_only before update or delete on core.account_determination
    for each row execute function core.reject_change();
drop trigger if exists account_determination_no_truncate on core.account_determination;
create trigger account_determination_no_truncate before truncate on core.account_determination
    for each statement execute function core.reject_change();

insert into platform.schema_migration (version, description)
values ('0036', 'account_determination: the accounts of the inventory and order events by role and keys, versioned and insert-only')
on conflict (version) do nothing;

-- ==================== 0037_orders.sql ====================
-- 0037 order management, first slice (11): the company order settings (V), sales and purchase orders with their lines, the order change log and the order events, and the
-- order command role. Orders are pattern M with a change log: a command locks the order row, checks expected_version, changes the L2 and S columns and writes a change log row
-- and an event. Not here: address snapshots, deliveries, receipts, returns, invoices, dropship and intercompany links (the columns that point at them exist and stay empty).

do $$ begin
    if not exists (select 1 from pg_roles where rolname = 'cmd_order') then
        create role cmd_order nologin;
    end if;
end $$;
grant cmd_order to core_app;
do $$ begin
    if exists (select 1 from pg_roles where rolname = 'postgres') then
        grant cmd_order to postgres;
    end if;
end $$;
grant usage on schema platform, core to cmd_order;

-- ---------------------------------------------------------------------------------------------------------
-- company_order_setting_version (11, 3.1, V): resolved like company_setting_version, insert-only. Without a row the defaults of the column definitions apply.
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.company_order_setting_version (
    tenant_id                   uuid not null references platform.tenant (tenant_id),
    company_id                  uuid not null,
    effective_from              date not null,
    match_mode_default          core.code not null default 'THREE_WAY' check (match_mode_default in ('THREE_WAY', 'TWO_WAY')),
    default_over_tolerance_pct  core.rate not null default 0 check (default_over_tolerance_pct between 0 and 100),
    default_under_tolerance_pct core.rate not null default 0 check (default_under_tolerance_pct between 0 and 100),
    auto_reserve                boolean not null default false,
    sales_invoice_mode          core.code not null default 'CORE_BUILDS' check (sales_invoice_mode in ('CORE_BUILDS', 'APP_SUPPLIES')),
    allow_invoice_before_receipt boolean not null default false,
    created_at                  timestamptz not null default now(),
    created_by                  varchar(100) not null,
    primary key (tenant_id, company_id, effective_from),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id)
);

-- ---------------------------------------------------------------------------------------------------------
-- sales_order and sales_order_line (11, 4.1, 4.2)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.sales_order (
    tenant_id              uuid not null references platform.tenant (tenant_id),
    company_id             uuid not null,
    sales_order_id         uuid not null default gen_random_uuid(),
    order_number           varchar(50) not null,
    sequence_no            bigint not null,
    fiscal_year            int not null,
    number_series_id       uuid not null,
    order_date             date not null,
    customer_partner_id    uuid not null,
    order_currency         char(3) not null references platform.ref_currency (currency_code),
    payment_terms_id       uuid,                                                           -- L2
    customer_reference     varchar(100),                                                   -- L2
    requested_delivery_date date,                                                          -- L2
    incoterms_code         core.code,                                                      -- L2
    buyer_reference        varchar(100),                                                   -- L2
    contract_reference     varchar(100),                                                   -- L2
    header_text            varchar(200),                                                   -- L2
    origin                 core.code not null default 'LIVE' check (origin in ('LIVE', 'MIGRATED')),
    migration_batch_id     uuid,
    legacy_order_ref       varchar(100),
    lifecycle_status       core.code not null default 'OPEN' check (lifecycle_status in ('OPEN', 'CLOSED', 'CANCELLED')),   -- S
    source_system          core.code not null,
    source_document_ref    varchar(100),
    placed_at              timestamptz not null default now(),
    placed_by              varchar(100) not null,
    correlation_id         varchar(100) not null,
    idempotency_key        varchar(100) not null,
    ic_transaction_id      uuid,
    row_version            bigint not null default 1,
    primary key (tenant_id, company_id, sales_order_id),
    unique (tenant_id, company_id, number_series_id, fiscal_year, sequence_no),
    unique (tenant_id, idempotency_key),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, customer_partner_id) references core.business_partner (tenant_id, partner_id),
    foreign key (tenant_id, payment_terms_id) references core.payment_terms (tenant_id, payment_terms_id),
    check ((origin = 'MIGRATED') = (migration_batch_id is not null))
);
create index if not exists sales_order_customer on core.sales_order (tenant_id, company_id, customer_partner_id, order_date);

create table if not exists core.sales_order_line (
    tenant_id              uuid not null,
    company_id             uuid not null,
    sales_order_id         uuid not null,
    line_no                int not null check (line_no >= 1),
    item_id                uuid not null,
    description            varchar(200),                                                   -- L2
    quantity               numeric(19,6) not null check (quantity > 0),                    -- L2
    unit_code              varchar(3) not null references platform.ref_unit (unit_code),
    base_quantity          numeric(19,6) not null check (base_quantity > 0),               -- L2, follows quantity
    unit_price             core.amt not null check (unit_price >= 0),                      -- L2
    price_unit_quantity    numeric(19,6) not null default 1 check (price_unit_quantity > 0),
    discount_pct           core.rate not null default 0 check (discount_pct between 0 and 100),   -- L2
    net_amount             core.amt not null,                                              -- L2, computed by the core
    tax_class_id           uuid,
    warehouse_id           uuid,                                                           -- L2
    origin_country         char(2) not null references platform.ref_country (country_code),       -- L2
    destination_country    char(2) not null references platform.ref_country (country_code),       -- L2
    invoice_policy         core.code not null check (invoice_policy in ('DELIVERED', 'ORDERED')),
    over_tolerance_pct     core.rate not null default 0 check (over_tolerance_pct between 0 and 100),    -- L2
    under_tolerance_pct    core.rate not null default 0 check (under_tolerance_pct between 0 and 100),   -- L2
    requested_date         date,                                                           -- L2
    confirmed_date         date,                                                           -- L2
    legacy_line_ref        varchar(100),
    fulfilment_type        core.code not null check (fulfilment_type in ('STOCK', 'SERVICE', 'DROPSHIP')),
    dropship_purchase_order_id uuid,                                                       -- L2
    dropship_purchase_line_no  int,
    line_status            core.code not null default 'OPEN' check (line_status in ('OPEN', 'CLOSED', 'CANCELLED')),   -- S
    line_text              varchar(200),                                                   -- L2
    primary key (tenant_id, company_id, sales_order_id, line_no),
    foreign key (tenant_id, company_id, sales_order_id) references core.sales_order (tenant_id, company_id, sales_order_id),
    foreign key (tenant_id, item_id) references core.item (tenant_id, item_id),
    foreign key (tenant_id, tax_class_id) references core.tax_class (tenant_id, tax_class_id),
    foreign key (tenant_id, company_id, warehouse_id) references core.warehouse (tenant_id, company_id, warehouse_id),
    -- a stock line is delivered from a warehouse, a dropship line from none (4.2, 6.2)
    check (fulfilment_type <> 'STOCK' or warehouse_id is not null),
    check (fulfilment_type <> 'DROPSHIP' or warehouse_id is null)
);

-- ---------------------------------------------------------------------------------------------------------
-- purchase_order and purchase_order_line (11, 4.6)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.purchase_order (
    tenant_id              uuid not null references platform.tenant (tenant_id),
    company_id             uuid not null,
    purchase_order_id      uuid not null default gen_random_uuid(),
    order_number           varchar(50) not null,
    sequence_no            bigint not null,
    fiscal_year            int not null,
    number_series_id       uuid not null,
    order_date             date not null,
    supplier_partner_id    uuid not null,
    order_currency         char(3) not null references platform.ref_currency (currency_code),
    payment_terms_id       uuid,                                                           -- L2
    supplier_reference     varchar(100),                                                   -- L2
    expected_receipt_date  date,                                                           -- L2
    ship_from_country      char(2) references platform.ref_country (country_code),         -- L2, the default origin of the lines
    incoterms_code         core.code,                                                      -- L2
    header_text            varchar(200),                                                   -- L2
    origin                 core.code not null default 'LIVE' check (origin in ('LIVE', 'MIGRATED')),
    migration_batch_id     uuid,
    legacy_order_ref       varchar(100),
    lifecycle_status       core.code not null default 'OPEN' check (lifecycle_status in ('OPEN', 'CLOSED', 'CANCELLED')),   -- S
    source_system          core.code not null,
    source_document_ref    varchar(100),
    placed_at              timestamptz not null default now(),
    placed_by              varchar(100) not null,
    correlation_id         varchar(100) not null,
    idempotency_key        varchar(100) not null,
    ic_transaction_id      uuid,
    row_version            bigint not null default 1,
    primary key (tenant_id, company_id, purchase_order_id),
    unique (tenant_id, company_id, number_series_id, fiscal_year, sequence_no),
    unique (tenant_id, idempotency_key),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, supplier_partner_id) references core.business_partner (tenant_id, partner_id),
    foreign key (tenant_id, payment_terms_id) references core.payment_terms (tenant_id, payment_terms_id),
    check ((origin = 'MIGRATED') = (migration_batch_id is not null))
);
create index if not exists purchase_order_supplier on core.purchase_order (tenant_id, company_id, supplier_partner_id, order_date);

create table if not exists core.purchase_order_line (
    tenant_id              uuid not null,
    company_id             uuid not null,
    purchase_order_id      uuid not null,
    line_no                int not null check (line_no >= 1),
    item_id                uuid not null,
    description            varchar(200),
    quantity               numeric(19,6) not null check (quantity > 0),
    unit_code              varchar(3) not null references platform.ref_unit (unit_code),
    base_quantity          numeric(19,6) not null check (base_quantity > 0),
    unit_price             core.amt not null check (unit_price >= 0),
    price_unit_quantity    numeric(19,6) not null default 1 check (price_unit_quantity > 0),
    discount_pct           core.rate not null default 0 check (discount_pct between 0 and 100),
    net_amount             core.amt not null,
    tax_class_id           uuid,
    warehouse_id           uuid,                                                           -- L2, the receiving warehouse
    origin_country         char(2) not null references platform.ref_country (country_code),
    destination_country    char(2) not null references platform.ref_country (country_code),
    match_mode             core.code not null check (match_mode in ('THREE_WAY', 'TWO_WAY')),   -- L2 until the first invoice line
    over_tolerance_pct     core.rate not null default 0 check (over_tolerance_pct between 0 and 100),
    under_tolerance_pct    core.rate not null default 0 check (under_tolerance_pct between 0 and 100),
    requested_date         date,
    confirmed_date         date,
    legacy_line_ref        varchar(100),
    dropship_sales_order_id uuid,
    dropship_sales_line_no  int,
    line_status            core.code not null default 'OPEN' check (line_status in ('OPEN', 'CLOSED', 'CANCELLED')),   -- S
    line_text              varchar(200),
    primary key (tenant_id, company_id, purchase_order_id, line_no),
    foreign key (tenant_id, company_id, purchase_order_id) references core.purchase_order (tenant_id, company_id, purchase_order_id),
    foreign key (tenant_id, item_id) references core.item (tenant_id, item_id),
    foreign key (tenant_id, tax_class_id) references core.tax_class (tenant_id, tax_class_id),
    foreign key (tenant_id, company_id, warehouse_id) references core.warehouse (tenant_id, company_id, warehouse_id)
);

-- ---------------------------------------------------------------------------------------------------------
-- order_change_log and order_event (11, 4.7): shared by both kinds, insert-only
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.order_change_log (
    tenant_id       uuid not null references platform.tenant (tenant_id),
    change_id       uuid not null default gen_random_uuid(),
    change_set_id   uuid not null,
    company_id      uuid not null,
    entity_type     core.code not null default 'ORDER' check (entity_type in ('ORDER', 'ORDER_ADDRESS_SNAPSHOT')),
    order_kind      core.code not null check (order_kind in ('SALES', 'PURCHASE')),
    order_id        uuid not null,
    address_role    core.code,
    line_no         int,
    field_name      core.code not null,
    value_type      core.code not null check (value_type in ('AMOUNT', 'DATE', 'TEXT', 'ID', 'CODE', 'BOOL', 'QUANTITY')),
    old_value       varchar(500),
    new_value       varchar(500),
    reason_code     core.code,
    changed_by      varchar(100) not null,
    changed_at      timestamptz not null,
    correlation_id  varchar(100) not null,
    idempotency_key varchar(100) not null,
    primary key (tenant_id, change_id),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    check (old_value is distinct from new_value)
);
create index if not exists order_change_log_order on core.order_change_log (tenant_id, company_id, order_kind, order_id, changed_at);

create table if not exists core.order_event (
    tenant_id      uuid not null references platform.tenant (tenant_id),
    company_id     uuid not null,
    order_kind     core.code not null check (order_kind in ('SALES', 'PURCHASE')),
    order_id       uuid not null,
    event_no       int not null check (event_no >= 1),
    event_type     core.code not null check (event_type in ('PLACED', 'CHANGED', 'LINE_ADDED', 'LINE_CLOSED', 'LINE_CANCELLED', 'CANCELLED', 'CLOSED', 'DATE_CHANGED')),
    line_no        int,
    event_at       timestamptz not null,
    event_by       varchar(100) not null,
    reason_code    core.code,
    correlation_id varchar(100) not null,
    primary key (tenant_id, company_id, order_kind, order_id, event_no),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id)
);

-- ---------------------------------------------------------------------------------------------------------
-- Guards. The L1 columns of an order and of a line never change, the status moves from OPEN to CLOSED or CANCELLED and not back.
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.guard_order_header() returns trigger language plpgsql as $$
declare
    mutable constant text[] := array['payment_terms_id', 'customer_reference', 'requested_delivery_date', 'incoterms_code', 'buyer_reference', 'contract_reference',
                                     'header_text', 'supplier_reference', 'expected_receipt_date', 'ship_from_country', 'lifecycle_status', 'row_version'];
begin
    if (to_jsonb(new) - mutable) is distinct from (to_jsonb(old) - mutable) then
        raise exception '%: an L1 column cannot change', tg_table_name using errcode = '23000';
    end if;
    if new.lifecycle_status is distinct from old.lifecycle_status and old.lifecycle_status <> 'OPEN' then
        raise exception '%: a closed or cancelled order stays so', tg_table_name using errcode = '23000';
    end if;
    return new;
end $$;

create or replace function core.guard_order_line() returns trigger language plpgsql as $$
declare
    mutable constant text[] := array['description', 'quantity', 'base_quantity', 'unit_price', 'discount_pct', 'net_amount', 'warehouse_id', 'origin_country', 'destination_country',
                                     'over_tolerance_pct', 'under_tolerance_pct', 'requested_date', 'confirmed_date', 'dropship_purchase_order_id', 'dropship_purchase_line_no',
                                     'dropship_sales_order_id', 'dropship_sales_line_no', 'match_mode', 'line_status', 'line_text'];
begin
    if (to_jsonb(new) - mutable) is distinct from (to_jsonb(old) - mutable) then
        raise exception '%: an L1 column cannot change', tg_table_name using errcode = '23000';
    end if;
    if new.line_status is distinct from old.line_status and old.line_status <> 'OPEN' then
        raise exception '%: a closed or cancelled line stays so', tg_table_name using errcode = '23000';
    end if;
    return new;
end $$;

do $$
declare t text;
begin
    foreach t in array array['company_order_setting_version', 'sales_order', 'sales_order_line', 'purchase_order', 'purchase_order_line', 'order_change_log', 'order_event'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention, cmd_order', t);
        if exists (select 1 from pg_roles where rolname = 'cmd_closing') then execute format('grant select on core.%I to cmd_closing', t); end if;
        if exists (select 1 from pg_roles where rolname = 'cmd_migration') then execute format('grant select on core.%I to cmd_migration', t); end if;
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
    foreach t in array array['company_order_setting_version', 'order_change_log', 'order_event'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
    end loop;
    foreach t in array array['sales_order', 'purchase_order'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_guard', t);
        execute format('create trigger %I before update on core.%I for each row execute function core.guard_order_header()', t || '_guard', t);
    end loop;
    foreach t in array array['sales_order_line', 'purchase_order_line'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_guard', t);
        execute format('create trigger %I before update on core.%I for each row execute function core.guard_order_line()', t || '_guard', t);
    end loop;
end $$;

-- The configuration role writes the settings. The order role: the orders, their lines, the log and the events, the number counters, the command log and the outbox.
-- It reads the master data and the partner (not the personal data of the partner) through the grants on all tables.
grant insert on core.company_order_setting_version to cmd_config;
grant select on all tables in schema core to cmd_order;
grant select on all tables in schema platform to cmd_order;
revoke all on core.business_partner_pii from cmd_order;
grant insert on core.sales_order, core.sales_order_line, core.purchase_order, core.purchase_order_line, core.order_change_log, core.order_event,
      core.command_log, core.command_log_result, core.outbox_event to cmd_order;
grant update (payment_terms_id, customer_reference, requested_delivery_date, incoterms_code, buyer_reference, contract_reference, header_text, lifecycle_status, row_version)
      on core.sales_order to cmd_order;
grant update (payment_terms_id, supplier_reference, expected_receipt_date, ship_from_country, incoterms_code, header_text, lifecycle_status, row_version) on core.purchase_order to cmd_order;
grant update (description, quantity, base_quantity, unit_price, discount_pct, net_amount, warehouse_id, origin_country, destination_country, over_tolerance_pct, under_tolerance_pct,
              requested_date, confirmed_date, dropship_purchase_order_id, dropship_purchase_line_no, line_status, line_text) on core.sales_order_line to cmd_order;
grant update (description, quantity, base_quantity, unit_price, discount_pct, net_amount, warehouse_id, origin_country, destination_country, match_mode, over_tolerance_pct,
              under_tolerance_pct, requested_date, confirmed_date, dropship_sales_order_id, dropship_sales_line_no, line_status, line_text) on core.purchase_order_line to cmd_order;
grant update (last_number, updated_at) on core.number_range_counter to cmd_order;
grant update (last_position) on core.outbox_head to cmd_order;

insert into platform.schema_migration (version, description)
values ('0037', 'orders: settings, sales and purchase orders and lines, change log, events, the order role')
on conflict (version) do nothing;

-- ==================== 0038_stock_ledger.sql ====================
-- 0038 the stock ledger, first slice (10, 4, 5, 6): stock_document (a chain node of the STOCK chain) and stock_movement, the stock command role, and the chain check. First slice:
-- moving average, items without tracking, receipts, issues and adjustments in the company currency. The tables are complete for the rest of 10 (layers, status changes, transfers,
-- returns, cost adjustments, reversals and the reservation of 4.5 come with their commands): columns that those need exist and stay empty. Every stock document that has value
-- posts its journal in the same transaction as the cmd_stock role, through the normal finance tables (a system document, origin STOCK, 10, 7).

do $$ begin
    if not exists (select 1 from pg_roles where rolname = 'cmd_stock') then
        create role cmd_stock nologin;
    end if;
end $$;
grant cmd_stock to core_app;
do $$ begin
    if exists (select 1 from pg_roles where rolname = 'postgres') then
        grant cmd_stock to postgres;
    end if;
end $$;
grant usage on schema platform, core to cmd_stock;

-- ---------------------------------------------------------------------------------------------------------
-- stock_document (10, 4.1)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.stock_document (
    tenant_id                       uuid not null references platform.tenant (tenant_id),
    company_id                      uuid not null,
    stock_document_id               uuid not null default gen_random_uuid(),
    document_type                   core.code not null check (document_type in (
        'STOCK_RECEIPT', 'STOCK_ISSUE', 'STOCK_TRANSFER', 'STOCK_ADJUSTMENT', 'STOCK_STATUS_CHANGE', 'STOCK_COST_ADJUSTMENT', 'STOCK_RETURN', 'STOCK_OPENING', 'STOCK_REVERSAL')),
    number_series_id                uuid not null,
    fiscal_year                     int not null,
    sequence_no                     bigint not null,
    document_number                 varchar(50) not null,
    fiscal_period                   int not null,
    document_date                   date not null,
    posting_date                    date not null,
    posted_at                       timestamptz not null,
    reason_code                     core.code,
    status                          core.code not null default 'posted' check (status in ('posted', 'reversed')),     -- S, outside the hash
    reversal_of_stock_document_id   uuid,
    reversed_by_stock_document_id   uuid,                                                                             -- S
    journal_document_id             uuid,
    soft_close_override             boolean not null,
    currency_tc                     char(3) references platform.ref_currency (currency_code),
    source_system                   core.code not null,
    source_document_ref             varchar(100),
    idempotency_key                 varchar(100) not null,
    command_name                    core.code not null,
    posted_by                       varchar(100) not null,
    correlation_id                  varchar(100) not null,
    header_text                     varchar(200),                                                                     -- L2
    movement_count                  int not null check (movement_count >= 1),
    detail_digest                   core.hash32,
    movement_digest                 core.hash32 not null,
    chain_seq                       bigint not null check (chain_seq >= 1),
    prev_hash                       core.hash32 not null,
    row_hash                        core.hash32 not null,
    hash_version                    smallint not null check (hash_version = 2),
    primary key (tenant_id, company_id, stock_document_id),
    unique (tenant_id, company_id, number_series_id, fiscal_year, sequence_no),
    unique (tenant_id, idempotency_key),
    unique (tenant_id, company_id, chain_seq),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, company_id, journal_document_id) references core.journal_document (tenant_id, company_id, document_id),
    foreign key (tenant_id, company_id, reversal_of_stock_document_id) references core.stock_document (tenant_id, company_id, stock_document_id),
    foreign key (tenant_id, company_id, reversed_by_stock_document_id) references core.stock_document (tenant_id, company_id, stock_document_id),
    check ((document_type = 'STOCK_REVERSAL') = (reversal_of_stock_document_id is not null))
);
create index if not exists stock_document_posting on core.stock_document (tenant_id, company_id, posting_date, chain_seq);

-- ---------------------------------------------------------------------------------------------------------
-- stock_movement (10, 4.2). chain_seq is the chain_seq of the document, copied (C1: the position of a movement is (chain_seq, line_no)).
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.stock_movement (
    tenant_id                  uuid not null,
    company_id                 uuid not null,
    stock_document_id          uuid not null,
    line_no                    int not null check (line_no >= 1),
    chain_seq                  bigint not null check (chain_seq >= 1),
    movement_type              core.code not null check (movement_type in (
        'RECEIPT', 'ISSUE', 'TRANSFER_OUT', 'TRANSFER_IN', 'ADJUST_IN', 'ADJUST_OUT', 'STATUS_OUT', 'STATUS_IN', 'COST_ADJUST', 'RETURN_IN', 'RETURN_OUT', 'OPENING_IN')),
    cost_source                core.code not null check (cost_source in ('COMPUTED', 'SUPPLIED', 'INVOICE', 'MIGRATION')),
    valuation_ref_document_id  uuid,
    valuation_ref_line_no      int,
    posting_date               date not null,
    item_id                    uuid not null,
    warehouse_id               uuid not null,
    location_id                uuid,
    tracking_id                uuid,
    stock_status               core.code not null default 'AVAILABLE' check (stock_status in ('AVAILABLE', 'QUARANTINE', 'BLOCKED')),
    quantity                   numeric(19,6) not null,
    unit_code                  varchar(3) not null references platform.ref_unit (unit_code),
    base_quantity              numeric(19,6) not null,
    value_lc                   numeric(19,4) not null,
    unit_cost_lc               core.rate,
    value_tc                   numeric(19,4),
    currency_tc                char(3) references platform.ref_currency (currency_code),
    cost_warehouse_id          uuid,
    cost_qty_after             numeric(19,6) not null,
    cost_value_after_lc        numeric(19,4) not null,
    stock_qty_after            numeric(19,6) not null,
    lot_expired                boolean not null default false,
    count_ref                  varchar(100),
    expected_book_quantity     numeric(19,6),
    source_line_ref            varchar(100),
    reversal_of_line_no        int,
    line_text                  varchar(200),                                                                          -- L2
    primary key (tenant_id, company_id, stock_document_id, line_no),
    foreign key (tenant_id, company_id, stock_document_id) references core.stock_document (tenant_id, company_id, stock_document_id),
    foreign key (tenant_id, item_id) references core.item (tenant_id, item_id),
    foreign key (tenant_id, company_id, warehouse_id) references core.warehouse (tenant_id, company_id, warehouse_id),
    foreign key (tenant_id, company_id, warehouse_id, location_id) references core.warehouse_location (tenant_id, company_id, warehouse_id, location_id),
    check ((value_tc is null) = (currency_tc is null))
);
-- the balance lookups of 6.3: the highest position of the cost key and of the stock key
create index if not exists stock_movement_cost_key on core.stock_movement (tenant_id, company_id, item_id, cost_warehouse_id, tracking_id, chain_seq desc, line_no desc);
create index if not exists stock_movement_stock_key on core.stock_movement
    (tenant_id, company_id, item_id, warehouse_id, location_id, tracking_id, stock_status, chain_seq desc, line_no desc);
create index if not exists stock_movement_ledger on core.stock_movement (tenant_id, company_id, posting_date, item_id);

-- ---------------------------------------------------------------------------------------------------------
-- Guards: a movement never changes, a stock document changes only its S columns and the header text
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.guard_stock_document() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - array['status', 'reversed_by_stock_document_id', 'header_text'])
       is distinct from (to_jsonb(old) - array['status', 'reversed_by_stock_document_id', 'header_text']) then
        raise exception 'stock_document: an L1 column cannot change' using errcode = '23000';
    end if;
    if new.status is distinct from old.status and not (old.status = 'posted' and new.status = 'reversed') then
        raise exception 'stock_document: status can only change from posted to reversed' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists stock_document_guard on core.stock_document;
create trigger stock_document_guard before update on core.stock_document for each row execute function core.guard_stock_document();

create or replace function core.guard_stock_movement() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - 'line_text') is distinct from (to_jsonb(old) - 'line_text') then
        raise exception 'stock_movement: an L1 column cannot change' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists stock_movement_guard on core.stock_movement;
create trigger stock_movement_guard before update on core.stock_movement for each row execute function core.guard_stock_movement();

-- The stock chain (10, 4.4): the head equals the newest document, a document links to its predecessor, sequence 1 starts at the genesis value
create or replace function core.check_stock_chain() returns trigger language plpgsql as $$
declare h core.chain_head%rowtype; max_seq bigint; max_hash bytea; expected_prev bytea;
begin
    select * into h from core.chain_head
     where tenant_id = new.tenant_id and company_id = new.company_id and chain_type = 'STOCK' and scope_key = '';
    if not found then
        raise exception 'no STOCK chain head for company %', new.company_id using errcode = '23514';
    end if;
    select chain_seq, row_hash into max_seq, max_hash from core.stock_document
     where tenant_id = new.tenant_id and company_id = new.company_id order by chain_seq desc limit 1;
    if h.last_seq <> max_seq or h.last_hash <> max_hash then
        raise exception 'STOCK chain head (seq %) does not match the newest stock document (seq %)', h.last_seq, max_seq using errcode = '23514';
    end if;
    if new.chain_seq = 1 then
        expected_prev := sha256(convert_to('genesis|' || new.tenant_id::text || '|' || new.company_id::text || '|STOCK|', 'UTF8'));
    else
        select row_hash into expected_prev from core.stock_document
         where tenant_id = new.tenant_id and company_id = new.company_id and chain_seq = new.chain_seq - 1;
    end if;
    if expected_prev is distinct from new.prev_hash then
        raise exception 'stock document % does not link to its predecessor in the chain', new.stock_document_id using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists stock_document_chain on core.stock_document;
create constraint trigger stock_document_chain after insert on core.stock_document
    deferrable initially deferred for each row execute function core.check_stock_chain();

-- the movements of a document are as many as it says (checked at commit)
create or replace function core.check_stock_movement_count() returns trigger language plpgsql as $$
begin
    if (select count(*) from core.stock_movement where tenant_id = new.tenant_id and company_id = new.company_id and stock_document_id = new.stock_document_id) <> new.movement_count then
        raise exception 'stock document % has not the movement count it says', new.stock_document_id using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists stock_document_movements on core.stock_document;
create constraint trigger stock_document_movements after insert on core.stock_document
    deferrable initially deferred for each row execute function core.check_stock_movement_count();

do $$
declare t text;
begin
    foreach t in array array['stock_document', 'stock_movement'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention, cmd_stock, cmd_order', t);
        if exists (select 1 from pg_roles where rolname = 'cmd_closing') then execute format('grant select on core.%I to cmd_closing', t); end if;
        if exists (select 1 from pg_roles where rolname = 'cmd_migration') then execute format('grant select on core.%I to cmd_migration', t); end if;
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
end $$;

-- ---------------------------------------------------------------------------------------------------------
-- The stock role: its two tables, a journal document with its lines, the open item row of a GR/IR line, the snapshot, the number, the LEDGER and STOCK heads, the command log and
-- the outbox. It locks the item rows of a company (10, 6.4: the lock row of an item is item_company), which needs one updatable column, and the period rows in share mode.
-- ---------------------------------------------------------------------------------------------------------
grant select on all tables in schema core to cmd_stock;
grant select on all tables in schema platform to cmd_stock;
revoke all on core.business_partner_pii from cmd_stock;
grant insert on core.stock_document, core.stock_movement, core.journal_document, core.journal_line, core.journal_line_dimension, core.journal_line_open_item, core.document_legal_snapshot,
      core.command_log, core.command_log_result, core.outbox_event, core.chain_head to cmd_stock;
grant update (status, reversed_by_stock_document_id, header_text) on core.stock_document to cmd_stock;
grant update (updated_at) on core.item_company to cmd_stock;
grant update (last_number, updated_at) on core.number_range_counter to cmd_stock;
grant update (last_seq, last_hash, hash_version, updated_at) on core.chain_head to cmd_stock;
grant update (last_position) on core.outbox_head to cmd_stock;
grant update (last_event_id) on core.fiscal_period, core.fiscal_year to cmd_stock;

drop policy if exists chain_head_stock on core.chain_head;
create policy chain_head_stock on core.chain_head as restrictive for update to cmd_stock
    using (chain_type in ('LEDGER', 'STOCK')) with check (chain_type in ('LEDGER', 'STOCK'));

insert into platform.schema_migration (version, description)
values ('0038', 'the stock ledger: stock_document, stock_movement, the STOCK chain check, the stock role')
on conflict (version) do nothing;

-- ==================== 0039_fulfilment.sql ====================
-- 0039 order fulfilment, first slice (11, 5.1, 5.2, 5.5): sales deliveries and purchase receipts with their lines, and the FULFILMENT chain they are nodes of. Insert-only: a reversal
-- (not built) inserts mirror rows. The commands run as the stock role, which already writes the stock ledger and the journal of the derived stock document in the same transaction.
-- Not here: returns, dropship confirmations, intercompany deliveries, invoice link records.

-- ---------------------------------------------------------------------------------------------------------
-- sales_delivery and sales_delivery_line (11, 5.1)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.sales_delivery (
    tenant_id              uuid not null references platform.tenant (tenant_id),
    company_id             uuid not null,
    delivery_id            uuid not null default gen_random_uuid(),
    delivery_number        varchar(50) not null,
    number_series_id       uuid not null,
    fiscal_year            int not null,
    sequence_no            bigint not null,
    delivery_date          date not null,
    customer_partner_id    uuid not null,
    warehouse_id           uuid,
    carrier_reference      varchar(100),
    tracking_reference     varchar(100),
    stock_document_id      uuid,
    status                 core.code not null default 'posted' check (status in ('posted', 'reversed')),     -- S, outside the hash
    reversal_of_delivery_id uuid,
    reason_code            core.code,
    origin                 core.code not null default 'LIVE' check (origin in ('LIVE', 'MIGRATED')),
    migration_batch_id     uuid,
    source_system          core.code not null,
    source_document_ref    varchar(100),
    posted_at              timestamptz not null,
    posted_by              varchar(100) not null,
    correlation_id         varchar(100) not null,
    idempotency_key        varchar(100) not null,
    line_count             int not null check (line_count >= 1),
    chain_seq              bigint not null check (chain_seq >= 1),
    prev_hash              core.hash32 not null,
    row_hash               core.hash32 not null,
    line_digest            core.hash32 not null,
    hash_version           smallint not null check (hash_version = 2),
    primary key (tenant_id, company_id, delivery_id),
    unique (tenant_id, company_id, number_series_id, fiscal_year, sequence_no),
    unique (tenant_id, idempotency_key),
    unique (tenant_id, company_id, chain_seq),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, customer_partner_id) references core.business_partner (tenant_id, partner_id),
    foreign key (tenant_id, company_id, stock_document_id) references core.stock_document (tenant_id, company_id, stock_document_id),
    foreign key (tenant_id, company_id, reversal_of_delivery_id) references core.sales_delivery (tenant_id, company_id, delivery_id),
    check ((origin = 'MIGRATED') = (migration_batch_id is not null))
);

create table if not exists core.sales_delivery_line (
    tenant_id              uuid not null,
    company_id             uuid not null,
    delivery_id            uuid not null,
    line_no                int not null check (line_no >= 1),
    sales_order_id         uuid not null,
    sales_order_line_no    int not null,
    item_id                uuid not null,
    quantity               numeric(19,6) not null,
    unit_code              varchar(3) not null references platform.ref_unit (unit_code),
    base_quantity          numeric(19,6) not null,
    warehouse_id           uuid,
    location_id            uuid,
    tracking_id            uuid,
    stock_status           core.code not null default 'AVAILABLE',
    stock_document_line_no int,
    value_lc               numeric(19,4),
    primary key (tenant_id, company_id, delivery_id, line_no),
    foreign key (tenant_id, company_id, delivery_id) references core.sales_delivery (tenant_id, company_id, delivery_id),
    foreign key (tenant_id, company_id, sales_order_id, sales_order_line_no) references core.sales_order_line (tenant_id, company_id, sales_order_id, line_no),
    foreign key (tenant_id, item_id) references core.item (tenant_id, item_id)
);
create index if not exists sales_delivery_line_order on core.sales_delivery_line (tenant_id, company_id, sales_order_id, sales_order_line_no);

-- ---------------------------------------------------------------------------------------------------------
-- purchase_receipt and purchase_receipt_line (11, 5.2)
-- ---------------------------------------------------------------------------------------------------------
create table if not exists core.purchase_receipt (
    tenant_id              uuid not null references platform.tenant (tenant_id),
    company_id             uuid not null,
    receipt_id             uuid not null default gen_random_uuid(),
    receipt_number         varchar(50) not null,
    number_series_id       uuid not null,
    fiscal_year            int not null,
    sequence_no            bigint not null,
    receipt_date           date not null,
    supplier_partner_id    uuid not null,
    warehouse_id           uuid,
    delivery_note_reference varchar(100),
    stock_document_id      uuid,
    status                 core.code not null default 'posted' check (status in ('posted', 'reversed')),
    reversal_of_receipt_id uuid,
    reason_code            core.code,
    origin                 core.code not null default 'LIVE' check (origin in ('LIVE', 'MIGRATED')),
    migration_batch_id     uuid,
    source_system          core.code not null,
    source_document_ref    varchar(100),
    posted_at              timestamptz not null,
    posted_by              varchar(100) not null,
    correlation_id         varchar(100) not null,
    idempotency_key        varchar(100) not null,
    line_count             int not null check (line_count >= 1),
    chain_seq              bigint not null check (chain_seq >= 1),
    prev_hash              core.hash32 not null,
    row_hash               core.hash32 not null,
    line_digest            core.hash32 not null,
    hash_version           smallint not null check (hash_version = 2),
    primary key (tenant_id, company_id, receipt_id),
    unique (tenant_id, company_id, number_series_id, fiscal_year, sequence_no),
    unique (tenant_id, idempotency_key),
    unique (tenant_id, company_id, chain_seq),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, supplier_partner_id) references core.business_partner (tenant_id, partner_id),
    foreign key (tenant_id, company_id, stock_document_id) references core.stock_document (tenant_id, company_id, stock_document_id),
    foreign key (tenant_id, company_id, reversal_of_receipt_id) references core.purchase_receipt (tenant_id, company_id, receipt_id),
    check ((origin = 'MIGRATED') = (migration_batch_id is not null))
);

create table if not exists core.purchase_receipt_line (
    tenant_id              uuid not null,
    company_id             uuid not null,
    receipt_id             uuid not null,
    line_no                int not null check (line_no >= 1),
    purchase_order_id      uuid not null,
    purchase_order_line_no int not null,
    item_id                uuid not null,
    quantity               numeric(19,6) not null,
    unit_code              varchar(3) not null references platform.ref_unit (unit_code),
    base_quantity          numeric(19,6) not null,
    unit_price             core.amt,
    currency               char(3) references platform.ref_currency (currency_code),
    warehouse_id           uuid,
    location_id            uuid,
    tracking_id            uuid,
    stock_status           core.code not null default 'AVAILABLE',
    stock_document_line_no int,
    stock_document_line_count int not null default 1 check (stock_document_line_count >= 0),
    value_lc               numeric(19,4),
    gr_ir_journal_line     int,
    primary key (tenant_id, company_id, receipt_id, line_no),
    foreign key (tenant_id, company_id, receipt_id) references core.purchase_receipt (tenant_id, company_id, receipt_id),
    foreign key (tenant_id, company_id, purchase_order_id, purchase_order_line_no) references core.purchase_order_line (tenant_id, company_id, purchase_order_id, line_no),
    foreign key (tenant_id, item_id) references core.item (tenant_id, item_id)
);
create index if not exists purchase_receipt_line_order on core.purchase_receipt_line (tenant_id, company_id, purchase_order_id, purchase_order_line_no);

-- ---------------------------------------------------------------------------------------------------------
-- The fulfilment chain (11, 5.5): one chain per company over both tables. The head equals the newest node, a node links to its predecessor, sequence 1 starts at the genesis value.
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.check_fulfilment_chain() returns trigger language plpgsql as $$
declare h core.chain_head%rowtype; max_seq bigint; max_hash bytea; expected_prev bytea;
begin
    select * into h from core.chain_head
     where tenant_id = new.tenant_id and company_id = new.company_id and chain_type = 'FULFILMENT' and scope_key = '';
    if not found then
        raise exception 'no FULFILMENT chain head for company %', new.company_id using errcode = '23514';
    end if;
    select chain_seq, row_hash into max_seq, max_hash from (
        select chain_seq, row_hash from core.sales_delivery where tenant_id = new.tenant_id and company_id = new.company_id
        union all
        select chain_seq, row_hash from core.purchase_receipt where tenant_id = new.tenant_id and company_id = new.company_id) n
     order by chain_seq desc limit 1;
    if h.last_seq <> max_seq or h.last_hash <> max_hash then
        raise exception 'FULFILMENT chain head (seq %) does not match the newest node (seq %)', h.last_seq, max_seq using errcode = '23514';
    end if;
    if new.chain_seq = 1 then
        expected_prev := sha256(convert_to('genesis|' || new.tenant_id::text || '|' || new.company_id::text || '|FULFILMENT|', 'UTF8'));
    else
        select row_hash into expected_prev from (
            select chain_seq, row_hash from core.sales_delivery where tenant_id = new.tenant_id and company_id = new.company_id
            union all
            select chain_seq, row_hash from core.purchase_receipt where tenant_id = new.tenant_id and company_id = new.company_id) n
         where chain_seq = new.chain_seq - 1;
    end if;
    if expected_prev is distinct from new.prev_hash then
        raise exception 'fulfilment document does not link to its predecessor in the chain (seq %)', new.chain_seq using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists sales_delivery_chain on core.sales_delivery;
create constraint trigger sales_delivery_chain after insert on core.sales_delivery deferrable initially deferred for each row execute function core.check_fulfilment_chain();
drop trigger if exists purchase_receipt_chain on core.purchase_receipt;
create constraint trigger purchase_receipt_chain after insert on core.purchase_receipt deferrable initially deferred for each row execute function core.check_fulfilment_chain();

-- the lines of a document are as many as it says (checked at commit)
create or replace function core.check_fulfilment_line_count() returns trigger language plpgsql as $$
declare n bigint;
begin
    if tg_table_name = 'sales_delivery' then
        select count(*) into n from core.sales_delivery_line where tenant_id = new.tenant_id and company_id = new.company_id and delivery_id = new.delivery_id;
    else
        select count(*) into n from core.purchase_receipt_line where tenant_id = new.tenant_id and company_id = new.company_id and receipt_id = new.receipt_id;
    end if;
    if n <> new.line_count then
        raise exception '% has not the line count it says', tg_table_name using errcode = '23514';
    end if;
    return null;
end $$;
drop trigger if exists sales_delivery_lines on core.sales_delivery;
create constraint trigger sales_delivery_lines after insert on core.sales_delivery deferrable initially deferred for each row execute function core.check_fulfilment_line_count();
drop trigger if exists purchase_receipt_lines on core.purchase_receipt;
create constraint trigger purchase_receipt_lines after insert on core.purchase_receipt deferrable initially deferred for each row execute function core.check_fulfilment_line_count();

-- a document is frozen: only its S columns change (the status, set by the reversal commands)
create or replace function core.guard_fulfilment_header() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - 'status') is distinct from (to_jsonb(old) - 'status') then
        raise exception '%: an L1 column cannot change', tg_table_name using errcode = '23000';
    end if;
    if new.status is distinct from old.status and not (old.status = 'posted' and new.status = 'reversed') then
        raise exception '%: status can only change from posted to reversed', tg_table_name using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists sales_delivery_guard on core.sales_delivery;
create trigger sales_delivery_guard before update on core.sales_delivery for each row execute function core.guard_fulfilment_header();
drop trigger if exists purchase_receipt_guard on core.purchase_receipt;
create trigger purchase_receipt_guard before update on core.purchase_receipt for each row execute function core.guard_fulfilment_header();

do $$
declare t text;
begin
    foreach t in array array['sales_delivery', 'sales_delivery_line', 'purchase_receipt', 'purchase_receipt_line'] loop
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
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
    foreach t in array array['sales_delivery_line', 'purchase_receipt_line'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
    end loop;
end $$;

-- The stock role also writes the fulfilment documents, locks the order rows of the command (one updatable column each, 11, 9) and moves the FULFILMENT head.
grant update (status) on core.sales_delivery, core.purchase_receipt to cmd_stock;
grant update (row_version) on core.sales_order, core.purchase_order to cmd_stock;
drop policy if exists chain_head_stock on core.chain_head;
create policy chain_head_stock on core.chain_head as restrictive for update to cmd_stock
    using (chain_type in ('LEDGER', 'STOCK', 'FULFILMENT')) with check (chain_type in ('LEDGER', 'STOCK', 'FULFILMENT'));

insert into platform.schema_migration (version, description)
values ('0039', 'fulfilment: sales deliveries and purchase receipts with lines, the FULFILMENT chain')
on conflict (version) do nothing;

-- ==================== 0040_stock_reversal.sql ====================
-- 0040 reversal of stock documents (10, 6.8; 11, 6.8): the stock role mirrors a stock document with its derived journal and, for the GR/IR line of a receipt, clears the open item of
-- the original against the mirror. That needs what the clearing role has for a reversal: the CLEARING head, the clearing tables, the status of the original journal document and the
-- S columns of an open item. The guard of the open item row is re-created with one more role that may change the S columns (copy of 0018, one condition).

grant insert on core.clearing, core.clearing_item to cmd_stock;
grant update (status, reversed_by_document_id) on core.journal_document to cmd_stock;
grant update (clearing_status, cleared_amount_tc, cleared_amount_lc, cleared_amount_gc, cleared_amount_rc, last_clearing_id) on core.journal_line_open_item to cmd_stock;

drop policy if exists chain_head_stock on core.chain_head;
create policy chain_head_stock on core.chain_head as restrictive for update to cmd_stock
    using (chain_type in ('LEDGER', 'CLEARING', 'STOCK', 'FULFILMENT')) with check (chain_type in ('LEDGER', 'CLEARING', 'STOCK', 'FULFILMENT'));

create or replace function core.guard_journal_line_open_item() returns trigger language plpgsql as $$
declare
    v_year int; v_period int;
    f text;
    l2 constant text[] := array['baseline_date', 'payment_terms_id', 'due_date', 'discount_due_date', 'discount_amount_tc',
                                'payment_block', 'dunning_block', 'payment_reference', 'bank_account_id'];
    s  constant text[] := array['clearing_status', 'cleared_amount_tc', 'cleared_amount_lc', 'cleared_amount_gc', 'cleared_amount_rc', 'last_clearing_id'];
begin
    if (to_jsonb(new) - l2 - s) is distinct from (to_jsonb(old) - l2 - s) then
        raise exception 'journal_line_open_item: an L1 column cannot change' using errcode = '23000';
    end if;
    if (to_jsonb(new) - l2) is distinct from (to_jsonb(old) - l2) and not (pg_has_role(current_user, 'cmd_clearing', 'member') or pg_has_role(current_user, 'cmd_stock', 'member')) then
        raise exception 'journal_line_open_item: the S columns change only by the clearing role' using errcode = '23000';
    end if;
    -- the due date of an open item on a control account stays mandatory (02, 5A, 06, 5.4)
    if new.due_date is null and old.due_date is not null and exists (
        select 1 from core.journal_line l join core.gl_account a on a.tenant_id = l.tenant_id and a.company_id = l.company_id and a.account_id = l.account_id
         where l.tenant_id = new.tenant_id and l.company_id = new.company_id and l.document_id = new.document_id and l.line_no = new.line_no
           and a.open_item_mode = 'CONTROL') then
        raise exception 'ACCOUNT_RULE.DUE_DATE_REQUIRED: the due date of an open item on a control account cannot be cleared' using errcode = '23000';
    end if;
    select fiscal_year, fiscal_period into v_year, v_period from core.journal_line
     where tenant_id = new.tenant_id and company_id = new.company_id and document_id = new.document_id and line_no = new.line_no;
    foreach f in array l2 loop
        if (to_jsonb(new) ->> f) is distinct from (to_jsonb(old) ->> f) then
            perform core.require_l2_log(new.tenant_id, new.company_id, new.document_id, new.line_no, f,
                                        to_jsonb(old) ->> f, to_jsonb(new) ->> f, v_year, v_period, 'LINE_OPEN_ITEM');
        end if;
    end loop;
    return new;
end $$;

insert into platform.schema_migration (version, description)
values ('0040', 'reversal of stock documents: the stock role clears and marks, the open item guard allows it')
on conflict (version) do nothing;

-- ==================== 0041_returns.sql ====================
-- 0041 returns (11, 5.4): sales returns and purchase returns with their lines, nodes of the FULFILMENT chain of 0039. Insert-only, a reversal (not built) inserts mirror rows. The
-- commands run as the stock role. A return line names the delivery line or receipt line it returns. Not here: dropship returns, the credit-note link records.

create table if not exists core.sales_return (
    tenant_id              uuid not null references platform.tenant (tenant_id),
    company_id             uuid not null,
    return_id              uuid not null default gen_random_uuid(),
    return_number          varchar(50) not null,
    number_series_id       uuid not null,
    fiscal_year            int not null,
    sequence_no            bigint not null,
    return_date            date not null,
    customer_partner_id    uuid not null,
    warehouse_id           uuid,
    stock_document_id      uuid,
    status                 core.code not null default 'posted' check (status in ('posted', 'reversed')),     -- S, outside the hash
    reversal_of_return_id  uuid,
    reason_code            core.code,
    origin                 core.code not null default 'LIVE' check (origin in ('LIVE', 'MIGRATED')),
    migration_batch_id     uuid,
    source_system          core.code not null,
    source_document_ref    varchar(100),
    posted_at              timestamptz not null,
    posted_by              varchar(100) not null,
    correlation_id         varchar(100) not null,
    idempotency_key        varchar(100) not null,
    line_count             int not null check (line_count >= 1),
    chain_seq              bigint not null check (chain_seq >= 1),
    prev_hash              core.hash32 not null,
    row_hash               core.hash32 not null,
    line_digest            core.hash32 not null,
    hash_version           smallint not null check (hash_version = 2),
    primary key (tenant_id, company_id, return_id),
    unique (tenant_id, company_id, number_series_id, fiscal_year, sequence_no),
    unique (tenant_id, idempotency_key),
    unique (tenant_id, company_id, chain_seq),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, customer_partner_id) references core.business_partner (tenant_id, partner_id),
    foreign key (tenant_id, company_id, stock_document_id) references core.stock_document (tenant_id, company_id, stock_document_id),
    foreign key (tenant_id, company_id, reversal_of_return_id) references core.sales_return (tenant_id, company_id, return_id),
    check ((origin = 'MIGRATED') = (migration_batch_id is not null))
);

create table if not exists core.sales_return_line (
    tenant_id              uuid not null,
    company_id             uuid not null,
    return_id              uuid not null,
    line_no                int not null check (line_no >= 1),
    delivery_id            uuid not null,
    delivery_line_no       int not null,
    sales_order_id         uuid not null,
    sales_order_line_no    int not null,
    item_id                uuid not null,
    quantity               numeric(19,6) not null,
    unit_code              varchar(3) not null references platform.ref_unit (unit_code),
    base_quantity          numeric(19,6) not null,
    reason_code            core.code not null,
    disposition            core.code not null check (disposition in ('AVAILABLE', 'QUARANTINE', 'BLOCKED', 'SCRAP')),
    warehouse_id           uuid,
    location_id            uuid,
    tracking_id            uuid,
    stock_status           core.code not null default 'AVAILABLE',
    stock_document_line_no int,
    value_lc               numeric(19,4),
    dropship_confirmation_id uuid,
    primary key (tenant_id, company_id, return_id, line_no),
    foreign key (tenant_id, company_id, return_id) references core.sales_return (tenant_id, company_id, return_id),
    foreign key (tenant_id, company_id, delivery_id, delivery_line_no) references core.sales_delivery_line (tenant_id, company_id, delivery_id, line_no),
    foreign key (tenant_id, company_id, sales_order_id, sales_order_line_no) references core.sales_order_line (tenant_id, company_id, sales_order_id, line_no),
    foreign key (tenant_id, item_id) references core.item (tenant_id, item_id)
);
create index if not exists sales_return_line_delivery on core.sales_return_line (tenant_id, company_id, delivery_id, delivery_line_no);
create index if not exists sales_return_line_order on core.sales_return_line (tenant_id, company_id, sales_order_id, sales_order_line_no);

create table if not exists core.purchase_return (
    tenant_id              uuid not null references platform.tenant (tenant_id),
    company_id             uuid not null,
    return_id              uuid not null default gen_random_uuid(),
    return_number          varchar(50) not null,
    number_series_id       uuid not null,
    fiscal_year            int not null,
    sequence_no            bigint not null,
    return_date            date not null,
    supplier_partner_id    uuid not null,
    warehouse_id           uuid,
    stock_document_id      uuid,
    status                 core.code not null default 'posted' check (status in ('posted', 'reversed')),
    reversal_of_return_id  uuid,
    reason_code            core.code,
    origin                 core.code not null default 'LIVE' check (origin in ('LIVE', 'MIGRATED')),
    migration_batch_id     uuid,
    source_system          core.code not null,
    source_document_ref    varchar(100),
    posted_at              timestamptz not null,
    posted_by              varchar(100) not null,
    correlation_id         varchar(100) not null,
    idempotency_key        varchar(100) not null,
    line_count             int not null check (line_count >= 1),
    chain_seq              bigint not null check (chain_seq >= 1),
    prev_hash              core.hash32 not null,
    row_hash               core.hash32 not null,
    line_digest            core.hash32 not null,
    hash_version           smallint not null check (hash_version = 2),
    primary key (tenant_id, company_id, return_id),
    unique (tenant_id, company_id, number_series_id, fiscal_year, sequence_no),
    unique (tenant_id, idempotency_key),
    unique (tenant_id, company_id, chain_seq),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, supplier_partner_id) references core.business_partner (tenant_id, partner_id),
    foreign key (tenant_id, company_id, stock_document_id) references core.stock_document (tenant_id, company_id, stock_document_id),
    foreign key (tenant_id, company_id, reversal_of_return_id) references core.purchase_return (tenant_id, company_id, return_id),
    check ((origin = 'MIGRATED') = (migration_batch_id is not null))
);

create table if not exists core.purchase_return_line (
    tenant_id              uuid not null,
    company_id             uuid not null,
    return_id              uuid not null,
    line_no                int not null check (line_no >= 1),
    receipt_id             uuid not null,
    receipt_line_no        int not null,
    purchase_order_id      uuid not null,
    purchase_order_line_no int not null,
    item_id                uuid not null,
    quantity               numeric(19,6) not null,
    unit_code              varchar(3) not null references platform.ref_unit (unit_code),
    base_quantity          numeric(19,6) not null,
    reason_code            core.code not null,
    disposition            core.code not null default 'AVAILABLE' check (disposition in ('AVAILABLE', 'QUARANTINE', 'BLOCKED', 'SCRAP')),
    warehouse_id           uuid,
    location_id            uuid,
    tracking_id            uuid,
    stock_status           core.code not null default 'AVAILABLE',
    stock_document_line_no int,
    value_lc               numeric(19,4),
    dropship_confirmation_id uuid,
    primary key (tenant_id, company_id, return_id, line_no),
    foreign key (tenant_id, company_id, return_id) references core.purchase_return (tenant_id, company_id, return_id),
    foreign key (tenant_id, company_id, receipt_id, receipt_line_no) references core.purchase_receipt_line (tenant_id, company_id, receipt_id, line_no),
    foreign key (tenant_id, company_id, purchase_order_id, purchase_order_line_no) references core.purchase_order_line (tenant_id, company_id, purchase_order_id, line_no),
    foreign key (tenant_id, item_id) references core.item (tenant_id, item_id)
);
create index if not exists purchase_return_line_receipt on core.purchase_return_line (tenant_id, company_id, receipt_id, receipt_line_no);
create index if not exists purchase_return_line_order on core.purchase_return_line (tenant_id, company_id, purchase_order_id, purchase_order_line_no);

-- ---------------------------------------------------------------------------------------------------------
-- The FULFILMENT chain now runs over the six header tables
-- ---------------------------------------------------------------------------------------------------------
create or replace function core.fulfilment_nodes(p_tenant uuid, p_company uuid) returns table (chain_seq bigint, row_hash bytea) language sql stable as $$
    select chain_seq, row_hash from core.sales_delivery where tenant_id = p_tenant and company_id = p_company
    union all select chain_seq, row_hash from core.purchase_receipt where tenant_id = p_tenant and company_id = p_company
    union all select chain_seq, row_hash from core.sales_return where tenant_id = p_tenant and company_id = p_company
    union all select chain_seq, row_hash from core.purchase_return where tenant_id = p_tenant and company_id = p_company
$$;

create or replace function core.check_fulfilment_chain() returns trigger language plpgsql as $$
declare h core.chain_head%rowtype; max_seq bigint; max_hash bytea; expected_prev bytea;
begin
    select * into h from core.chain_head
     where tenant_id = new.tenant_id and company_id = new.company_id and chain_type = 'FULFILMENT' and scope_key = '';
    if not found then
        raise exception 'no FULFILMENT chain head for company %', new.company_id using errcode = '23514';
    end if;
    select n.chain_seq, n.row_hash into max_seq, max_hash from core.fulfilment_nodes(new.tenant_id, new.company_id) n order by n.chain_seq desc limit 1;
    if h.last_seq <> max_seq or h.last_hash <> max_hash then
        raise exception 'FULFILMENT chain head (seq %) does not match the newest node (seq %)', h.last_seq, max_seq using errcode = '23514';
    end if;
    if new.chain_seq = 1 then
        expected_prev := sha256(convert_to('genesis|' || new.tenant_id::text || '|' || new.company_id::text || '|FULFILMENT|', 'UTF8'));
    else
        select n.row_hash into expected_prev from core.fulfilment_nodes(new.tenant_id, new.company_id) n where n.chain_seq = new.chain_seq - 1;
    end if;
    if expected_prev is distinct from new.prev_hash then
        raise exception 'fulfilment document does not link to its predecessor in the chain (seq %)', new.chain_seq using errcode = '23514';
    end if;
    return null;
end $$;

create or replace function core.check_fulfilment_line_count() returns trigger language plpgsql as $$
declare n bigint;
begin
    if tg_table_name = 'sales_delivery' then
        select count(*) into n from core.sales_delivery_line where tenant_id = new.tenant_id and company_id = new.company_id and delivery_id = new.delivery_id;
    elsif tg_table_name = 'purchase_receipt' then
        select count(*) into n from core.purchase_receipt_line where tenant_id = new.tenant_id and company_id = new.company_id and receipt_id = new.receipt_id;
    elsif tg_table_name = 'sales_return' then
        select count(*) into n from core.sales_return_line where tenant_id = new.tenant_id and company_id = new.company_id and return_id = new.return_id;
    else
        select count(*) into n from core.purchase_return_line where tenant_id = new.tenant_id and company_id = new.company_id and return_id = new.return_id;
    end if;
    if n <> new.line_count then
        raise exception '% has not the line count it says', tg_table_name using errcode = '23514';
    end if;
    return null;
end $$;

do $$
declare t text;
begin
    foreach t in array array['sales_return', 'purchase_return'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_chain', t);
        execute format('create constraint trigger %I after insert on core.%I deferrable initially deferred for each row execute function core.check_fulfilment_chain()', t || '_chain', t);
        execute format('drop trigger if exists %I on core.%I', t || '_lines', t);
        execute format('create constraint trigger %I after insert on core.%I deferrable initially deferred for each row execute function core.check_fulfilment_line_count()', t || '_lines', t);
        execute format('drop trigger if exists %I on core.%I', t || '_guard', t);
        execute format('create trigger %I before update on core.%I for each row execute function core.guard_fulfilment_header()', t || '_guard', t);
    end loop;
    foreach t in array array['sales_return', 'sales_return_line', 'purchase_return', 'purchase_return_line'] loop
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
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
    foreach t in array array['sales_return_line', 'purchase_return_line'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
    end loop;
end $$;
grant update (status) on core.sales_return, core.purchase_return to cmd_stock;

insert into platform.schema_migration (version, description)
values ('0041', 'returns: sales and purchase returns with lines, nodes of the FULFILMENT chain')
on conflict (version) do nothing;

-- ==================== 0042_sales_invoices.sql ====================
-- 0042 sales invoices (11, 6.4, 6.9): the link records of an order-built sales document. The journal document (AR_INVOICE, origin ORDER) is posted by the finance pipeline in the same
-- transaction and binds the link records by its detail_digest (ADR-052); the link records are not chained themselves. Insert-only: a reversal inserts mirror rows. The command runs as the
-- posting role, which gets the two tables and the one updatable column that locks an order row. Not here: credit notes, purchase invoices, the IC columns beyond the id.

create table if not exists core.sales_invoice (
    tenant_id              uuid not null references platform.tenant (tenant_id),
    company_id             uuid not null,
    sales_invoice_id       uuid not null default gen_random_uuid(),
    invoice_kind           core.code not null check (invoice_kind in ('INVOICE', 'CREDIT_NOTE', 'REVERSAL')),
    customer_partner_id    uuid not null,
    invoice_date           date not null,
    due_date               date,
    payment_terms_id       uuid,
    order_currency         char(3) not null references platform.ref_currency (currency_code),
    journal_document_id    uuid not null,
    credits_invoice_id     uuid,
    credit_kind            core.code check (credit_kind in ('RETURN', 'AMOUNT')),
    reversal_of_sales_invoice_id uuid,
    reason_code            core.code,
    invoice_mode           core.code check (invoice_mode in ('CORE_BUILDS', 'APP_SUPPLIES')),
    ic_transaction_id      uuid,
    source_system          core.code not null,
    source_document_ref    varchar(100),
    created_at             timestamptz not null default now(),
    created_by             varchar(100) not null,
    correlation_id         varchar(100) not null,
    idempotency_key        varchar(100) not null,
    primary key (tenant_id, company_id, sales_invoice_id),
    unique (tenant_id, idempotency_key),
    unique (tenant_id, company_id, journal_document_id),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, customer_partner_id) references core.business_partner (tenant_id, partner_id),
    foreign key (tenant_id, company_id, journal_document_id) references core.journal_document (tenant_id, company_id, document_id),
    foreign key (tenant_id, company_id, credits_invoice_id) references core.sales_invoice (tenant_id, company_id, sales_invoice_id),
    foreign key (tenant_id, company_id, reversal_of_sales_invoice_id) references core.sales_invoice (tenant_id, company_id, sales_invoice_id),
    check ((invoice_kind = 'CREDIT_NOTE') = (credits_invoice_id is not null)),
    check ((invoice_kind = 'REVERSAL') = (reversal_of_sales_invoice_id is not null))
);

create table if not exists core.sales_invoice_line (
    tenant_id              uuid not null,
    company_id             uuid not null,
    sales_invoice_id       uuid not null,
    line_no                int not null check (line_no >= 1),
    sales_order_id         uuid not null,
    sales_order_line_no    int not null,
    delivery_id            uuid,
    delivery_line_no       int,
    dropship_confirmation_id uuid,
    quantity               numeric(19,6) not null,
    unit_code              varchar(3) not null references platform.ref_unit (unit_code),
    base_quantity          numeric(19,6) not null,
    unit_price             core.amt not null,
    discount_pct           core.rate not null,
    net_amount             core.amt not null,
    order_unit_price       core.amt,
    order_discount_pct     core.rate,
    tax_code_id            uuid,
    tax_code_version_id    uuid,
    tax_date               date,
    journal_line_no        int not null,
    primary key (tenant_id, company_id, sales_invoice_id, line_no),
    foreign key (tenant_id, company_id, sales_invoice_id) references core.sales_invoice (tenant_id, company_id, sales_invoice_id),
    foreign key (tenant_id, company_id, sales_order_id, sales_order_line_no) references core.sales_order_line (tenant_id, company_id, sales_order_id, line_no),
    foreign key (tenant_id, company_id, delivery_id, delivery_line_no) references core.sales_delivery_line (tenant_id, company_id, delivery_id, line_no),
    check ((delivery_id is null) = (delivery_line_no is null))
);
create index if not exists sales_invoice_line_order on core.sales_invoice_line (tenant_id, company_id, sales_order_id, sales_order_line_no);
create index if not exists sales_invoice_line_delivery on core.sales_invoice_line (tenant_id, company_id, delivery_id, delivery_line_no) where delivery_id is not null;

do $$
declare t text;
begin
    foreach t in array array['sales_invoice', 'sales_invoice_line'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention, cmd_stock, cmd_order', t);
        if exists (select 1 from pg_roles where rolname = 'cmd_closing') then execute format('grant select on core.%I to cmd_closing', t); end if;
        if exists (select 1 from pg_roles where rolname = 'cmd_migration') then execute format('grant select on core.%I to cmd_migration', t); end if;
        execute format('grant insert on core.%I to cmd_post', t);
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
end $$;

-- the posting role locks the order rows of an invoice command through one updatable column (11, 9), like the stock role
grant update (row_version) on core.sales_order, core.purchase_order to cmd_post;

insert into platform.schema_migration (version, description)
values ('0042', 'sales invoices: the link records of an order-built AR document')
on conflict (version) do nothing;

-- ==================== 0043_sales_invoice_reversal.sql ====================
-- 0043 reversal of sales invoices (11, 6.4): an invoice has an AR open item, so its reversal runs as the clearing role (the automatic clearing of 03, 5.7 is written by that role, as for
-- journal-documents:reverse). The role gets the two link tables to write the mirror rows and the one updatable column that locks an order row.

grant insert on core.sales_invoice, core.sales_invoice_line to cmd_clearing;
grant update (row_version) on core.sales_order, core.purchase_order to cmd_clearing;

insert into platform.schema_migration (version, description)
values ('0043', 'reversal of sales invoices: the clearing role writes the mirror link rows')
on conflict (version) do nothing;

-- ==================== 0044_clearing_tax_rows.sql ====================
-- 0044 the clearing role writes the tax rows of a mirror: it reverses every document with an open item (03, 5.7), and the mirror of a taxed document carries the tax rows of the original
-- (02, 7). The role had no grant on them, so a taxed AR or AP document could not be reversed. Found with sales-invoices:reverse (F-IMPL-56), which runs as the clearing role.

grant insert on core.journal_line_tax, core.journal_line_tax_base to cmd_clearing;

insert into platform.schema_migration (version, description)
values ('0044', 'the clearing role writes the tax rows of a mirror document')
on conflict (version) do nothing;

-- ==================== 0045_sales_credit_notes.sql ====================
-- 0045 sales credit notes (11, 6.5, 6.9): the credit note is a row of sales_invoice with the kind CREDIT_NOTE (the columns exist since 0042); its lines name the invoice line they credit and,
-- for a return credit, the return line. Signed: the rows of a credit note are negative, the rows of its reversal positive. Not here: purchase credit notes.

alter table core.sales_invoice_line add column if not exists credits_invoice_line_no int;
alter table core.sales_invoice_line add column if not exists return_id uuid;
alter table core.sales_invoice_line add column if not exists return_line_no int;

do $$
begin
    if not exists (select 1 from pg_constraint where conname = 'sales_invoice_line_return_fk') then
        alter table core.sales_invoice_line add constraint sales_invoice_line_return_fk
            foreign key (tenant_id, company_id, return_id, return_line_no) references core.sales_return_line (tenant_id, company_id, return_id, line_no);
    end if;
    if not exists (select 1 from pg_constraint where conname = 'sales_invoice_line_return_pair') then
        alter table core.sales_invoice_line add constraint sales_invoice_line_return_pair check ((return_id is null) = (return_line_no is null));
    end if;
end $$;
create index if not exists sales_invoice_line_return on core.sales_invoice_line (tenant_id, company_id, return_id, return_line_no) where return_id is not null;

insert into platform.schema_migration (version, description)
values ('0045', 'sales credit notes: the credited invoice line and the return line on the link lines')
on conflict (version) do nothing;

-- ==================== 0046_purchase_invoices.sql ====================
-- 0046 purchase invoices (11, 6.9, 7.2): the link records of a supplier invoice that is matched against purchase order lines and receipts. The journal document (AP_INVOICE, origin ORDER) is posted
-- by the finance pipeline in the same transaction and binds the link records by its detail_digest (ADR-052); the link records are not chained themselves. Insert-only: a reversal or a credit note
-- inserts rows of its own. The command runs as the posting role. The match clears the GR/IR credit of the receipt against the GR/IR debit of the invoice in the same transaction (7.2, 03), so
-- the posting role gets what the stock role got in 0040: the clearing tables, the CLEARING head and the S columns of an open item. Not here: credit notes, reversal, charges, direct receipts.

create table if not exists core.purchase_invoice (
    tenant_id              uuid not null references platform.tenant (tenant_id),
    company_id             uuid not null,
    purchase_invoice_id    uuid not null default gen_random_uuid(),
    invoice_kind           core.code not null check (invoice_kind in ('INVOICE', 'CREDIT_NOTE', 'REVERSAL')),
    supplier_partner_id    uuid not null,
    supplier_invoice_number varchar(100),
    invoice_date           date not null,
    due_date               date,
    currency               char(3) not null references platform.ref_currency (currency_code),
    gross_amount           core.amt not null,
    journal_document_id    uuid not null,
    stock_document_id      uuid,
    credits_invoice_id     uuid,
    credit_kind            core.code check (credit_kind in ('RETURN', 'AMOUNT')),
    reversal_of_purchase_invoice_id uuid,
    reason_code            core.code,
    ic_transaction_id      uuid,
    source_system          core.code not null,
    source_document_ref    varchar(100),
    created_at             timestamptz not null default now(),
    created_by             varchar(100) not null,
    correlation_id         varchar(100) not null,
    idempotency_key        varchar(100) not null,
    primary key (tenant_id, company_id, purchase_invoice_id),
    unique (tenant_id, idempotency_key),
    unique (tenant_id, company_id, journal_document_id),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, supplier_partner_id) references core.business_partner (tenant_id, partner_id),
    foreign key (tenant_id, company_id, journal_document_id) references core.journal_document (tenant_id, company_id, document_id),
    foreign key (tenant_id, company_id, credits_invoice_id) references core.purchase_invoice (tenant_id, company_id, purchase_invoice_id),
    foreign key (tenant_id, company_id, reversal_of_purchase_invoice_id) references core.purchase_invoice (tenant_id, company_id, purchase_invoice_id),
    check ((invoice_kind = 'CREDIT_NOTE') = (credits_invoice_id is not null)),
    check ((invoice_kind = 'REVERSAL') = (reversal_of_purchase_invoice_id is not null)),
    check ((invoice_kind = 'REVERSAL') = (supplier_invoice_number is null))
);
-- a supplier invoice number is used once per supplier and company (7.2, ORDER.DUPLICATE_SUPPLIER_INVOICE)
create unique index if not exists purchase_invoice_supplier_number on core.purchase_invoice (tenant_id, company_id, supplier_partner_id, supplier_invoice_number)
    where invoice_kind in ('INVOICE', 'CREDIT_NOTE');

create table if not exists core.purchase_invoice_line (
    tenant_id              uuid not null,
    company_id             uuid not null,
    purchase_invoice_id    uuid not null,
    line_no                int not null check (line_no >= 1),
    line_kind              core.code not null check (line_kind in ('MATCHED', 'CHARGE')),
    description            varchar(200),
    charge_treatment       core.code check (charge_treatment in ('EXPENSE', 'LANDED_COST')),
    purchase_order_id      uuid,
    purchase_order_line_no int,
    receipt_id             uuid,
    receipt_line_no        int,
    stock_document_id      uuid,
    stock_document_line_no int,
    base_quantity          numeric(19,6) not null,
    unit_price             core.amt not null,
    net_amount             core.amt not null,
    tax_amount             core.amt not null,
    order_unit_price       core.amt,
    match_mode_used        core.code check (match_mode_used in ('THREE_WAY', 'TWO_WAY')),
    tolerance_used         core.rate,
    price_difference_lc    core.amt not null default 0,
    on_hand_part_lc        core.amt not null default 0,
    consumed_part_lc       core.amt not null default 0,
    dropship_part_lc       core.amt not null default 0,
    unreceived_gr_ir_lc    core.amt not null default 0,
    gr_ir_clearing_id      uuid,
    tax_code_id            uuid,
    tax_code_version_id    uuid,
    tax_date               date,
    journal_line_no        int not null,
    credits_invoice_line_no int,
    return_id              uuid,
    return_line_no         int,
    primary key (tenant_id, company_id, purchase_invoice_id, line_no),
    foreign key (tenant_id, company_id, purchase_invoice_id) references core.purchase_invoice (tenant_id, company_id, purchase_invoice_id),
    foreign key (tenant_id, company_id, purchase_order_id, purchase_order_line_no) references core.purchase_order_line (tenant_id, company_id, purchase_order_id, line_no),
    foreign key (tenant_id, company_id, receipt_id, receipt_line_no) references core.purchase_receipt_line (tenant_id, company_id, receipt_id, line_no),
    check ((purchase_order_id is null) = (purchase_order_line_no is null)),
    check ((receipt_id is null) = (receipt_line_no is null)),
    check ((line_kind = 'CHARGE') = (charge_treatment is not null))
);
create index if not exists purchase_invoice_line_order on core.purchase_invoice_line (tenant_id, company_id, purchase_order_id, purchase_order_line_no) where purchase_order_id is not null;
create index if not exists purchase_invoice_line_receipt on core.purchase_invoice_line (tenant_id, company_id, receipt_id, receipt_line_no) where receipt_id is not null;

do $$
declare t text;
begin
    foreach t in array array['purchase_invoice', 'purchase_invoice_line'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention, cmd_stock, cmd_order', t);
        if exists (select 1 from pg_roles where rolname = 'cmd_closing') then execute format('grant select on core.%I to cmd_closing', t); end if;
        if exists (select 1 from pg_roles where rolname = 'cmd_migration') then execute format('grant select on core.%I to cmd_migration', t); end if;
        execute format('grant insert on core.%I to cmd_post', t);
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
end $$;

-- the match clears GR/IR items in the transaction of the invoice: the clearing tables, the S columns of an open item and the CLEARING head (as 0040 gave the stock role)
grant insert on core.clearing, core.clearing_item to cmd_post;
grant update (clearing_status, cleared_amount_tc, cleared_amount_lc, cleared_amount_gc, cleared_amount_rc, last_clearing_id) on core.journal_line_open_item to cmd_post;

drop policy if exists chain_head_post on core.chain_head;
create policy chain_head_post on core.chain_head as restrictive for update to cmd_post
    using (chain_type in ('LEDGER', 'VAT_RETURN', 'CLEARING')) with check (chain_type in ('LEDGER', 'VAT_RETURN', 'CLEARING'));

-- the guard of the open item row (copy of 0040) lets one more role change the S columns
create or replace function core.guard_journal_line_open_item() returns trigger language plpgsql as $$
declare
    v_year int; v_period int;
    f text;
    l2 constant text[] := array['baseline_date', 'payment_terms_id', 'due_date', 'discount_due_date', 'discount_amount_tc',
                                'payment_block', 'dunning_block', 'payment_reference', 'bank_account_id'];
    s  constant text[] := array['clearing_status', 'cleared_amount_tc', 'cleared_amount_lc', 'cleared_amount_gc', 'cleared_amount_rc', 'last_clearing_id'];
begin
    if (to_jsonb(new) - l2 - s) is distinct from (to_jsonb(old) - l2 - s) then
        raise exception 'journal_line_open_item: an L1 column cannot change' using errcode = '23000';
    end if;
    if (to_jsonb(new) - l2) is distinct from (to_jsonb(old) - l2)
       and not (pg_has_role(current_user, 'cmd_clearing', 'member') or pg_has_role(current_user, 'cmd_stock', 'member') or pg_has_role(current_user, 'cmd_post', 'member')) then
        raise exception 'journal_line_open_item: the S columns change only by the clearing role' using errcode = '23000';
    end if;
    -- the due date of an open item on a control account stays mandatory (02, 5A, 06, 5.4)
    if new.due_date is null and old.due_date is not null and exists (
        select 1 from core.journal_line l join core.gl_account a on a.tenant_id = l.tenant_id and a.company_id = l.company_id and a.account_id = l.account_id
         where l.tenant_id = new.tenant_id and l.company_id = new.company_id and l.document_id = new.document_id and l.line_no = new.line_no
           and a.open_item_mode = 'CONTROL') then
        raise exception 'ACCOUNT_RULE.DUE_DATE_REQUIRED: the due date of an open item on a control account cannot be cleared' using errcode = '23000';
    end if;
    select fiscal_year, fiscal_period into v_year, v_period from core.journal_line
     where tenant_id = new.tenant_id and company_id = new.company_id and document_id = new.document_id and line_no = new.line_no;
    foreach f in array l2 loop
        if (to_jsonb(new) ->> f) is distinct from (to_jsonb(old) ->> f) then
            perform core.require_l2_log(new.tenant_id, new.company_id, new.document_id, new.line_no, f,
                                        to_jsonb(old) ->> f, to_jsonb(new) ->> f, v_year, v_period, 'LINE_OPEN_ITEM');
        end if;
    end loop;
    return new;
end $$;

insert into platform.schema_migration (version, description)
values ('0046', 'purchase invoices: the link records of a matched supplier invoice, the posting role clears GR/IR items')
on conflict (version) do nothing;

-- ==================== 0047_purchase_invoice_cost_adjustment.sql ====================
-- 0047 cost adjustment of a purchase invoice (11, 7.2; 10, 5.6, 6.6): a supplier invoice whose value differs from the receipt value posts the difference to inventory and cost of goods sold, and the
-- part on hand is a COST_ADJUST movement of a STOCK_COST_ADJUSTMENT document that uses the journal document of the invoice as its derived journal (external journal mode, ADR-052). The invoice
-- runs as the posting role, so that role gets what the stock role has for a document: the two stock tables and the STOCK head (the CHAIN head policy is re-created, copy of 0046 with one more type).

grant insert on core.stock_document, core.stock_movement to cmd_post;

drop policy if exists chain_head_post on core.chain_head;
create policy chain_head_post on core.chain_head as restrictive for update to cmd_post
    using (chain_type in ('LEDGER', 'VAT_RETURN', 'CLEARING', 'STOCK')) with check (chain_type in ('LEDGER', 'VAT_RETURN', 'CLEARING', 'STOCK'));

insert into platform.schema_migration (version, description)
values ('0047', 'purchase invoice cost adjustment: the posting role writes stock documents and moves the STOCK head')
on conflict (version) do nothing;

-- ==================== 0048_purchase_invoice_reversal.sql ====================
-- 0048 reversal of purchase invoices (11, 7.4): a supplier invoice has an AP open item and GR/IR items that its own clearing cleared, so its reversal runs as the clearing role (the reset of that
-- clearing and the automatic clearing of 03, 5.7 are written by that role). The role gets the two link tables for the mirror rows and, for the mirror of the cost adjustment (a STOCK_REVERSAL
-- document with COST_ADJUST lines, 10, 5.5), the two stock tables, the status of the original stock document and the STOCK head.

grant insert on core.purchase_invoice, core.purchase_invoice_line, core.stock_document, core.stock_movement to cmd_clearing;
grant update (status, reversed_by_stock_document_id) on core.stock_document to cmd_clearing;

drop policy if exists chain_head_clearing on core.chain_head;
create policy chain_head_clearing on core.chain_head as restrictive for update to cmd_clearing
    using (chain_type in ('LEDGER', 'CLEARING', 'STOCK')) with check (chain_type in ('LEDGER', 'CLEARING', 'STOCK'));

insert into platform.schema_migration (version, description)
values ('0048', 'reversal of purchase invoices: the clearing role writes the mirror link rows and the mirror of the cost adjustment')
on conflict (version) do nothing;

-- ==================== 0049_invoice_issue_record.sql ====================
-- 0049 invoice issue evidence (12, 11, 22, delta 1): which file of an invoice or credit note went out, and when. Insert-only; one invoice can have several records (re-issues).
-- Exactly one of invoice_id (the link record of an order-built invoice or credit note: sales_invoice or purchase_invoice, told apart by invoice_kind, so no foreign key) and document_id
-- (the journal document of a direct invoice or credit note, AR_INVOICE, AR_CREDIT, AP_INVOICE, AP_CREDIT). The command runs as the posting role. The file itself is never held by the core.

create table if not exists core.invoice_issue_record (
    tenant_id          uuid not null references platform.tenant (tenant_id),
    company_id         uuid not null,
    issue_id           uuid not null default gen_random_uuid(),
    invoice_kind       core.code not null check (invoice_kind in ('SALES', 'PURCHASE')),
    invoice_id         uuid,
    document_id        uuid,
    format             varchar(20) not null,
    document_reference varchar(500) not null,
    document_sha256    core.hash32 not null,
    issued_at          timestamptz not null,
    delivery_channel   core.code not null check (delivery_channel in ('EMAIL', 'PEPPOL', 'PORTAL', 'POST', 'OTHER')),
    recorded_by        varchar(100) not null,
    source_system      core.code not null,
    correlation_id     varchar(100) not null,
    idempotency_key    varchar(100) not null,
    created_at         timestamptz not null default now(),
    primary key (tenant_id, company_id, issue_id),
    unique (tenant_id, idempotency_key),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, company_id, document_id) references core.journal_document (tenant_id, company_id, document_id),
    check ((invoice_id is null) <> (document_id is null))
);
create index if not exists invoice_issue_invoice on core.invoice_issue_record (tenant_id, company_id, invoice_kind, invoice_id) where invoice_id is not null;
create index if not exists invoice_issue_document on core.invoice_issue_record (tenant_id, company_id, document_id) where document_id is not null;

do $$
declare t text := 'invoice_issue_record';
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
    execute format('grant insert on core.%I to cmd_post', t);
    execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
    execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
    execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
    execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
end $$;

insert into platform.schema_migration (version, description)
values ('0049', 'invoice issue evidence: invoice_issue_record')
on conflict (version) do nothing;

-- ==================== 0050_consolidation_settings.sql ====================
-- 0050 consolidation settings (23, 3.1, ADR-224): ownership and method per company, versioned by effective_from, insert-only, written by the configuration role.
-- The rules that need other tables (group membership, parent in the same group, no cycle, translation method against the currencies) are checked by the command.

create table if not exists core.company_consolidation_setting_version (
    tenant_id             uuid not null references platform.tenant (tenant_id),
    company_id            uuid not null,
    effective_from        date not null,
    parent_company_id     uuid,
    ownership_pct         core.rate,
    consolidation_method  core.code not null check (consolidation_method in ('FULL', 'PROPORTIONAL', 'EQUITY', 'NOT_CONSOLIDATED')),
    translation_method    core.code not null check (translation_method in ('NONE', 'CURRENT_RATE', 'TEMPORAL')),
    created_at            timestamptz not null default now(),
    created_by            varchar(100) not null,
    primary key (tenant_id, company_id, effective_from),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, parent_company_id) references core.company (tenant_id, company_id),
    check (parent_company_id is null or parent_company_id <> company_id),
    check ((parent_company_id is null) = (ownership_pct is null)),
    check (ownership_pct is null or (ownership_pct > 0 and ownership_pct <= 100))
);

do $$
declare t text := 'company_consolidation_setting_version';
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
    execute format('grant insert on core.%I to cmd_config', t);
    execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
    execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
    execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
    execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
end $$;

insert into platform.schema_migration (version, description)
values ('0050', 'consolidation settings: company_consolidation_setting_version')
on conflict (version) do nothing;

-- ==================== 0051_purchase_invoice_coverage.sql ====================
-- 0051 coverage of an invoice before receipt (11, 7.1, 7.2): a supplier invoice for goods that are not received yet (a TWO_WAY line) leaves a GR/IR debit that waits for the receipt. When a receipt
-- arrives, its first units cover the invoiced quantity and are valued at the invoice value (cost source INVOICE), and the receipt clears the GR/IR debit of the invoice in the same transaction.
-- One row says how much of an invoice line a receipt line covers and at what value. Insert-only: the reversal of the receipt inserts rows with the opposite sign. The receipt is posted by the stock
-- role, which writes the rows.

create table if not exists core.purchase_invoice_coverage (
    tenant_id              uuid not null references platform.tenant (tenant_id),
    company_id             uuid not null,
    coverage_id            uuid not null default gen_random_uuid(),
    purchase_invoice_id    uuid not null,
    invoice_line_no        int not null,
    receipt_id             uuid not null,
    receipt_line_no        int not null,
    covered_quantity       numeric(19,6) not null check (covered_quantity <> 0),
    covered_value_lc       core.amt not null,
    clearing_id            uuid,
    created_at             timestamptz not null default now(),
    created_by             varchar(100) not null,
    correlation_id         varchar(100) not null,
    primary key (tenant_id, company_id, coverage_id),
    foreign key (tenant_id, company_id, purchase_invoice_id, invoice_line_no) references core.purchase_invoice_line (tenant_id, company_id, purchase_invoice_id, line_no),
    foreign key (tenant_id, company_id, receipt_id, receipt_line_no) references core.purchase_receipt_line (tenant_id, company_id, receipt_id, line_no)
);
create index if not exists purchase_invoice_coverage_invoice on core.purchase_invoice_coverage (tenant_id, company_id, purchase_invoice_id, invoice_line_no);
create index if not exists purchase_invoice_coverage_receipt on core.purchase_invoice_coverage (tenant_id, company_id, receipt_id, receipt_line_no);

do $$
declare t text := 'purchase_invoice_coverage';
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
values ('0051', 'coverage of an invoice before receipt: which units of a receipt line cover which invoice line, at the invoice value')
on conflict (version) do nothing;

-- ==================== 0052_group_chart.sql ====================
-- 0052 group chart of accounts (07, 6.4, 23, 4, ADR-017, ADR-227): group_chart_account, pattern M (current state, row_version, every change in master_change_log), written by cmd_config.
-- translation_rate_basis is read by the consolidation app only; null means the default of the account type. The mapping of company accounts (account_group_mapping, V) is a later slice.
-- The generic master commands address a row by one id, so the table has group_account_id as key with the group in a unique pair (tenant_id, group_id, code).

create table if not exists core.group_chart_account (
    tenant_id              uuid not null references platform.tenant (tenant_id),
    group_account_id       uuid not null default gen_random_uuid(),
    group_id               uuid not null,
    code                   core.code not null,
    name                   varchar(100) not null,
    account_type           core.code not null check (account_type in ('ASSET', 'LIABILITY', 'EQUITY', 'REVENUE', 'EXPENSE')),
    translation_rate_basis core.code check (translation_rate_basis in ('CLOSING', 'AVERAGE', 'HISTORICAL')),
    active                 boolean not null default true,
    row_version            bigint not null default 1,
    created_at             timestamptz not null default now(),
    created_by             varchar(100) not null,
    updated_at             timestamptz not null default now(),
    updated_by             varchar(100) not null,
    primary key (tenant_id, group_account_id),
    unique (tenant_id, group_id, code),
    unique (tenant_id, group_id, group_account_id),
    foreign key (tenant_id, group_id) references core.company_group (tenant_id, group_id)
);

do $$
declare t text := 'group_chart_account';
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
    execute format('grant insert on core.%I to cmd_config', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
    execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
    execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
end $$;
grant update (code, name, translation_rate_basis, active, row_version, updated_at, updated_by) on core.group_chart_account to cmd_config;

insert into platform.schema_migration (version, description)
values ('0052', 'group chart of accounts: group_chart_account')
on conflict (version) do nothing;

-- ==================== 0053_account_group_mapping.sql ====================
-- 0053 account_group_mapping (07, 6.4, 23, 4, ADR-227), pattern V: the mapping of a company account to a group account, effective-dated, one group account per company account at a time
-- (no overlap, like group_membership). Insert-only but for valid_to: the command closes the open row when a later mapping starts. The rule that the group account belongs to the group of the
-- company at valid_from needs two tables and is the command's (CONFIG.GROUP_ACCOUNT_OTHER_GROUP).

create table if not exists core.account_group_mapping (
    tenant_id        uuid not null references platform.tenant (tenant_id),
    company_id       uuid not null,
    account_id       uuid not null,
    valid_from       date not null,
    group_account_id uuid not null,
    valid_to         date,
    created_at       timestamptz not null default now(),
    created_by       varchar(100) not null,
    primary key (tenant_id, company_id, account_id, valid_from),
    foreign key (tenant_id, company_id, account_id) references core.gl_account (tenant_id, company_id, account_id),
    foreign key (tenant_id, group_account_id) references core.group_chart_account (tenant_id, group_account_id),
    check (valid_to is null or valid_to > valid_from),
    exclude using gist (tenant_id with =, company_id with =, account_id with =, daterange(valid_from, valid_to, '[)') with &&)
);
create index if not exists account_group_mapping_group_account on core.account_group_mapping (tenant_id, group_account_id);

create or replace function core.guard_account_group_mapping() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - 'valid_to') is distinct from (to_jsonb(old) - 'valid_to') or old.valid_to is not null or new.valid_to is null then
        raise exception 'account_group_mapping: only an open row can get its valid_to' using errcode = '23000';
    end if;
    return new;
end $$;

do $$
declare t text := 'account_group_mapping';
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
    execute format('grant insert on core.%I to cmd_config', t);
    execute format('drop trigger if exists %I on core.%I', t || '_guard', t);
    execute format('create trigger %I before update on core.%I for each row execute function core.guard_account_group_mapping()', t || '_guard', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
    execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
    execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
end $$;
grant update (valid_to) on core.account_group_mapping to cmd_config;

insert into platform.schema_migration (version, description)
values ('0053', 'account_group_mapping: company account to group account, effective-dated')
on conflict (version) do nothing;

-- ==================== 0054_ic_order_link.sql ====================
-- 0054 ic_order_link (11, 6.7, ADR-016): one row per intercompany order pair, the sales order of the seller and the purchase order of the buyer, linked by the ic_transaction_id that both orders
-- carry. Insert-only: ic-orders:change changes the orders, not the link. An order belongs to at most one pair (the two unique keys). Written by the order role.

create table if not exists core.ic_order_link (
    tenant_id           uuid not null references platform.tenant (tenant_id),
    ic_transaction_id   uuid not null,
    sales_company_id    uuid not null,
    sales_order_id      uuid not null,
    purchase_company_id uuid not null,
    purchase_order_id   uuid not null,
    created_at          timestamptz not null default now(),
    created_by          varchar(100) not null,
    correlation_id      varchar(100) not null,
    idempotency_key     varchar(100) not null,
    primary key (tenant_id, ic_transaction_id),
    unique (tenant_id, sales_company_id, sales_order_id),
    unique (tenant_id, purchase_company_id, purchase_order_id),
    unique (tenant_id, idempotency_key),
    foreign key (tenant_id, sales_company_id, sales_order_id) references core.sales_order (tenant_id, company_id, sales_order_id),
    foreign key (tenant_id, purchase_company_id, purchase_order_id) references core.purchase_order (tenant_id, company_id, purchase_order_id),
    check (sales_company_id <> purchase_company_id)
);

do $$
declare t text := 'ic_order_link';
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
    execute format('grant insert on core.%I to cmd_order', t);
    execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
    execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
    execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
    execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
end $$;

insert into platform.schema_migration (version, description)
values ('0054', 'ic_order_link: the link of an intercompany order pair')
on conflict (version) do nothing;

-- ==================== 0055_legacy_tax_summary.sql ====================
-- 0055 legacy_tax_summary (13, 3.6, Q1): the legacy VAT of the part of a VAT period before a migration cutover. A row is one result row of a return (a box, an EC list row or an OSS row)
-- with its base and tax amounts and the legacy ledger amounts of the VAT account. Created by the commit of a migration batch (area LEGACY_TAX), reported by the first return of the
-- period (reported_in_return_id, S), deleted only by the rollback of its batch while it is not reported.

create table if not exists core.legacy_tax_summary (
    tenant_id             uuid not null references platform.tenant (tenant_id),
    company_id            uuid not null,
    summary_id            uuid not null default gen_random_uuid(),
    batch_id              uuid not null,
    registration_id       uuid not null,
    fiscal_year           int not null,
    vat_period_no         smallint not null check (vat_period_no >= 1),
    return_type           core.code not null check (return_type in ('STANDARD', 'EC_LIST', 'OSS', 'IOSS')),
    row_type              core.code not null check (row_type in ('BOX', 'EC_LIST', 'OSS')),
    box_code              core.code,
    partner_id            uuid,
    partner_vat_id        varchar(30),
    country_code          char(2),
    category              core.code check (category in ('GOODS', 'SERVICES', 'TRIANGULATION')),
    rate                  core.rate,
    supply_kind           core.code check (supply_kind in ('GOODS', 'SERVICES')),
    currency_code         char(3) not null references platform.ref_currency (currency_code),
    base_amount           core.amt not null,
    tax_amount            core.amt not null,
    vat_account_id        uuid,
    ledger_lc             core.amt not null default 0,
    ledger_gc             core.amt not null default 0,
    ledger_rc             core.amt,
    legacy_ref            varchar(100) not null,
    reported_in_return_id uuid,                                    -- S
    created_at            timestamptz not null default now(),
    created_by            varchar(100) not null,
    primary key (tenant_id, company_id, summary_id),
    unique (tenant_id, batch_id, legacy_ref),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, batch_id) references core.migration_batch (tenant_id, batch_id),
    foreign key (tenant_id, company_id, registration_id) references core.company_vat_registration (tenant_id, company_id, registration_id),
    foreign key (tenant_id, company_id, vat_account_id) references core.gl_account (tenant_id, company_id, account_id),
    foreign key (tenant_id, company_id, reported_in_return_id) references core.vat_return (tenant_id, company_id, return_id),
    check ((return_type = 'STANDARD' and row_type = 'BOX') or (return_type = 'EC_LIST' and row_type = 'EC_LIST') or (return_type in ('OSS', 'IOSS') and row_type = 'OSS')),
    check (row_type <> 'BOX' or (box_code is not null and partner_id is null and partner_vat_id is null and country_code is null and category is null and rate is null and supply_kind is null)),
    check (row_type <> 'EC_LIST' or (box_code is null and partner_id is not null and country_code is not null and category is not null and rate is null and supply_kind is null)),
    check (row_type <> 'OSS' or (box_code is null and partner_id is null and partner_vat_id is null and country_code is not null and category is null and rate is not null and supply_kind is not null))
);
create index if not exists legacy_tax_summary_period on core.legacy_tax_summary (tenant_id, company_id, registration_id, return_type, fiscal_year, vat_period_no);
create index if not exists legacy_tax_summary_batch on core.legacy_tax_summary (tenant_id, batch_id);

-- only the report marker changes, once; a reported row is never deleted
create or replace function core.guard_legacy_tax_summary() returns trigger language plpgsql as $$
begin
    if tg_op = 'DELETE' then
        if old.reported_in_return_id is not null then
            raise exception 'a legacy tax summary row that a return reported is not deleted' using errcode = '23514';
        end if;
        return old;
    end if;
    if old.reported_in_return_id is not null then
        raise exception 'a legacy tax summary row is reported once' using errcode = '23514';
    end if;
    if (to_jsonb(new) - 'reported_in_return_id') is distinct from (to_jsonb(old) - 'reported_in_return_id') then
        raise exception 'only reported_in_return_id of a legacy tax summary row changes' using errcode = '23514';
    end if;
    return new;
end $$;

do $$
declare t text := 'legacy_tax_summary';
begin
    execute format('alter table core.%I enable row level security', t);
    execute format('alter table core.%I force row level security', t);
    if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
        execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
    end if;
    execute format('revoke all on core.%I from public', t);
    execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention, cmd_stock, cmd_order', t);
    if exists (select 1 from pg_roles where rolname = 'cmd_closing') then execute format('grant select on core.%I to cmd_closing', t); end if;
    execute format('grant select, insert, delete on core.%I to cmd_migration', t);
    execute format('grant update (reported_in_return_id) on core.%I to cmd_post', t);
    execute format('drop trigger if exists %I on core.%I', t || '_guard', t);
    execute format('create trigger %I before update or delete on core.%I for each row execute function core.guard_legacy_tax_summary()', t || '_guard', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
    execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
end $$;

insert into platform.schema_migration (version, description)
values ('0055', 'legacy_tax_summary: the legacy VAT of a partial VAT period at a migration cutover')
on conflict (version) do nothing;

-- ==================== 0056_search.sql ====================
-- 0056 search (09, 2.4.1, 5.3, 20 section 8, ADR-214): the logical operator `contains`, a literal substring that is case- and accent-insensitive.
-- Both sides are normalised by one function, core.search_norm: Unicode NFKD, combining marks removed, lower case, runs of white space collapsed to one blank, trimmed.
-- The pattern of a search is built by core.search_pattern: the normalised value with the characters of LIKE (backslash, percent, underscore) escaped AFTER the
-- normalisation, because NFKD can produce a percent sign (U+FF05), and wrapped in percent signs. So the value is never a pattern (2.4.1).
-- Deviation from 20, section 8: the spec has the core compute a normalised column in application code. Here the database computes the same normalisation in an immutable function
-- and the reference platform indexes the expression with a trigram index: no extra column to keep in step with the L2 fields, and nothing to clear at anonymisation, because the index follows the
-- source column (the search column of a personal-data field is personal data, 2.4.1). The indexes are created only when pg_trgm is available; without them the search is correct, but scans.

create or replace function core.search_norm(v text) returns text
language sql immutable strict parallel safe as $$
    select btrim(regexp_replace(lower(regexp_replace(normalize(v, NFKD), '[̀-ͯ]', '', 'g')), '\s+', ' ', 'g'))
$$;

create or replace function core.search_pattern(v text) returns text
language sql immutable strict parallel safe as $$
    select '%' || replace(replace(replace(core.search_norm(v), E'\\', E'\\\\'), '%', E'\\%'), '_', E'\\_') || '%'
$$;

grant execute on function core.search_norm(text), core.search_pattern(text) to public;

do $$
declare
    ns text;
    spec text[];
    specs text[][] := array[
        array['jd_search_header', 'journal_document', 'header_text'],
        array['jd_search_external', 'journal_document', 'external_reference'],
        array['jd_search_source_ref', 'journal_document', 'source_document_ref'],
        array['bpp_search_legal_name', 'business_partner_pii', 'legal_name'],
        array['bpp_search_trade_name', 'business_partner_pii', 'trade_name'],
        array['bpp_search_address_1', 'business_partner_pii', 'address_line_1'],
        array['bpp_search_address_2', 'business_partner_pii', 'address_line_2'],
        array['bpp_search_postal_code', 'business_partner_pii', 'postal_code'],
        array['bpp_search_city', 'business_partner_pii', 'city'],
        array['bpp_search_email', 'business_partner_pii', 'email']];
begin
    begin
        create extension if not exists pg_trgm;
    exception when others then
        raise notice 'pg_trgm is not available: the search indexes of 0056 are not created';
    end;
    select n.nspname into ns from pg_extension e join pg_namespace n on n.oid = e.extnamespace where e.extname = 'pg_trgm';
    if ns is null then return; end if;
    foreach spec slice 1 in array specs loop
        execute format('create index if not exists %I on core.%I using gin (core.search_norm(%I) %I.gin_trgm_ops)', spec[1], spec[2], spec[3], ns);
    end loop;
end $$;

insert into platform.schema_migration (version, description)
values ('0056', 'search: core.search_norm and core.search_pattern, trigram expression indexes for contains')
on conflict (version) do nothing;

-- ==================== 0057_read_log_jobs.sql ====================
-- 0057 the jobs of the read access log (09, 5.2, Q6, 12, 4.6): the purge of read_access_log after read_log_retention_days, and the daily event access.summary.
-- read_log_retention_days is a tenant setting (Q6). Null means the longest retention rule of the tenant (the rules of the class READ_LOG, else of any class).
-- read_log_summary_state holds the last day that access.summary was written for (UTC), so a day is summarised once and the purge never deletes a day that has not been summarised.
-- Both jobs run as the retention role. It already deletes from read_access_log and outbox_event (0033, 0006); it now also takes outbox positions and appends the summary event, like the
-- command roles do (15, 5.2). The job is the only writer of access.summary, and reads still write no event (A6).

alter table core.tenant_setting add column if not exists read_log_retention_days int check (read_log_retention_days >= 1);

create table if not exists core.read_log_summary_state (
    tenant_id         uuid not null,
    summarised_through date not null,
    updated_at        timestamptz not null default now(),
    primary key (tenant_id),
    foreign key (tenant_id) references platform.tenant (tenant_id)
);

do $$
declare t text := 'read_log_summary_state';
begin
    execute format('alter table core.%I enable row level security', t);
    execute format('alter table core.%I force row level security', t);
    if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
        execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
    end if;
    execute format('revoke all on core.%I from public', t);
    execute format('grant select on core.%I to cmd_read, cmd_retention', t);
    execute format('grant insert on core.%I to cmd_retention', t);
    execute format('grant update (summarised_through, updated_at) on core.%I to cmd_retention', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
    execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
    execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
end $$;

-- the summary state only moves forward
create or replace function core.guard_read_log_summary_state() returns trigger language plpgsql as $$
begin
    if new.summarised_through < old.summarised_through then
        raise exception 'read_log_summary_state: summarised_through only moves forward' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists read_log_summary_state_guard on core.read_log_summary_state;
create trigger read_log_summary_state_guard before update on core.read_log_summary_state
    for each row execute function core.guard_read_log_summary_state();

grant insert on core.outbox_event to cmd_retention;
grant update (last_position) on core.outbox_head to cmd_retention;
grant select on core.outbox_head to cmd_retention;

insert into platform.schema_migration (version, description)
values ('0057', 'read access log jobs: read_log_retention_days, read_log_summary_state, event insert for the retention role')
on conflict (version) do nothing;

-- ==================== 0058_extensions.sql ====================
-- 0058 extension attributes (15, 3.2, 3.5, 3.6, 3.6a, 4): the namespaces of the apps, the definitions of attributes, their values and the version counter of a (record, namespace).
-- Configuration data (M): the configuration role writes it with master_change_log rows and events. No core rule reads a value (15, 4.2). A value row exists only while the value is set:
-- clearing deletes the row, and the history is master_change_log. The counter never decreases and is never deleted (E7). Not here: the anonymisation clear of is_pii values (12, 4.3).
-- extension_max_definitions (07, 5.2) is a tenant setting, default 50.

alter table core.tenant_setting add column if not exists extension_max_definitions int not null default 50 check (extension_max_definitions >= 1);

create table if not exists core.app_namespace (
    tenant_id  uuid not null references platform.tenant (tenant_id),
    namespace  core.code not null check (namespace ~ '^[a-z][a-z0-9_]{1,49}$' and namespace <> 'core'),
    app_id     uuid not null,
    created_at timestamptz not null default now(),
    created_by varchar(100) not null,
    primary key (tenant_id, namespace),
    foreign key (tenant_id, app_id) references core.app_registration (tenant_id, app_id)
);

create table if not exists core.extension_definition (
    tenant_id          uuid not null references platform.tenant (tenant_id),
    definition_id      uuid not null default gen_random_uuid(),
    entity_type        core.code not null,
    namespace          core.code not null,
    attr_key           core.code not null check (attr_key ~ '^[a-z][a-z0-9_]{0,49}$'),
    data_type          core.code not null check (data_type in ('TEXT', 'DECIMAL', 'DATE', 'BOOLEAN', 'REF')),
    max_length         int check (max_length between 1 and 4000),
    decimal_precision  int check (decimal_precision between 1 and 28),
    decimal_scale      int check (decimal_scale between 0 and 8),
    allowed_values     jsonb,
    ref_entity_type    core.code,
    is_pii             boolean not null default false,
    is_required_on_create boolean not null default false check (not is_required_on_create),
    active             boolean not null default true,
    row_version        bigint not null default 1,
    created_at         timestamptz not null default now(),
    created_by         varchar(100) not null,
    updated_at         timestamptz not null default now(),
    updated_by         varchar(100) not null,
    primary key (tenant_id, definition_id),
    unique (tenant_id, entity_type, namespace, attr_key),
    foreign key (tenant_id, namespace) references core.app_namespace (tenant_id, namespace),
    check ((data_type = 'REF') = (ref_entity_type is not null)),
    check (allowed_values is null or data_type = 'TEXT'),
    check (max_length is null or data_type = 'TEXT'),
    check ((decimal_precision is null and decimal_scale is null) or data_type = 'DECIMAL')
);

create table if not exists core.extension_value (
    tenant_id     uuid not null,
    definition_id uuid not null,
    entity_key    varchar(200) not null,
    version_stamp bigint not null,
    company_id    uuid,
    value_text    text,
    value_decimal numeric(28, 8),
    value_date    date,
    value_bool    boolean,
    value_ref     text,
    primary key (tenant_id, definition_id, entity_key),
    foreign key (tenant_id, definition_id) references core.extension_definition (tenant_id, definition_id),
    -- exactly one value column is set, as the definition gives
    check (num_nonnulls(value_text, value_decimal, value_date, value_bool, value_ref) = 1)
);
create index if not exists extension_value_text on core.extension_value (tenant_id, definition_id, value_text) where value_text is not null;
create index if not exists extension_value_decimal on core.extension_value (tenant_id, definition_id, value_decimal) where value_decimal is not null;
create index if not exists extension_value_date on core.extension_value (tenant_id, definition_id, value_date) where value_date is not null;
create index if not exists extension_value_entity on core.extension_value (tenant_id, entity_key);

create table if not exists core.extension_counter (
    tenant_id   uuid not null references platform.tenant (tenant_id),
    entity_type core.code not null,
    entity_key  varchar(200) not null,
    namespace   core.code not null,
    counter     bigint not null default 0 check (counter >= 0),
    updated_at  timestamptz not null default now(),
    primary key (tenant_id, entity_type, entity_key, namespace)
);

-- the identity of a definition never changes, and is_pii is locked once a value exists (EXT.DEFINITION_LOCKED)
create or replace function core.guard_extension_definition() returns trigger language plpgsql as $$
begin
    if (new.entity_type, new.namespace, new.attr_key, new.data_type, new.ref_entity_type, new.created_by)
       is distinct from (old.entity_type, old.namespace, old.attr_key, old.data_type, old.ref_entity_type, old.created_by) then
        raise exception 'extension_definition: entity type, namespace, key and data type never change' using errcode = '23000';
    end if;
    if new.is_pii is distinct from old.is_pii and exists (select 1 from core.extension_value v where v.tenant_id = old.tenant_id and v.definition_id = old.definition_id) then
        raise exception 'extension_definition: is_pii cannot change once a value exists' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists extension_definition_guard on core.extension_definition;
create trigger extension_definition_guard before update on core.extension_definition
    for each row execute function core.guard_extension_definition();

-- the counter only moves forward (E7)
create or replace function core.guard_extension_counter() returns trigger language plpgsql as $$
begin
    if new.counter < old.counter or (new.tenant_id, new.entity_type, new.entity_key, new.namespace) is distinct from (old.tenant_id, old.entity_type, old.entity_key, old.namespace) then
        raise exception 'extension_counter: the counter only moves forward' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists extension_counter_guard on core.extension_counter;
create trigger extension_counter_guard before update on core.extension_counter
    for each row execute function core.guard_extension_counter();

do $$
declare t text;
begin
    foreach t in array array['app_namespace', 'extension_definition', 'extension_value', 'extension_counter'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
    foreach t in array array['app_namespace', 'extension_definition', 'extension_counter'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
    end loop;
end $$;

grant insert on core.app_namespace, core.extension_definition, core.extension_value, core.extension_counter to cmd_config;
grant update (allowed_values, max_length, decimal_precision, decimal_scale, is_pii, active, row_version, updated_at, updated_by) on core.extension_definition to cmd_config;
grant update (version_stamp, company_id, value_text, value_decimal, value_date, value_bool, value_ref) on core.extension_value to cmd_config;
grant delete on core.extension_value to cmd_config;
grant update (counter, updated_at) on core.extension_counter to cmd_config;

insert into platform.schema_migration (version, description)
values ('0058', 'extension attributes: app_namespace, extension_definition, extension_value, extension_counter')
on conflict (version) do nothing;

-- ==================== 0059_tracking_and_layers.sql ====================
-- 0059 tracking and FIFO layers (10, 3.8, 4.3, 5.3): item_tracking (lot and serial identities, created by the stock command that first receives them), stock_cost_layer (the layer of a
-- receiving movement line of a FIFO item, with the S column exhausted), stock_layer_consumption (the issue line that consumed a layer; a mirror line of a reversal carries the negated
-- quantity and value) and stock_layer_adjustment (an increase of the value of a layer by a landed cost, 6.6). All insert-only but for the tracking status and exhausted.
-- The remaining quantity of a layer is its quantity less the sum of its consumption (computed, the truth); exhausted is the cache that finds the oldest open layers through one index.

create table if not exists core.item_tracking (
    tenant_id       uuid not null references platform.tenant (tenant_id),
    item_id         uuid not null,
    tracking_id     uuid not null default gen_random_uuid(),
    tracking_no     varchar(50) not null,
    kind            core.code not null check (kind in ('LOT', 'SERIAL')),
    expiry_date     date,
    production_date date,
    supplier_ref    varchar(100),
    status          core.code not null default 'ACTIVE' check (status in ('ACTIVE', 'RECALLED')),
    row_version     bigint not null default 1,
    created_at      timestamptz not null default now(),
    created_by      varchar(100) not null,
    updated_at      timestamptz not null default now(),
    updated_by      varchar(100) not null,
    primary key (tenant_id, item_id, tracking_id),
    unique (tenant_id, item_id, tracking_no),
    foreign key (tenant_id, item_id) references core.item (tenant_id, item_id)
);

create or replace function core.guard_item_tracking() returns trigger language plpgsql as $$
begin
    if (new.tracking_no, new.kind, new.item_id, new.created_by) is distinct from (old.tracking_no, old.kind, old.item_id, old.created_by) then
        raise exception 'item_tracking: the number and the kind of a lot or serial never change' using errcode = '23000';
    end if;
    if new.expiry_date is distinct from old.expiry_date and exists (
        select 1 from core.stock_movement m where m.tenant_id = old.tenant_id and m.item_id = old.item_id and m.tracking_id = old.tracking_id) then
        raise exception 'item_tracking: the expiry date cannot change once a movement uses the lot' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists item_tracking_guard on core.item_tracking;
create trigger item_tracking_guard before update on core.item_tracking for each row execute function core.guard_item_tracking();

-- a movement may name a tracking row
do $$ begin
    if not exists (select 1 from pg_constraint where conname = 'stock_movement_tracking_fk') then
        alter table core.stock_movement add constraint stock_movement_tracking_fk foreign key (tenant_id, item_id, tracking_id) references core.item_tracking (tenant_id, item_id, tracking_id);
    end if;
end $$;
create index if not exists stock_movement_tracking on core.stock_movement (tenant_id, item_id, tracking_id) where tracking_id is not null;

create table if not exists core.stock_cost_layer (
    tenant_id         uuid not null,
    company_id        uuid not null,
    stock_document_id uuid not null,
    line_no           int not null,
    item_id           uuid not null,
    cost_warehouse_id uuid,
    tracking_id       uuid,
    layer_seq         bigint not null check (layer_seq >= 1),
    layer_date        date not null,
    quantity_base     numeric(19,6) not null check (quantity_base > 0),
    unit_cost_lc      numeric(19,10) not null check (unit_cost_lc >= 0),
    value_lc          numeric(19,4) not null check (value_lc >= 0),
    exhausted         boolean not null default false,                                                   -- S
    receipt_legacy_ref varchar(100),
    primary key (tenant_id, company_id, stock_document_id, line_no),
    foreign key (tenant_id, company_id, stock_document_id, line_no) references core.stock_movement (tenant_id, company_id, stock_document_id, line_no)
);
create unique index if not exists stock_cost_layer_seq on core.stock_cost_layer
    (tenant_id, company_id, item_id, coalesce(cost_warehouse_id, '00000000-0000-0000-0000-000000000000'::uuid), coalesce(tracking_id, '00000000-0000-0000-0000-000000000000'::uuid), layer_seq);
create index if not exists stock_cost_layer_open on core.stock_cost_layer (tenant_id, company_id, item_id, cost_warehouse_id, tracking_id, exhausted, layer_seq);

create table if not exists core.stock_layer_consumption (
    tenant_id         uuid not null,
    company_id        uuid not null,
    stock_document_id uuid not null,
    line_no           int not null,
    layer_doc_id      uuid not null,
    layer_line_no     int not null,
    quantity_base     numeric(19,6) not null check (quantity_base <> 0),
    value_lc          numeric(19,4) not null,
    primary key (tenant_id, company_id, stock_document_id, line_no, layer_doc_id, layer_line_no),
    foreign key (tenant_id, company_id, stock_document_id, line_no) references core.stock_movement (tenant_id, company_id, stock_document_id, line_no),
    foreign key (tenant_id, company_id, layer_doc_id, layer_line_no) references core.stock_cost_layer (tenant_id, company_id, stock_document_id, line_no),
    check ((quantity_base > 0) = (value_lc >= 0) or value_lc = 0)
);
create index if not exists stock_layer_consumption_layer on core.stock_layer_consumption (tenant_id, company_id, layer_doc_id, layer_line_no);

-- a landed cost raises the value of a layer (6.6): the COST_ADJUST line of the allocation names the layer and the amount
create table if not exists core.stock_layer_adjustment (
    tenant_id         uuid not null,
    company_id        uuid not null,
    stock_document_id uuid not null,
    line_no           int not null,
    layer_doc_id      uuid not null,
    layer_line_no     int not null,
    value_lc          numeric(19,4) not null check (value_lc <> 0),
    primary key (tenant_id, company_id, stock_document_id, line_no, layer_doc_id, layer_line_no),
    foreign key (tenant_id, company_id, stock_document_id, line_no) references core.stock_movement (tenant_id, company_id, stock_document_id, line_no),
    foreign key (tenant_id, company_id, layer_doc_id, layer_line_no) references core.stock_cost_layer (tenant_id, company_id, stock_document_id, line_no)
);

create or replace function core.guard_stock_cost_layer() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - 'exhausted') is distinct from (to_jsonb(old) - 'exhausted') then
        raise exception 'stock_cost_layer: only the exhausted flag changes' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists stock_cost_layer_guard on core.stock_cost_layer;
create trigger stock_cost_layer_guard before update on core.stock_cost_layer for each row execute function core.guard_stock_cost_layer();

do $$
declare t text;
begin
    foreach t in array array['item_tracking', 'stock_cost_layer', 'stock_layer_consumption', 'stock_layer_adjustment'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention, cmd_stock, cmd_order', t);
        if exists (select 1 from pg_roles where rolname = 'cmd_closing') then execute format('grant select on core.%I to cmd_closing', t); end if;
        if exists (select 1 from pg_roles where rolname = 'cmd_migration') then execute format('grant select on core.%I to cmd_migration', t); end if;
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
    foreach t in array array['stock_layer_consumption', 'stock_layer_adjustment'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
    end loop;
end $$;

grant insert on core.item_tracking, core.stock_cost_layer, core.stock_layer_consumption, core.stock_layer_adjustment to cmd_stock;
grant update (exhausted) on core.stock_cost_layer to cmd_stock;
-- the status of a lot or serial (a recall) is configuration of the tenant
grant update (status, expiry_date, production_date, supplier_ref, row_version, updated_at, updated_by) on core.item_tracking to cmd_config;

insert into platform.schema_migration (version, description)
values ('0059', 'item tracking, FIFO cost layers, layer consumption and layer adjustments')
on conflict (version) do nothing;

-- ==================== 0060_reservations_and_landed_costs.sql ====================
-- 0060 reservations and landed costs (10, 4.5, 4.7, 6.5, 6.6, 6.8): stock_reservation with its events (the reserved quantity is the sum of the events), landed_cost_allocation with its lines
-- (an allocation is the STOCK_COST_ADJUSTMENT document that raises the cost of receipt lines by a cost on LANDED_COST_CLEARING, a mirror allocation reverses it). All insert-only but the
-- status of an allocation (POSTED to REVERSED), which is an S column. The reservation and landed cost commands run as the stock role, under the item locks of 6.4.

create table if not exists core.stock_reservation (
    tenant_id       uuid not null references platform.tenant (tenant_id),
    company_id      uuid not null,
    reservation_id  uuid not null default gen_random_uuid(),
    item_id         uuid not null,
    warehouse_id    uuid not null,
    tracking_id     uuid,
    demand_ref_type core.code not null check (demand_ref_type in ('ORDER_LINE', 'MANUAL')),
    demand_ref      varchar(100) not null,
    unit_code       varchar(3) not null references platform.ref_unit (unit_code),
    created_at      timestamptz not null default now(),
    created_by      varchar(100) not null,
    correlation_id  varchar(100) not null,
    idempotency_key varchar(100) not null,
    primary key (tenant_id, company_id, reservation_id),
    unique (tenant_id, idempotency_key),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, item_id) references core.item (tenant_id, item_id),
    foreign key (tenant_id, company_id, warehouse_id) references core.warehouse (tenant_id, company_id, warehouse_id),
    foreign key (tenant_id, item_id, tracking_id) references core.item_tracking (tenant_id, item_id, tracking_id)
);
create index if not exists stock_reservation_key on core.stock_reservation (tenant_id, company_id, item_id, warehouse_id);

create table if not exists core.stock_reservation_event (
    tenant_id         uuid not null,
    company_id        uuid not null,
    reservation_id    uuid not null,
    event_no          int not null check (event_no >= 1),
    event_type        core.code not null check (event_type in ('CREATE', 'INCREASE', 'DECREASE', 'RELEASE', 'CONSUME')),
    base_quantity     numeric(19,6) not null check (base_quantity <> 0),
    event_at          timestamptz not null default now(),
    event_by          varchar(100) not null,
    reason_code       core.code,
    stock_document_id uuid,
    primary key (tenant_id, company_id, reservation_id, event_no),
    foreign key (tenant_id, company_id, reservation_id) references core.stock_reservation (tenant_id, company_id, reservation_id),
    foreign key (tenant_id, company_id, stock_document_id) references core.stock_document (tenant_id, company_id, stock_document_id),
    check ((event_type = 'CONSUME') = (stock_document_id is not null)),
    check ((event_type in ('CREATE', 'INCREASE')) = (base_quantity > 0))
);

create table if not exists core.landed_cost_allocation (
    tenant_id                 uuid not null,
    company_id                uuid not null,
    allocation_id             uuid not null default gen_random_uuid(),
    stock_document_id         uuid not null,
    cost_source_document_id   uuid not null,
    cost_source_line_no       int not null,
    allocation_method         core.code not null check (allocation_method in ('VALUE', 'QUANTITY', 'WEIGHT', 'VOLUME')),
    total_cost_lc             numeric(19,4) not null check (total_cost_lc <> 0),
    reversal_of_allocation_id uuid,
    reason_code               core.code,
    status                    core.code not null default 'POSTED' check (status in ('POSTED', 'REVERSED', 'MIRROR')),   -- S
    created_at                timestamptz not null default now(),
    created_by                varchar(100) not null,
    primary key (tenant_id, company_id, allocation_id),
    foreign key (tenant_id, company_id, stock_document_id) references core.stock_document (tenant_id, company_id, stock_document_id),
    foreign key (tenant_id, company_id, cost_source_document_id, cost_source_line_no) references core.journal_line (tenant_id, company_id, document_id, line_no),
    foreign key (tenant_id, company_id, reversal_of_allocation_id) references core.landed_cost_allocation (tenant_id, company_id, allocation_id),
    check ((status = 'MIRROR') = (reversal_of_allocation_id is not null))
);
create index if not exists landed_cost_allocation_source on core.landed_cost_allocation (tenant_id, company_id, cost_source_document_id, cost_source_line_no);

create table if not exists core.landed_cost_allocation_line (
    tenant_id          uuid not null,
    company_id         uuid not null,
    allocation_id      uuid not null,
    line_no            int not null check (line_no >= 1),
    receipt_document_id uuid not null,
    receipt_line_no    int not null,
    allocated_cost_lc  numeric(19,4) not null,
    on_hand_part_lc    numeric(19,4) not null,
    consumed_part_lc   numeric(19,4) not null,
    primary key (tenant_id, company_id, allocation_id, line_no),
    foreign key (tenant_id, company_id, allocation_id) references core.landed_cost_allocation (tenant_id, company_id, allocation_id),
    foreign key (tenant_id, company_id, receipt_document_id, receipt_line_no) references core.stock_movement (tenant_id, company_id, stock_document_id, line_no),
    check (on_hand_part_lc + consumed_part_lc = allocated_cost_lc)
);

create or replace function core.guard_landed_cost_allocation() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - 'status') is distinct from (to_jsonb(old) - 'status') then
        raise exception 'landed_cost_allocation: only the status changes' using errcode = '23000';
    end if;
    if not (old.status = 'POSTED' and new.status = 'REVERSED') then
        raise exception 'landed_cost_allocation: the status only changes from POSTED to REVERSED' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists landed_cost_allocation_guard on core.landed_cost_allocation;
create trigger landed_cost_allocation_guard before update on core.landed_cost_allocation for each row execute function core.guard_landed_cost_allocation();

do $$
declare t text;
begin
    foreach t in array array['stock_reservation', 'stock_reservation_event', 'landed_cost_allocation', 'landed_cost_allocation_line'] loop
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
        execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
        execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
        execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
        execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
    end loop;
    foreach t in array array['stock_reservation', 'stock_reservation_event', 'landed_cost_allocation_line'] loop
        execute format('drop trigger if exists %I on core.%I', t || '_append_only', t);
        execute format('create trigger %I before update on core.%I for each row execute function core.reject_change()', t || '_append_only', t);
    end loop;
end $$;
grant update (status) on core.landed_cost_allocation to cmd_stock;

insert into platform.schema_migration (version, description)
values ('0060', 'stock reservations with events, landed cost allocations with lines')
on conflict (version) do nothing;

-- ==================== 0061_receipt_supplier.sql ====================
-- 0061: the supplier of a receipt without an order (11, 7.2, D3; F-IMPL-100).
-- stock-documents:post takes an optional supplier_partner_id on a RECEIPT. It is a reference, not an L1 column: it is outside the row hash like header_text, and it is written
-- with the insert and never changed. purchase-invoices:post checks it against the supplier of the invoice (MATCH.NO_RECEIPT). A receipt posted without a supplier cannot be checked.
alter table core.stock_document add column if not exists supplier_partner_id uuid;

do $$
begin
    if not exists (select 1 from pg_constraint where conname = 'stock_document_supplier_fk') then
        alter table core.stock_document
            add constraint stock_document_supplier_fk foreign key (tenant_id, supplier_partner_id) references core.business_partner (tenant_id, partner_id);
    end if;
    if not exists (select 1 from pg_constraint where conname = 'stock_document_supplier_receipt_only') then
        alter table core.stock_document
            add constraint stock_document_supplier_receipt_only check (supplier_partner_id is null or document_type = 'STOCK_RECEIPT');
    end if;
end $$;

insert into platform.schema_migration (version, description)
values ('0061', 'supplier of a receipt without an order on stock_document')
on conflict (version) do nothing;

-- ==================== 0062_credit_note_invoice_per_line.sql ====================
-- 0062: a supplier credit note across several invoices (11, 7.3; F-IMPL-104).
-- A credit line names the invoice it credits: purchase_invoice_line.credits_purchase_invoice_id. The header column credits_invoice_id keeps the invoice named in the command (the first one),
-- so the check of 0046 holds. Rows written before this migration have no value: their invoice is the one of the header (coalesce in the reads).
alter table core.purchase_invoice_line add column if not exists credits_purchase_invoice_id uuid;

do $$
begin
    if not exists (select 1 from pg_constraint where conname = 'purchase_invoice_line_credits_invoice_fk') then
        alter table core.purchase_invoice_line
            add constraint purchase_invoice_line_credits_invoice_fk foreign key (tenant_id, company_id, credits_purchase_invoice_id)
            references core.purchase_invoice (tenant_id, company_id, purchase_invoice_id);
    end if;
end $$;

insert into platform.schema_migration (version, description)
values ('0062', 'purchase credit note lines name the invoice they credit')
on conflict (version) do nothing;

-- ==================== 0063_dropship_confirmation.sql ====================
-- 0063 dropship confirmations (11, 5.3, 6.6; F-IMPL-105): the supplier ships to the customer, the confirmation counts as delivered on the sales line and as received on the linked purchase line.
-- One row per confirmed line, a node of the FULFILMENT chain of 0039 (the chain now runs over the seven tables). The row carries the derived DROPSHIP_COST journal (Dr COGS, Cr DROPSHIP_CLEARING) in
-- journal_document_id, and its row_hash is the detail_digest of that journal. Insert-only: a reversal inserts a mirror row with a negative quantity and sets the status of the original (S).
-- Not here: the invoicing of a dropship line (sales invoice policy DELIVERED, supplier invoice matching), returns of a confirmation.

create table if not exists core.dropship_confirmation (
    tenant_id                    uuid not null references platform.tenant (tenant_id),
    company_id                   uuid not null,
    dropship_confirmation_id     uuid not null default gen_random_uuid(),
    confirmation_number          varchar(50) not null,
    number_series_id             uuid not null,
    fiscal_year                  int not null,
    sequence_no                  bigint not null,
    confirmation_date            date not null,
    customer_partner_id          uuid not null,
    supplier_partner_id          uuid not null,
    sales_order_id               uuid not null,
    sales_order_line_no          int not null,
    purchase_order_id            uuid not null,
    purchase_order_line_no       int not null,
    item_id                      uuid not null,
    quantity                     numeric(19,6) not null,
    unit_code                    varchar(3) not null references platform.ref_unit (unit_code),
    base_quantity                numeric(19,6) not null,
    supplier_shipment_reference  varchar(100),
    carrier_reference            varchar(100),
    journal_document_id          uuid not null,
    value_lc                     numeric(19,4) not null,
    status                       core.code not null default 'posted' check (status in ('posted', 'reversed')),     -- S, outside the hash
    reversal_of_confirmation_id  uuid,
    reason_code                  core.code,
    origin                       core.code not null default 'LIVE' check (origin in ('LIVE', 'MIGRATED')),
    migration_batch_id           uuid,
    source_system                core.code not null,
    source_document_ref          varchar(100),
    posted_at                    timestamptz not null,
    posted_by                    varchar(100) not null,
    correlation_id               varchar(100) not null,
    idempotency_key              varchar(100) not null,
    chain_seq                    bigint not null check (chain_seq >= 1),
    prev_hash                    core.hash32 not null,
    row_hash                     core.hash32 not null,
    line_digest                  core.hash32 not null,
    hash_version                 smallint not null check (hash_version = 2),
    primary key (tenant_id, company_id, dropship_confirmation_id),
    unique (tenant_id, company_id, number_series_id, fiscal_year, sequence_no),
    unique (tenant_id, idempotency_key),
    unique (tenant_id, company_id, chain_seq),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id),
    foreign key (tenant_id, customer_partner_id) references core.business_partner (tenant_id, partner_id),
    foreign key (tenant_id, supplier_partner_id) references core.business_partner (tenant_id, partner_id),
    foreign key (tenant_id, company_id, sales_order_id, sales_order_line_no) references core.sales_order_line (tenant_id, company_id, sales_order_id, line_no),
    foreign key (tenant_id, company_id, purchase_order_id, purchase_order_line_no) references core.purchase_order_line (tenant_id, company_id, purchase_order_id, line_no),
    foreign key (tenant_id, company_id, journal_document_id) references core.journal_document (tenant_id, company_id, document_id),
    foreign key (tenant_id, company_id, reversal_of_confirmation_id) references core.dropship_confirmation (tenant_id, company_id, dropship_confirmation_id),
    check ((origin = 'MIGRATED') = (migration_batch_id is not null))
);
create index if not exists dropship_confirmation_sales_line on core.dropship_confirmation (tenant_id, company_id, sales_order_id, sales_order_line_no);
create index if not exists dropship_confirmation_purchase_line on core.dropship_confirmation (tenant_id, company_id, purchase_order_id, purchase_order_line_no);

-- the returns of a confirmation (0041) refer to it
do $$
begin
    if not exists (select 1 from pg_constraint where conname = 'sales_return_line_dropship_fk') then
        alter table core.sales_return_line add constraint sales_return_line_dropship_fk foreign key (tenant_id, company_id, dropship_confirmation_id)
            references core.dropship_confirmation (tenant_id, company_id, dropship_confirmation_id);
    end if;
    if not exists (select 1 from pg_constraint where conname = 'purchase_return_line_dropship_fk') then
        alter table core.purchase_return_line add constraint purchase_return_line_dropship_fk foreign key (tenant_id, company_id, dropship_confirmation_id)
            references core.dropship_confirmation (tenant_id, company_id, dropship_confirmation_id);
    end if;
end $$;

-- the FULFILMENT chain over the seven tables
create or replace function core.fulfilment_nodes(p_tenant uuid, p_company uuid) returns table (chain_seq bigint, row_hash bytea) language sql stable as $$
    select chain_seq, row_hash from core.sales_delivery where tenant_id = p_tenant and company_id = p_company
    union all select chain_seq, row_hash from core.purchase_receipt where tenant_id = p_tenant and company_id = p_company
    union all select chain_seq, row_hash from core.sales_return where tenant_id = p_tenant and company_id = p_company
    union all select chain_seq, row_hash from core.purchase_return where tenant_id = p_tenant and company_id = p_company
    union all select chain_seq, row_hash from core.dropship_confirmation where tenant_id = p_tenant and company_id = p_company
$$;

do $$
declare t text := 'dropship_confirmation';
begin
    execute format('drop trigger if exists %I on core.%I', t || '_chain', t);
    execute format('create constraint trigger %I after insert on core.%I deferrable initially deferred for each row execute function core.check_fulfilment_chain()', t || '_chain', t);
    execute format('drop trigger if exists %I on core.%I', t || '_guard', t);
    execute format('create trigger %I before update on core.%I for each row execute function core.guard_fulfilment_header()', t || '_guard', t);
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
    execute format('drop trigger if exists %I on core.%I', t || '_no_delete', t);
    execute format('create trigger %I before delete on core.%I for each row execute function core.reject_delete()', t || '_no_delete', t);
    execute format('drop trigger if exists %I on core.%I', t || '_no_truncate', t);
    execute format('create trigger %I before truncate on core.%I for each statement execute function core.reject_delete()', t || '_no_truncate', t);
end $$;
grant update (status) on core.dropship_confirmation to cmd_stock;

insert into platform.schema_migration (version, description)
values ('0063', 'dropship confirmations, a node of the FULFILMENT chain')
on conflict (version) do nothing;

-- ==================== 0064_fulfilment_progress_views.sql ====================
-- 0064 the views of the progress of an order line and a grant (11, 4.3; F-IMPL-105). 0063 was applied without them: they are here instead of in an edited 0063.

-- what a side has done of an order line (11, 4.3): deliveries and confirmations on the sales side, receipts and confirmations on the purchase side, mirror rows with their negative quantities included
create or replace view core.sales_fulfilment_line with (security_invoker = true) as
    select tenant_id, company_id, sales_order_id, sales_order_line_no, base_quantity from core.sales_delivery_line
    union all select tenant_id, company_id, sales_order_id, sales_order_line_no, base_quantity from core.dropship_confirmation;
create or replace view core.purchase_fulfilment_line with (security_invoker = true) as
    select tenant_id, company_id, purchase_order_id, purchase_order_line_no, base_quantity from core.purchase_receipt_line
    union all select tenant_id, company_id, purchase_order_id, purchase_order_line_no, base_quantity from core.dropship_confirmation;
grant select on core.sales_fulfilment_line, core.purchase_fulfilment_line to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention, cmd_stock, cmd_order;
-- the confirmation posts its journal through the general poster, which marks the rates it used (ADR-019)
grant update (first_used_at) on core.exchange_rate to cmd_stock;

insert into platform.schema_migration (version, description)
values ('0064', 'views of the fulfilment progress of order lines, update grant on exchange_rate for the stock role')
on conflict (version) do nothing;

-- ==================== 0065_order_address_snapshot.sql ====================
-- 0065 order address snapshots (11, 4.5, 4.7; F-IMPL-106): the addresses of an order as they were at placement, copied from the partner or given by the caller.
-- Personal data (07, Q3). One row per order and role, written with the order and never changed except by the retention job (retention_until is an S column, outside any hash; the job that
-- anonymises the snapshot is not built). The country stays for tax evidence. Reads of it are logged as read access to the field group ORDER_ADDRESS (09, 5.2, 0033).

create table if not exists core.order_address_snapshot (
    tenant_id           uuid not null references platform.tenant (tenant_id),
    company_id          uuid not null,
    order_kind          core.code not null check (order_kind in ('SALES', 'PURCHASE')),
    order_id            uuid not null,
    address_role        core.code not null check (address_role in ('SHIP_TO', 'BILL_TO', 'SHIP_FROM')),
    name                varchar(200),
    address_line_1      varchar(200),
    address_line_2      varchar(200),
    postal_code         varchar(20),
    city                varchar(100),
    country_code        char(2) not null references platform.ref_country (country_code),
    contact_reference   varchar(200),
    copied_from_partner boolean not null,
    retention_until     date,                                  -- S
    primary key (tenant_id, company_id, order_kind, order_id, address_role),
    foreign key (tenant_id, company_id) references core.company (tenant_id, company_id)
);

alter table core.order_address_snapshot enable row level security;
alter table core.order_address_snapshot force row level security;
do $$ begin
    if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = 'order_address_snapshot' and policyname = 'tenant_isolation') then
        create policy tenant_isolation on core.order_address_snapshot using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id());
    end if;
end $$;
revoke all on core.order_address_snapshot from public;
grant select on core.order_address_snapshot to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_retention, cmd_stock, cmd_order;
grant insert on core.order_address_snapshot to cmd_order;
grant update (retention_until) on core.order_address_snapshot to cmd_retention;
-- the order command copies the address of the partner at placement (11, 4.7)
grant select (partner_id, tenant_id, legal_name, address_line_1, address_line_2, postal_code, city, country_code, contact_person) on core.business_partner_pii to cmd_order;

-- the address columns are frozen once written: only the retention date changes (the retention job anonymises through its own function, not built)
create or replace function core.guard_order_address_snapshot() returns trigger language plpgsql as $$
begin
    if (to_jsonb(new) - 'retention_until') is distinct from (to_jsonb(old) - 'retention_until') then
        raise exception 'order_address_snapshot: an address cannot change after placement' using errcode = '23000';
    end if;
    return new;
end $$;
drop trigger if exists order_address_snapshot_guard on core.order_address_snapshot;
create trigger order_address_snapshot_guard before update on core.order_address_snapshot for each row execute function core.guard_order_address_snapshot();
drop trigger if exists order_address_snapshot_no_delete on core.order_address_snapshot;
create trigger order_address_snapshot_no_delete before delete on core.order_address_snapshot for each row execute function core.reject_delete();
drop trigger if exists order_address_snapshot_no_truncate on core.order_address_snapshot;
create trigger order_address_snapshot_no_truncate before truncate on core.order_address_snapshot for each statement execute function core.reject_delete();

insert into platform.schema_migration (version, description)
values ('0065', 'order address snapshots')
on conflict (version) do nothing;

-- ==================== 0066_order_reservations.sql ====================
-- 0066 reservations in the order flows (11, 3.1, 6.2, 6.3; 10, 4.5; F-IMPL-107): sales-orders:create reserves best effort when the company setting auto_reserve is on, a delivery consumes the reservation
-- of its order line, a short-close, a cancellation, a change of warehouse or a smaller quantity release or reduce it. The order role writes the reservation records and, like every command that
-- touches an item, locks its item_company row first (10, 6.4). It has no update right on the table, so the lock is taken through a function that runs with the right of its owner and only for the
-- tenant of the session.

create or replace function core.lock_item_company(p_company uuid, p_item uuid) returns void language plpgsql security definer set search_path = core, pg_temp as $$
begin
    perform 1 from core.item_company where tenant_id = core.current_tenant_id() and company_id = p_company and item_id = p_item for update;
end $$;
revoke all on function core.lock_item_company(uuid, uuid) from public;
grant execute on function core.lock_item_company(uuid, uuid) to cmd_order;

grant insert on core.stock_reservation, core.stock_reservation_event to cmd_order;

insert into platform.schema_migration (version, description)
values ('0066', 'reservations in the order flows: item lock function and insert rights of the order role')
on conflict (version) do nothing;

-- ==================== 0067_purchase_invoice_dropship_link.sql ====================
-- 0067 supplier invoice matching of a dropship confirmation (11, 5.3, 6.6, 7.2; F-IMPL-110): a link row of a purchase invoice names the confirmation it matches, as a receipt line is named
-- by receipt_id, or a direct receipt by stock_document_id. The match clears the DROPSHIP_CLEARING credit of the confirmation and posts the whole price difference to COGS (dropship_part_lc).
alter table core.purchase_invoice_line add column if not exists dropship_confirmation_id uuid;

do $$
begin
    if not exists (select 1 from pg_constraint where conname = 'purchase_invoice_line_dropship_fk') then
        alter table core.purchase_invoice_line add constraint purchase_invoice_line_dropship_fk foreign key (tenant_id, company_id, dropship_confirmation_id)
            references core.dropship_confirmation (tenant_id, company_id, dropship_confirmation_id);
    end if;
end $$;
create index if not exists purchase_invoice_line_dropship on core.purchase_invoice_line (tenant_id, company_id, dropship_confirmation_id) where dropship_confirmation_id is not null;

insert into platform.schema_migration (version, description)
values ('0067', 'purchase invoice lines name the dropship confirmation they match')
on conflict (version) do nothing;

-- ==================== 0068_dropship_returns.sql ====================
-- 0068 returns of dropship confirmations (11, 5.4, 5.6; F-IMPL-112): a sales return or a purchase return names the confirmation it returns instead of a delivery or receipt line, and has no stock
-- document. The sales return carries the derived journal (Dr DROPSHIP_CLEARING, Cr COGS at the share of the value of the confirmation); the purchase return is a record of the goods that went back
-- to the supplier. The journal of a return is named by journal_document_id of the header, as the stock document of a stock return is by stock_document_id.

alter table core.sales_return add column if not exists journal_document_id uuid;
alter table core.purchase_return add column if not exists journal_document_id uuid;

alter table core.sales_return_line alter column delivery_id drop not null;
alter table core.sales_return_line alter column delivery_line_no drop not null;
alter table core.purchase_return_line alter column receipt_id drop not null;
alter table core.purchase_return_line alter column receipt_line_no drop not null;

do $$
begin
    if not exists (select 1 from pg_constraint where conname = 'sales_return_journal_fk') then
        alter table core.sales_return add constraint sales_return_journal_fk foreign key (tenant_id, company_id, journal_document_id) references core.journal_document (tenant_id, company_id, document_id);
    end if;
    if not exists (select 1 from pg_constraint where conname = 'purchase_return_journal_fk') then
        alter table core.purchase_return add constraint purchase_return_journal_fk foreign key (tenant_id, company_id, journal_document_id) references core.journal_document (tenant_id, company_id, document_id);
    end if;
    -- a line returns a delivery line or receipt line, or a confirmation
    if not exists (select 1 from pg_constraint where conname = 'sales_return_line_source') then
        alter table core.sales_return_line add constraint sales_return_line_source
            check ((delivery_id is null) = (delivery_line_no is null) and ((delivery_id is not null) <> (dropship_confirmation_id is not null)));
    end if;
    if not exists (select 1 from pg_constraint where conname = 'purchase_return_line_source') then
        alter table core.purchase_return_line add constraint purchase_return_line_source
            check ((receipt_id is null) = (receipt_line_no is null) and ((receipt_id is not null) <> (dropship_confirmation_id is not null)));
    end if;
end $$;

insert into platform.schema_migration (version, description)
values ('0068', 'returns of dropship confirmations: no delivery or receipt line, the journal of the return')
on conflict (version) do nothing;

-- ==================== 0069_dropship_return_pair.sql ====================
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

-- ==================== 0070_anchor_job.sql ====================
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

-- ==================== 0071_legal_holds.sql ====================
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

-- ==================== 0072_anonymisation_run.sql ====================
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

-- ==================== 0073_partner_anonymisation.sql ====================
-- 0073 partner anonymisation, target B of the run (12, 4.3 B; F-IMPL-132): the retention role overwrites the personal master data of a partner and sets it ANONYMISED, recomputes the
-- partner maximum retention_until before it acts, writes the change log of the master data (action ANONYMISE, no values) and an audit event. The retention role gets what that needs and
-- nothing more: it changes no other column of the partner, and the guards of 0017 already keep every other role away from an anonymised partner.

grant select on core.journal_line_open_item, core.sales_order, core.sales_order_line, core.purchase_order, core.purchase_order_line, core.partner_company_relation to cmd_retention;
grant insert on core.command_log, core.command_log_result to cmd_retention;
grant insert on core.master_change_log to cmd_retention;

grant update (retention_until, status, anonymised_at, tenant_credit_limit, tenant_credit_limit_currency, row_version, updated_at, updated_by) on core.business_partner to cmd_retention;
grant update (legal_name, trade_name, address_line_1, address_line_2, postal_code, city, email, phone, contact_person, electronic_address, electronic_address_scheme, legal_registration_id,
              row_version, updated_at, updated_by) on core.business_partner_pii to cmd_retention;
grant update (credit_limit, credit_limit_currency, row_version, updated_at, updated_by) on core.partner_company_relation to cmd_retention;

-- the retention role anonymises a partner and corrects its maximum, and it cannot reopen an anonymised partner
create or replace function core.guard_business_partner() returns trigger language plpgsql as $$
begin
    if old.status = 'ANONYMISED' and not pg_has_role(current_user, 'cmd_retention', 'member') then
        raise exception 'MASTER.PARTNER_ANONYMISED: an anonymised partner cannot change' using errcode = '23000';
    end if;
    if old.status = 'ANONYMISED' and new.status <> 'ANONYMISED' then
        raise exception 'business_partner: an anonymised partner stays anonymised' using errcode = '23000';
    end if;
    if new.status = 'ANONYMISED' and old.status <> 'ANONYMISED' and not pg_has_role(current_user, 'cmd_retention', 'member') then
        raise exception 'business_partner: only the retention job anonymises a partner' using errcode = '23000';
    end if;
    if new.partner_kind <> old.partner_kind and exists (
        select 1 from core.journal_line_open_item o where o.tenant_id = old.tenant_id and o.partner_id = old.partner_id) then
        raise exception 'CONFIG.IMMUTABLE_AFTER_POSTING: partner_kind of a partner that open items refer to cannot change' using errcode = '23000';
    end if;
    return new;
end $$;

insert into platform.schema_migration (version, description)
values ('0073', 'partner anonymisation by the retention role')
on conflict (version) do nothing;

-- ==================== 0074_data_subject_requests.sql ====================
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

-- ==================== 0075_invoice_layer_adjustment.sql ====================
-- 0075 price differences of FIFO items on supplier invoices (11, 7.2; 10, 4.3, 6.6; F-IMPL-137): the posting and the clearing roles write the layer adjustment that a cost adjustment of a FIFO item
-- creates in the same transaction as its COST_ADJUST movement, as the stock role already does for landed costs (0059). The movement itself needs no new grant: the insert of the movement is granted
-- on the whole table, and the new columns of a movement of a lot or a cost warehouse are part of it.
grant insert on core.stock_layer_adjustment to cmd_post, cmd_clearing;

-- ==================== 0076_einvoice_rule_set.sql ====================
-- 0076 the e-invoice rule set of a company (07, 5.5; 12, 10; ADR-221; F-IMPL-142): `company_setting_version.einvoice_rule_set`, null or a code of the closed list that the core release defines. The first value is
-- EN16931_2017_A1. A new edition of the standard is a new code in the check below and a new version row of the company from the date it moves. Null: the data set reports completeness NOT_CHECKED.
alter table core.company_setting_version add column if not exists einvoice_rule_set core.code;
alter table core.company_setting_version drop constraint if exists company_setting_version_einvoice_rule_set_check;
alter table core.company_setting_version add constraint company_setting_version_einvoice_rule_set_check check (einvoice_rule_set is null or einvoice_rule_set in ('EN16931_2017_A1'));

insert into platform.schema_migration (version, description)
values ('0076', 'einvoice_rule_set on company_setting_version')
on conflict (version) do nothing;

-- ==================== 0077_company_bank_account.sql ====================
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

-- ==================== 0078_register_0075.sql ====================
-- 0078 registers 0075 (F-IMPL-143): 0075 did not record its own row in platform.schema_migration, as every migration does. Where the runner applied it the row exists and this is a no-op; where the files were
-- applied directly (the PGlite bootstrap) the row is missing and the runner would report 0075 as pending below 0077. 0075 itself stays as it was applied (a changed applied migration is refused).
insert into platform.schema_migration (version, description)
values ('0075', 'invoice price differences: layer adjustment grants')
on conflict (version) do nothing;

insert into platform.schema_migration (version, description)
values ('0078', 'register 0075')
on conflict (version) do nothing;

-- ==================== 0079_ic_delivery_link.sql ====================
-- 0079 ic_delivery_link (11, 6.7, ADR-016; F-IMPL-144): one row per intercompany delivery, the sales delivery of the seller and the purchase receipt of the buyer that `ic-deliveries:post` posted in one
-- transaction, and for a reversal the pair of reversal documents. The pair of orders is `ic_order_link`; an order pair has any number of deliveries. Insert-only, written by the stock role.

create table if not exists core.ic_delivery_link (
    tenant_id                 uuid not null references platform.tenant (tenant_id),
    ic_delivery_id            uuid not null default gen_random_uuid(),
    ic_transaction_id         uuid not null,
    sales_company_id          uuid not null,
    delivery_id               uuid not null,
    purchase_company_id       uuid not null,
    receipt_id                uuid not null,
    reversal_of_ic_delivery_id uuid,
    created_at                timestamptz not null default now(),
    created_by                varchar(100) not null,
    correlation_id            varchar(100) not null,
    idempotency_key           varchar(100) not null,
    primary key (tenant_id, ic_delivery_id),
    unique (tenant_id, idempotency_key),
    unique (tenant_id, sales_company_id, delivery_id),
    unique (tenant_id, purchase_company_id, receipt_id),
    unique (tenant_id, reversal_of_ic_delivery_id),
    foreign key (tenant_id, ic_transaction_id) references core.ic_order_link (tenant_id, ic_transaction_id),
    foreign key (tenant_id, sales_company_id, delivery_id) references core.sales_delivery (tenant_id, company_id, delivery_id),
    foreign key (tenant_id, purchase_company_id, receipt_id) references core.purchase_receipt (tenant_id, company_id, receipt_id),
    foreign key (tenant_id, reversal_of_ic_delivery_id) references core.ic_delivery_link (tenant_id, ic_delivery_id)
);

do $$
declare t text := 'ic_delivery_link';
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
values ('0079', 'ic_delivery_link: the link of an intercompany delivery')
on conflict (version) do nothing;

-- ==================== 0080_company_address_bank_holder.sql ====================
-- 0080 the address of a company and the account holder of a company bank account (12, 10; F-IMPL-159): the seller address of the e-invoice data set (BG-5: BT-35, BT-36, BT-37, BT-38, BT-40)
-- and the payment account name (BT-85). All columns are optional; the completeness check of the rule set reports what is missing.
alter table core.company add column if not exists address_line_1 varchar(200);
alter table core.company add column if not exists address_line_2 varchar(200);
alter table core.company add column if not exists postal_code varchar(20);
alter table core.company add column if not exists city varchar(100);
alter table core.company_bank_account add column if not exists account_holder varchar(200);

insert into platform.schema_migration (version, description)
values ('0080', 'company address and the account holder of a company bank account')
on conflict (version) do nothing;

-- ==================== 0081_stock_opening.sql ====================
-- 0081 stock opening in the migration batch (13, 6.4, 3.5): the record type STOCK_OPENING_LINE becomes a STOCK_OPENING stock document in the STOCK chunk of the commit.
-- A stock document and its derived journal are chain nodes whose hash does not cover a batch, so the link from a batch to the stock documents that it posted is its own table
-- (migration_stock_document), outside both chains. The rollback finds the documents of the batch through it. legacy_id_map (13, 3.5) maps a legacy id to a core id; the migration
-- writes one row per stock opening line and the rollback removes the rows of its batch. receipt_legacy_ref and layer_date already exist on stock_cost_layer (0059).
-- The STOCK chunk runs as the stock role (the migration role may not move the STOCK head): the stock role gets the batch tables it reads and the chunk row it marks.

create table if not exists core.migration_stock_document (
    tenant_id          uuid not null,
    batch_id           uuid not null,
    company_id         uuid not null,
    stock_document_id  uuid not null,
    journal_document_id uuid,
    chunk_no           int not null check (chunk_no >= 1),
    linked_at          timestamptz not null default now(),
    primary key (tenant_id, batch_id, stock_document_id),
    foreign key (tenant_id, batch_id) references core.migration_batch (tenant_id, batch_id),
    foreign key (tenant_id, company_id, stock_document_id) references core.stock_document (tenant_id, company_id, stock_document_id),
    foreign key (tenant_id, company_id, journal_document_id) references core.journal_document (tenant_id, company_id, document_id)
);
create index if not exists migration_stock_document_doc on core.migration_stock_document (tenant_id, company_id, stock_document_id);

create table if not exists core.legacy_id_map (
    tenant_id     uuid not null references platform.tenant (tenant_id),
    source_system core.code not null,
    entity_type   core.code not null,
    legacy_id     varchar(100) not null,
    core_id       varchar(100) not null,
    batch_id      uuid,
    mapped_at     timestamptz not null default now(),
    mapped_by     varchar(100) not null,
    row_version   int not null default 1,
    primary key (tenant_id, source_system, entity_type, legacy_id),
    unique (tenant_id, entity_type, core_id, source_system),
    foreign key (tenant_id, batch_id) references core.migration_batch (tenant_id, batch_id)
);

do $$
declare t text;
begin
    foreach t in array array['migration_stock_document', 'legacy_id_map'] loop
        execute format('alter table core.%I enable row level security', t);
        execute format('alter table core.%I force row level security', t);
        if not exists (select 1 from pg_policies where schemaname = 'core' and tablename = t and policyname = 'tenant_isolation') then
            execute format('create policy tenant_isolation on core.%I using (tenant_id = core.current_tenant_id()) with check (tenant_id = core.current_tenant_id())', t);
        end if;
        execute format('revoke all on core.%I from public', t);
        execute format('grant select on core.%I to cmd_read, cmd_config, cmd_period, cmd_post, cmd_clearing, cmd_closing, cmd_retention, cmd_migration, cmd_stock', t);
    end loop;
    -- the link is append-only; legacy_id_map is a mutable table (M) whose rows of a batch the rollback removes
    drop trigger if exists migration_stock_document_no_delete on core.migration_stock_document;
    create trigger migration_stock_document_no_delete before delete on core.migration_stock_document for each row execute function core.reject_delete();
    drop trigger if exists migration_stock_document_append_only on core.migration_stock_document;
    create trigger migration_stock_document_append_only before update on core.migration_stock_document for each row execute function core.reject_change();
    drop trigger if exists migration_stock_document_no_truncate on core.migration_stock_document;
    create trigger migration_stock_document_no_truncate before truncate on core.migration_stock_document for each statement execute function core.reject_delete();
end $$;

-- the stock role posts the STOCK chunk: it reads the batch, its records and its chunk, links the documents and the legacy ids, and marks the chunk
grant select on core.migration_batch, core.migration_record, core.migration_commit_chunk, core.migration_control_total to cmd_stock;
grant insert on core.migration_stock_document, core.legacy_id_map to cmd_stock;
grant update (status, failure_codes, document_count, started_at, completed_at) on core.migration_commit_chunk to cmd_stock;
grant delete, insert on core.legacy_id_map to cmd_migration;

insert into platform.schema_migration (version, description)
values ('0081', 'stock opening in the migration batch: migration_stock_document, legacy_id_map, the stock role for the STOCK chunk')
on conflict (version) do nothing;

-- ==================== 0082_applied_package_core_scope.sql ====================
-- 0082 The record of an apply names which content was applied (18, 7.1): the VAT content (apply-vat) or the other core content of the package, the
-- chart of accounts, payment terms, retention rules, account roles and determination, number series and their assignments (apply-core, F-IMPL-39).
alter table core.applied_config_package drop constraint if exists applied_config_package_scope_check;
alter table core.applied_config_package add constraint applied_config_package_scope_check check (scope in ('VAT', 'CORE'));

insert into platform.schema_migration (version, description)
values ('0082', 'applied_config_package: scope CORE for the apply of the chart and the other core content of a package')
on conflict (version) do nothing;

-- ==================== 0083_company_group_row_version.sql ====================
-- 0083 company_group gets a row version, so that the commands company-groups:update, :deactivate and :reactivate check expected_version like every other
-- master command (11.1). Existing groups start at 1.
alter table core.company_group add column if not exists row_version bigint not null default 1;

-- company-groups:update checks, as cmd_config, whether a member company has stock documents (the cost scope is then fixed).
grant select on core.stock_document, core.group_membership to cmd_config;

insert into platform.schema_migration (version, description)
values ('0083', 'company_group: row_version for the company-groups commands')
on conflict (version) do nothing;

-- ==================== 0084_gl_account_name_200.sql ====================
-- 0084 gl_account.name to 200 characters (F-IMPL-162): 32 names of the official Danish standard chart are longer than 100 characters (up to 164), so the apply of the chart of a country
-- package (apply-core, F-IMPL-39) was refused at the first of them. The name is widened, never shortened: the official name is the content of the package. Widening a varchar is a no-op for data.
alter table core.gl_account alter column name type varchar(200);

insert into platform.schema_migration (version, description)
values ('0084', 'gl_account.name widened to 200 characters')
on conflict (version) do nothing;

-- ==================== 0085_company_setup_copy.sql ====================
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

-- ==================== 0086_item_dimensions.sql ====================
-- 0086 item length, width and height in centimetres (the packed size of one base unit), next to weight_kg and volume_m3. Optional, zero or more, informational like the weight and
-- volume (the basis for freight and warehouse planning outside the ledger). Added as nullable columns, so no data changes.
alter table core.item add column if not exists length_cm core.amt check (length_cm >= 0);
alter table core.item add column if not exists width_cm  core.amt check (width_cm >= 0);
alter table core.item add column if not exists height_cm core.amt check (height_cm >= 0);

grant update (length_cm, width_cm, height_cm) on core.item to cmd_config;

insert into platform.schema_migration (version, description)
values ('0086', 'item length_cm, width_cm and height_cm')
on conflict (version) do nothing;
