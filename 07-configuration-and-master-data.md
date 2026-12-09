# Finance Core: Configuration and Master Data, Table Specs

Status: DRAFT v0.6, propagation pass 2026-10-13 (17, section 5 applied, delta in 13.2d). v0.6 changes: account role `GR_IR_WRITE_OFF` in the role table (6.3), `tenant_setting.anchor_pending_deadline` (5.2), `CONFIG.REVALUE_FLAG_ON_RETAINED_EARNINGS` (6.1, 6.3, 11.2), readiness warning for `GR_IR_WRITE_OFF` (11.3), `gr-ir:reverse-write-off` in the permission map (11.1). Earlier: v0.5 (fix pass 4 2026-10-13, 17, section 4 applied, delta in 13.2c). v0.5 changes: names `sales_invoice_mode`, `auto_reserve` and `effective_from` (X3), lock sort tuple (chain type, company, scope_key) (X4), `migration_document_max_lines` (X6), the configuration tables of 04 in the overview (F3), `item_partner` key with `company_key` (F4), end-version rule for V tables (F7), role table rules (F8), `retention_floor` (E2), `master_change_log` `app_id` and CLEAR (E3), tax determination tie-break and NOT_REGISTERED (F1), `return_type` on `tax_code_version_box`, series assignment `effective_from` as DATE (A3). Earlier v0.4 added: the `upsert` rule against `expected_version` confirmed (Q14, 14 section 11, no longer proposed), the settlement reversal command renamed `vat-returns:reverse-settlement` (permission `vat.settle`) in the permission map, and the status of the reverse commands as adopted. Earlier: v0.3 (second re-baseline pass, 14, sections 8, 9 and 10 applied) added: the `write.config` and `write.master` split confirmed (Q12), `match_mode` and `allow_invoice_before_receipt` kept in `company_order_setting_version` (S1, Q13), `sales_invoice_mode` default CORE_BUILDS for new companies (S2), a rule for `upsert` against `expected_version` (Q14, confirmed at v0.4), the `chain_head` scope key with one VAT_RETURN chain per company (K1), and the new reverse commands of 06 in the permission map. Earlier: v0.2, re-baselined for the decisions of the scope review (14, sections 8 and 9). Builds on 00-design-principles v0.4, ADR-001 to ADR-174 and specs 02 to 16. v0.2 adds: the role table with the required open-item mode per role and the unique key with the VAT registration (D5, ADR-149), the permission split `write.config` and `write.master` (D10, ADR-154), the completed table overview with the tables of specs 08 to 16 (including `chain_head`, K1, ADR-158, and the platform tables of 15 and 16), the thinned order setting with the versioned invoice mode and the auto-reservation setting (S1 to S3, ADR-155 to ADR-157), the rate usage rule without clearing (D9, ADR-153), the retention maintenance by batch job (D3, ADR-147), and the readiness checks of the later specs. ADR-137 to ADR-144 are raised in specs 15 and 16.
Scope: reference data, organisation (tenant, group, company), chart of accounts and account rules, system account roles, dimensions, currencies and exchange rates, tax configuration, business partners, banking, payment terms, change audit, configuration packages, the create/read/update/deactivate contract for these tables, and the **overview of all configuration and master tables of the core** (section 3), including those specified in other specs.
Out of scope: posting rules engine for business events (ADR-012), field specs of tables owned by other specs (items and units in 10, VAT in 08, orders in 11, retention and export in 12, migration in 13, extensions and app registration in 15, planning data in 16), read and query APIs, authentication and user management, tenant provisioning (platform).
Conventions, lock classes and types as in 02-journal-document-core, section 1. Transaction commands, error areas and the permission table are in 06.

## 1. Decisions taken

| Topic | Decision |
|---|---|
| Change pattern | **Configuration** is versioned: insert-only version rows with a validity, the history is the audit trail. **Master data** is current-state: one row, a `row_version`, and a generic `master_change_log`. Personal-data fields appear in the log as "changed" only, never with values |
| System accounts | One `account_role_assignment` table maps a fixed list of roles (rounding, FX, retained earnings, IC and so on), optionally per currency, counterpart or VAT registration, to accounts. The role table (6.3) states the required open-item mode of every role, also of the roles resolved by `account_determination` (D5, ADR-149) |
| Permissions | Writing configuration needs `write.config`, writing master data `write.master`, with the fixed exceptions `config.apply`, `company.activate` and `history.open` (11.1, D10, ADR-154) |
| Order settings | `company_order_setting_version` keeps the line tolerance defaults, `match_mode_default`, `allow_invoice_before_receipt`, the per-company `sales_invoice_mode` (CORE_BUILDS or APP_SUPPLIES, default CORE_BUILDS) and the `auto_reserve` setting, default off (5.7, S1 to S3) |
| Chains | The head of every hash chain is a row of one `chain_head` table (K1, ADR-158). The six head tables of earlier drafts are gone |
| Dimensions | Dimension values are tenant-wide with an optional company restriction (null = all companies of the tenant) |
| Partners | One tenant-level `business_partner` with customer and supplier roles, personal data in a separate anonymisable table, per-company relation rows |
| Reference data | Currencies, countries and similar lists are global, read-only tables without `tenant_id`. The only exception to P7 |
| Templates | Country templates (chart of accounts, tax codes, rules, return boxes, roles) are versioned packages applied through the normal config API. No template tables in the data model |
| Concurrency | `row_version` with `expected_version` on config and master updates |
| Tax class | Account default plus optional line override, stored on the tax detail. The rule table is key-extensible, because the final determination design (origin, destination, account, material) is not fixed |

## 2. Conventions

### 2.1 Table patterns

| Pattern | Meaning | Columns added to every table of the pattern |
|---|---|---|
| **R** Reference | Global, read-only, platform-maintained, no `tenant_id` | none |
| **V** Versioned config | Insert-only. A change is a new row with a later validity. No UPDATE, no DELETE. Current version = the row valid at the relevant date. **End-version (F7):** an object is retired by inserting a new version row with `valid_to` set, never by updating the earlier row. The guards of 2.3 apply to the `valid_from` of the end-version. After the `valid_to` the object does not apply | `created_at`, `created_by` |
| **M** Master, current-state | One current row. UPDATE by command with `expected_version`. Deactivation instead of deletion. Every change appended to `master_change_log` | `row_version` INT, `created_at`, `created_by`, `updated_at`, `updated_by` |
| **E** Event/log | Insert only | as stated per table |
| **S** System state | Written only by system commands as part of their transaction (heads, counters, offsets). Never through the generic operations of 11.1. No `master_change_log` rows (D2, ADR-146) | as stated per table |

Combinations in the overview (section 3) read as "E + S" (insert-only rows with S columns) or "M + S".

The shared columns are not repeated in the table specs below.

### 2.2 Two validity notions

| Column | Type | Meaning | Used for |
|---|---|---|---|
| `valid_from`, `valid_to` | DATE | Real-world validity, compared with the posting or document date | Tax codes, tax rules, rates, partner registrations, dimension values, accounts |
| `effective_from` | TS UTC | When a rule starts to apply to commands | Account roles, settings, `posting_window` (04). **Exception (A3):** `number_series_assignment.effective_from` is a DATE (the fiscal year start): series are resolved by the posting date's fiscal year, not by command time |
### 2.3 Rules for all config and master tables

- **No hard delete through the API.** "Delete" means deactivation (`active` = false, or `valid_to` set). Physical deletion happens only through the retention job and tenant deletion (compliance domain). The API therefore has create, read, update and deactivate (Q2).
- **Immutable once referenced.** Columns marked "immutable after posting" (IAP) cannot change once any posted record refers to the row. The command rejects with `CONFIG.IMMUTABLE_AFTER_POSTING`.
- **Closed-period guard.** A new version of a V table must have `valid_from` not earlier than the start of the first not-hard-closed period of every company it affects, so closed history is not rewritten. It must also be later than the latest existing version of the same object.
- **Referential integrity.** All references are composite and tenant-led (ADR-002). A referenced row cannot be deactivated if that would leave a mandatory role without account (e.g. the retained earnings account).
- **Audit.** V tables: `created_by`, `created_at` on each version. M tables: `master_change_log`. Both are insert-only for the application role. Every change also writes an outbox event (15, section 6) in the same transaction.
- **S columns.** An S column of an M table (for example `tax_account`, `first_used_at`, `retention_until`, `restriction_status`) is changed only by the system command that owns it, never through `{resource}:update`, and without `master_change_log` rows. Each such change has its own event as defined by the owning spec (D2, ADR-146). The L1 and L2 columns of config and master tables follow the generic rules above.
- **Permissions.** The generic operations need `write.config` or `write.master` by resource (11.1). Reads need `read.config` (09).

## 3. Table overview

### 3.1 Tables specified in this spec

| # | Table | Pattern | Layer |
|---|---|---|---|
| 1 | `ref_currency` | R | Reference |
| 2 | `ref_country` | R | Reference |
| 3 | `ref_country_eu_membership` | R | Reference |
| 4 | `tenant` | M | Organisation |
| 5 | `tenant_setting` | M | Organisation |
| 6 | `company_group` | M | Organisation |
| 7 | `company` | M | Organisation |
| 7a | `ledger` | M | Organisation (5.4a, ADR-228) |
| 8 | `company_setting_version` | V | Organisation |
| 9 | `group_membership` | V | Organisation |
| 10 | `gl_account` | M | Chart of accounts |
| 11 | `account_dimension_rule` | M | Chart of accounts |
| 12 | `account_role_assignment` | V | Chart of accounts |
| 13 | `group_chart_account` | M | Chart of accounts |
| 14 | `account_group_mapping` | V | Chart of accounts |
| 15 | `dimension_type` | M | Dimensions |
| 16 | `dimension_value` | M | Dimensions |
| 17 | `tenant_currency` | M | Currency |
| 18 | `exchange_rate` | M (usage-locked) | Currency |
| 19 | `tax_class` | M | Tax |
| 20 | `tax_return_box` | M | Tax |
| 21 | `tax_code` | M | Tax |
| 22 | `tax_code_version` | V | Tax |
| 23 | `tax_code_version_box` | V | Tax |
| 24 | `tax_determination_rule` | V | Tax |
| 25 | `tax_determination_alternative` | V | Tax |
| 26 | `business_partner` | M | Partners |
| 27 | `business_partner_pii` | M (anonymisable) | Partners |
| 28 | `partner_company_relation` | M | Partners |
| 29 | `partner_bank_account` | M (anonymisable) | Partners |
| 30 | `partner_tax_registration` | M | Partners |
| 31 | `company_bank_account` | M | Partners |
| 32 | `payment_terms` | M | Partners |
| 33 | `master_change_log` | E | Audit |
| 34 | `applied_config_package` | E | Audit |

Tables 1 to 3 and 4 are platform-level (outside tenant isolation, A6). All others lead with `tenant_id`. `ref_country_eu_membership` is a global reference table like `ref_currency` and `ref_country` and is part of the ERD with them.

### 3.2 Configuration and master tables specified in other specs

Listed here so that this overview is complete. The owning spec defines the columns. Pattern letters as in 2.1.

| Table | Pattern | Layer | Owner |
|---|---|---|---|
| `company_vat_registration` | M | Tax | 08, 4.1 |
| `fiscal_calendar` | M (versioned by 04, affects only years opened later) | Calendars and periods | 04, 3.1 |
| `posting_window` | V (insert only, `effective_from` TS) | Calendars and periods | 04, 4.1 |
| `number_series` | M (format closed once numbers are issued) | Number series | 04, 5.1 |
| `number_series_assignment` | V (insert only, `effective_from` DATE, A3) | Number series | 04, 5.2 |
| `ref_unit` | R | Reference (global, outside tenant isolation like 1 to 3) | 10, 3.1 |
| `item_group` | M | Inventory master | 10, 3.2 |
| `item` | M | Inventory master | 10, 3.3 |
| `item_unit_conversion`, `unit_conversion` | M | Inventory master | 10, 3.4 |
| `item_company` | M | Inventory master (also the stock lock row) | 10, 3.5 |
| `warehouse`, `warehouse_location` | M | Inventory master (`location_type`, 16, 6) | 10, 3.6 |
| `item_warehouse` | M | Inventory master | 10, 3.7 |
| `item_tracking` | M | Inventory master | 10, 3.8 |
| `account_determination` | V | Inventory and order account determination | 10, 3.9, 11, 3.3 |
| `company_order_setting_version` | V | Order settings (5.7) | 11, 3.1 |
| `retention_rule` | V | Compliance configuration | 12, 2.1 |
| `external_code_mapping` | V | Compliance configuration (SAF-T, EN 16931) | 12, 9.1 |
| `legacy_id_map` | M | Migration | 13, 3.5 |
| `item_partner` | V | Planning master data. Key carries `company_key` (0 = tenant row, a company id for a company override), like `account_role_assignment` (F4, 17). Written under `write.master` | 16, 3.1 |
| `business_calendar` | M | Calendars | 16, 3.2 |
| `business_calendar_version`, `business_calendar_exception` | V | Calendars. The key of the exception gets `created_at`, the latest row wins (F5) | 16, 3.2 |
| `company_calendar_assignment` | V | Calendars. Sentinel 0 for "company level" instead of NULL in the key (F6) | 16, 3.2 |
| `company_policy_setting` | V (insert only) | Policy selections of a company from the closed catalogue of 18, section 5 (ADR-194). Written by `config-packages:apply` or manually, `write.config` | 18, 5.1 |
| `applied_config_package_item` | E | Audit. One row per object a package apply created, versioned or skipped (ADR-196). Insert only | 10.3, 18, 7.1 |
| `company_consolidation_setting_version` | V | Organisation. Parent, ownership percentage, consolidation method and translation method per company (ADR-224, 23) | 5.6a |
| `vat_deduction_key` | M | Tax. Named variable deduction rate per VAT registration (ADR-203) | 8.6 |
| `vat_deduction_rate` | V | Tax. Rate of a key, valid from a date, insert only (ADR-203) | 8.6 |

`journal_line_tax_evidence` (08, 2) is a transaction table (L2 rows on tax lines), not configuration, and is **not** listed here. `purchase_tolerance_override` of 11, 3.1a is **removed** (S1, ADR-155). Transaction, event and log tables are listed in their own specs, not here.

### 3.3 Platform tables of the extension and change-feed specs (15)

| Table | Pattern | Role | Owner |
|---|---|---|---|
| `app_registration` | M | Registered apps and their `app_code` | 15, 3.1 |
| `app_namespace` | M | Extension namespaces owned by an app | 15, 3.2 |
| `app_event_subscription` | M | Event types an app may read | 15, 3.3 |
| `app_consumer_offset` | M + S | Last acknowledged event position per app and consumer (`last_position` is S) | 15, 3.4 |
| `extension_definition` | M | Typed attribute definitions per entity type | 15, 3.5 |
| `extension_value` | M | Values per entity record. Outside every hash | 15, 3.6 |
| `outbox_event` | E | Change feed and audit stream (K3). Insert only except the retention purge | 15, 3.7 |
| `outbox_head` | S | Per-tenant position counter. Last lock of the order of 06, section 9 | 15, 3.8 |
| `chain_head` | S | One row per (`tenant_id`, `company_id`, `chain_type`, `scope_key`): `last_seq`, `last_hash`, `hash_version`, `updated_at`. Replaces `ledger_chain_head`, `clearing_chain_head`, `period_event_chain_head`, `vat_return_chain_head`, `stock_chain_head` and `fulfilment_chain_head` (K1, ADR-158) | 14, Q14 (columns), 06, 7.3 |

Chain types: LEDGER, CLEARING, PERIOD_EVENT, VAT_RETURN, STOCK, FULFILMENT. `scope_key` is the `ledger_id` for LEDGER and empty otherwise. The VAT_RETURN chain is one per company over all return types (14 section 10, K1). The event tables of the chains stay as specified in 02 to 05, 08, 10, 11. Lock order sorted by the tuple (chain type, company, scope_key) (X4, 06, 9), after the number counters. The `chain_head` rows are S rows: written only by the commands that append to the chain.

### 3.4 Readiness and the new tables

None of the tables of 3.3 is part of company readiness (11.3): apps and extensions are optional. The calendar and `item_partner` tables are optional as well.

## 4. Reference data (pattern R)

| Table | Key | Columns |
|---|---|---|
| `ref_currency` | `currency_code` (ISO 4217 alpha-3) | `numeric_code`, `name`, `minor_units` SMALLINT (decimal places, the amount scale per currency used in 06), `valid_from`, `valid_to` |
| `ref_country` | `country_code` (ISO 3166 alpha-2) | `alpha3`, `name`, `valid_from`, `valid_to` |
| `ref_country_eu_membership` | (`country_code`, `valid_from`) | `valid_to`. Date-dependent EU membership for VAT rules (e.g. a country joining or leaving) |

Maintained by platform releases. No API for tenants. Not part of any hash.

## 5. Organisation

### 5.1 `tenant` (M, platform-level)

PK: `tenant_id`. Columns: `tenant_code` (unique), `name`, `status` (ACTIVE, SUSPENDED, EXPORTED, DELETION_PENDING, DELETED, see 12, 6.1), `purpose` (PRODUCTION, REHEARSAL, TEST: rehearsal and test tenants have relaxed anchoring and deletion rules, 13, 2.2), `created_at`. Provisioning is a platform operation, out of scope.

### 5.2 `tenant_setting` (M)

PK: `tenant_id` (one row).

| Column | Type | Null | Notes |
|---|---|---|---|
| rate_fallback_days | SMALLINT | N | ADR-019: how far back a missing rate may be taken |
| command_log_retention_days | INT | N | 06 Q2, default 90 |
| max_batch_items | INT | N | 06 Q11, default 500 |
| lock_timeout_ms | INT | N | 06, section 9 |
| pivot_currency | CODE | Y | Currency used to derive cross rates (7.2). Null disables cross rates |
| read_log_retention_days | INT | Y | Retention of `read_access_log` rows (09, 5.2). Null: the longest retention rule of the tenant's companies |
| migration_max_history_years | SMALLINT | N | Maximum history fiscal years of a migration (13, 4.2). Default 3. The cutover `fiscal_year` carries `history_until_period` (D8, 04, 13): history guards key on it, this setting does not |
| migration_commit_chunk_documents | INT | N | Maximum documents and lines per commit chunk (13, 3.6). Default 20,000 |
| migration_document_max_lines | INT | N | Maximum lines per migration document, the same limit for all migration documents (13, 3.6, 6.3). Default 5,000 (X6) |
| migration_stage_batch_size | INT | N | Maximum records per `migration-records:stage` call |
| master_batch_max_items | INT | N | Maximum items per `{resource}:upsert-batch` call (11.5). Default 500 |
| contains_max_range_months | SMALLINT | N | Longest date range accepted together with a `contains` filter on ledger resources (09, 2.4.1). Default 12 |
| export_storage | TEXT(300) | Y | Reference of the external object storage for exports (credentials outside the core, 12, 7.1) |
| export_expiry_days | SMALLINT | N | Default 14. Not applied to the export that backs a tenant deletion: it does not expire before `waiting_until` + 7 days (E1, 12). No separate setting |
| deletion_waiting_days | SMALLINT | N | Waiting period of a tenant deletion, default 30, minimum 7 (12, 6.3) |
| dsr_response_days | SMALLINT | N | Response period for data subject requests, default 30 (12, 5.1) |
| anonymisation_dry_run_weeks | SMALLINT | N | Weeks of scheduled DRY_RUN before the job executes automatically. Default 4 (12, 4.3). `anonymisation_first_run_at` (TS, S) records the first scheduled run |
| outbox_app_event_retention_days | INT | N | Days after which app events (not audit events) may be purged, once all active consumers have read past them. Default 30 (15, 5.4) |
| outbox_consumer_max_lag_days | INT | N | A consumer inactive longer than this no longer blocks the purge and gets `EVENT.POSITION_EXPIRED` on return. Default 90 (15, 5.4) |
| extension_max_definitions | SMALLINT | N | Maximum active extension definitions per entity type and namespace. Default 50 (15, 3.5). Name confirmed (14, section 12 follow-up, 17, section 5). |
| anchor_pending_deadline | SMALLINT | N | Hours after which a `chain_anchor` that is still PENDING is reported as a warning by `chains:verify` (02, 9.5, A2). Default 24 (17, section 5). A warning only, the chain does not fail |

### 5.3 `company_group` (M)

PK: (`tenant_id`, `group_id`). Unique (`tenant_id`, `group_code`).

| Column | Type | Null | Notes |
|---|---|---|---|
| group_code, name | CODE, TEXT(100) | N | |
| group_currency | CODE | N | IAP. FK `ref_currency`. Group amount currency (ADR-017) |
| inventory_cost_scope | CODE | N | COMPANY or WAREHOUSE. Cost per company, item and batch, or per warehouse, item and batch (10, 3.10, ADR-097). IAP once any member company has a stock document. Default COMPANY |
| active | BOOL | N | |

### 5.4 `company` (M)

PK: (`tenant_id`, `company_id`). Unique (`tenant_id`, `company_code`).

| Column | Type | Null | Notes |
|---|---|---|---|
| company_code | CODE | N | |
| legal_name | TEXT(200) | N | Legal entity name. Organisation data, not personal data |
| legal_registration_id, legal_registration_scheme | TEXT(50), CODE | Y | Seller legal registration (EN 16931, 12, 9.2) |
| electronic_address, electronic_address_scheme | TEXT(100), CODE | Y | Seller endpoint (EN 16931) |
| country_code | CODE | N | IAP. Home country. FK `ref_country` |
| local_currency | CODE | N | IAP |
| reporting_currency | CODE | Y | IAP. Second currency, e.g. EUR for SAF-T (ADR-020) |
| fiscal_calendar_id | ID | N | IAP once a fiscal year is opened (04) |
| status | CODE | N | DRAFT, ACTIVE, INACTIVE. DRAFT until `companies:activate` passes the readiness check (11.3) |
| package_code, package_version | CODE, TEXT | Y | Last applied configuration package (informational, truth in `applied_config_package`) |

Group membership is not a column (see 5.6). A company must be ACTIVE for any posting.

### 5.4a `ledger` (M, ADR-228, F-IMPL-1)

The specs use `ledger_id` on documents, lines, number series assignments and as the scope of the LEDGER chain (02, 3 and 9.2, 04, 5.2, 06, 5.2). This table is the object they refer to.
PK: (`tenant_id`, `company_id`, `ledger_id`). Unique (`tenant_id`, `company_id`, `ledger_code`). FK (`tenant_id`, `company_id`) to `company`.

| Column | Type | Null | Notes |
|---|---|---|---|
| ledger_code | CODE | N | |
| is_default | BOOLEAN | N | Exactly one default ledger per company (partial unique index). A request without `ledger_id` takes the default ledger (06, 5.2) |
| active | BOOLEAN | N | An inactive ledger takes no posting. A posting to a ledger that is unknown, inactive or of another company is rejected with `LEDGER.NOT_FOUND` (06, 2.4) |

Release 1 has one ledger per company, created by the configuration (the configuration package or the master data commands) while the company is DRAFT. `companies:activate` does not create it: the readiness check requires an active default ledger (11.3). The commands that write the table follow the master data pattern of 11.1 and need `write.config`. Parallel ledgers (02, Q4) stay a later decision.

### 5.5 `company_setting_version` (V)

PK: (`tenant_id`, `company_id`, `effective_from`). Resolution: the row with the highest `effective_from` not later than the command time (as `posting_window`).

| Column | Type | Null | Notes |
|---|---|---|---|
| tax_rounding_mode | CODE | N | PER_DOCUMENT or PER_LINE (ADR-027) |
| tax_amount_tolerance | AMT | N | Allowed difference between supplied and computed tax (ADR-027), in local currency |
| rate_override_tolerance_pct | RATE | N | Allowed deviation of a supplied rate from the table rate (ADR-019) |
| soft_close_requires_reason | BOOL | N | Whether posting into SOFT_CLOSED needs a free-text reason in the request (R1: false) |
| einvoice_rule_set | CODE | Y | The fixed rule set of the e-invoice completeness check (12, 10, ADR-221, 22, delta 3). A closed list defined by the core release, one value per supported edition of EN 16931 (first value `EN16931_2017_A1`). Null: the check is not run and the data set reports `completeness` = NOT_CHECKED. An unknown code is rejected with `CONFIG.EINVOICE_RULE_SET_UNKNOWN`. A new edition is a new code and a new version row from the date the company moves. Package-supplied values come with the edition decision (open) |

### 5.6 `group_membership` (V)

PK: (`tenant_id`, `company_id`, `valid_from`). Columns: `group_id`, `valid_to` (set by the next version or by leaving). A company belongs to one group at a time (no overlap, checked on insert). Posted data is never restated on a change (ADR-018). **Cost scope rule (10, Q10, 3.10):** a new membership row is rejected with `CONFIG.COST_SCOPE_CONFLICT` if the new group's `inventory_cost_scope` differs from the scope in force for a company that already has a stock document. A change of `company_group.inventory_cost_scope` itself stays IAP (5.3).

### 5.6a `company_consolidation_setting_version` (V)

ADR-224, spec 23, section 3. PK: (`tenant_id`, `company_id`, `effective_from`). Resolution as `company_setting_version` (5.5): the row with the highest `effective_from` not later than the reporting date. Organisation data, no personal data. A new row never restates anything (ADR-018).

| Column | Type | Null | Notes |
|---|---|---|---|
| parent_company_id | ID | Y | The immediate parent in the group. Null for the top company. A member of the same group at `effective_from`, not the company itself, no cycle at any date |
| ownership_pct | RATE | Y | The parent's direct share, above 0 and at most 100. Required with a parent, null without one. The effective group share is computed by the consolidation app |
| consolidation_method | CODE | N | `FULL`, `PROPORTIONAL`, `EQUITY` or `NOT_CONSOLIDATED`. The core does not judge the method against the percentage |
| translation_method | CODE | N | `NONE` (local currency equals the group currency), `CURRENT_RATE` or `TEMPORAL` (23, 3.2). `NONE` is rejected while the currencies differ and the other values while they are equal |

Errors: `CONFIG.NOT_A_GROUP_MEMBER` (no group membership at `effective_from`), `CONFIG.OWNERSHIP_INVALID`, `CONFIG.OWNERSHIP_CYCLE`, `CONFIG.TRANSLATION_METHOD_INVALID`. Acquisition and exit dates are the `valid_from` and `valid_to` of `group_membership` (5.6). The core stores no equity, purchase price or goodwill. Permission `write.config` (11.1).

Business units are dimension values (section 6.5), not organisation tables.

### 5.7 `company_order_setting_version` (V), thinned (S1, S2, S3)

Defined in 11, 3.1. The scope review (14, section 8) reduces it to the settings below. The matching tolerances of earlier drafts (`price_tolerance_pct`, `price_tolerance_amount_lc`, `quantity_tolerance_pct`) and the table `purchase_tolerance_override` are removed (S1, ADR-155). PK: (`tenant_id`, `company_id`, `effective_from`). Resolution as `company_setting_version` (5.5).

| Column | Type | Null | Notes |
|---|---|---|---|
| default_over_tolerance_pct, default_under_tolerance_pct | RATE | N | Defaults for the line tolerance of new order lines (L2 on the line). The only tolerance the core enforces: invoice and fulfilment quantity not above ordered plus the line tolerance. Initially 0 |
| match_mode_default | CODE | N | THREE_WAY or TWO_WAY, default for new purchase order lines (11, 3.1). Kept (S1, 14 section 10) |
| allow_invoice_before_receipt | BOOL | N | Allows TWO_WAY purchase lines for stock items (11, 3.1, 11 Q2). Kept (S1, 14 section 10) |
| sales_invoice_mode | CODE | N | **Default CORE_BUILDS for new companies** (S2, 14 section 10). CORE_BUILDS (the core selects the invoice lines by `invoice_policy`) or APP_SUPPLIES (the app sends complete lines with order and delivery references, and price and discount per line, stored beside the order price without a core price rule). Versioned with `effective_from`: a switch applies to invoices created from that time, earlier invoices are unaffected. Same validation, tax determination and posting in both modes (S2, ADR-156, 06, 7.4) |
| auto_reserve | BOOL | N | Default **false**. When true, a sales order line for a stocked item is reserved at creation, BEST_EFFORT only. Stricter modes (REQUIRED) are removed. Reservation records and commands stay as shared data (S3, ADR-157) |

`match_mode_default` and `allow_invoice_before_receipt` of 11, 3.1 stay in this table (decided, 14 section 10, Q13). The core enforces only references, quantity limit, control total and the GR/IR split. The initial version row of a new company sets `sales_invoice_mode` = CORE_BUILDS, so the readiness check of 11.3 passes without an explicit choice.

## 6. Chart of accounts and dimensions

### 6.1 `gl_account` (M)

PK: (`tenant_id`, `company_id`, `account_id`). Unique (`tenant_id`, `company_id`, `account_no`).

| Column | Type | Null | Notes |
|---|---|---|---|
| account_no | CODE | N | Company's account number. Mutable only while the account has no postings (Q5) |
| name | TEXT(100) | N | |
| account_type | CODE | N | IAP. ASSET, LIABILITY, EQUITY, REVENUE, EXPENSE. Balance sheet = ASSET, LIABILITY, EQUITY. P&L = REVENUE, EXPENSE (drives revaluation and year-end, 05) |
| account_group | CODE | Y | Free grouping code for reporting |
| standard_account_code | CODE | Y | Mapping to the standard reporting structure for SAF-T (ADR-011) |
| open_item_mode | CODE | N | IAP. NONE, CONTROL, GL_OPEN_ITEM (ADR-040) |
| currency_code | CODE | Y | IAP. If set, only this transaction currency may be posted |
| revalue_flag | BOOL | N | Balance sheet accounts only (05). Must be false for P&L accounts. Rejected when the account has mandatory dimension rules (05 Q3). **Rejected on the account of the role `RETAINED_EARNINGS`** (17, section 5, 05 5.1): setting `revalue_flag` on it, and assigning the role to an account with `revalue_flag`, reject with `CONFIG.REVALUE_FLAG_ON_RETAINED_EARNINGS` (11.2) |
| tax_code_rule | CODE | N | MANDATORY, OPTIONAL, FORBIDDEN (ADR-029) |
| default_tax_class_id | ID | Y | Account default tax class (section 8.1) |
| posting_blocked | BOOL | N | Blocks new postings, keeps the account readable |
| tax_account | BOOL | N | S. Set by the system when the account becomes a VAT account of a tax code version or the account of a `VAT_SETTLEMENT` role. Never reset. Such accounts accept only tax lines and settlement lines (08, 6.7) |
| valid_from, valid_to | DATE | N, Y | Posting date must lie within. Both not IAP |
| active | BOOL | N | False hides the account from new use |

### 6.2 `account_dimension_rule` (M)

PK: (`tenant_id`, `company_id`, `account_id`, `dimension_type_id`). Column `rule`: MANDATORY, OPTIONAL, FORBIDDEN (P11, ADR-010). Absence of a row means OPTIONAL. A change applies to new postings and to L2 changes from then on. It does not affect posted data (Q8).

### 6.3 `account_role_assignment` (V)

Maps a role the core understands to an account.
PK: (`tenant_id`, `company_id`, `assignment_id`). Unique (`tenant_id`, `company_id`, `role_code`, `currency_key`, `counterpart_key`, `vat_registration_key`, `effective_from`) where the keys are the value or a fixed marker for null. `vat_registration_key` is the nullable `vat_registration_id` (D5, ADR-149): without it two registrations could not each have a `VAT_SETTLEMENT` row.

| Column | Type | Null | Notes |
|---|---|---|---|
| role_code | CODE | N | From the fixed list below |
| currency_code | CODE | Y | Per-currency override. Null = default |
| counterpart_company_id | ID | Y | Intercompany roles only |
| vat_registration_id | ID | Y | `VAT_SETTLEMENT` only: the VAT registration the role belongs to (08, 6.2). Part of the unique key |
| account_id | ID | N | FK `gl_account`. Must satisfy the role's account rules |
| effective_from | TS | N | UTC |

#### Role table (D5, ADR-149)

The authoritative list of all account roles of the core, with the **required open-item mode** of the account (`gl_account.open_item_mode`, 6.1). Two tables resolve roles: `account_role_assignment` (this section, roles that do not depend on item group, warehouse, item or partner) and `account_determination` (10, 3.9, roles that do). A role is written only if the account satisfies its row in this table, else `CONFIG.ROLE_ACCOUNT_RULE_VIOLATED` with the role code, the account and the violated rule in `params`. `open_item_mode` and `account_type` are IAP, so an assigned account cannot later leave the rule.

| Role | Resolved by | Used by | Account type rule | Required open-item mode |
|---|---|---|---|---|
| `ROUNDING` | `account_role_assignment`, per currency optional | Rounding lines per currency (principle P4 of 00) | P&L | NONE |
| `TAX_ROUNDING` | `account_role_assignment` | ADR-027 | P&L | NONE |
| `FX_REALISED` | `account_role_assignment` | Clearing, ADR-038 | P&L | NONE |
| `FX_UNREALISED_GAIN`, `FX_UNREALISED_LOSS` | `account_role_assignment`, per currency optional | Revaluation, ADR-050 | P&L | NONE |
| `RETAINED_EARNINGS` | `account_role_assignment` | Year-end, ADR-055 | EQUITY, no mandatory dimension rules, **no `revalue_flag`** (`CONFIG.REVALUE_FLAG_ON_RETAINED_EARNINGS`) | NONE |
| `IC_RECEIVABLE`, `IC_PAYABLE` | `account_role_assignment`, per counterpart company | Intercompany, ADR-016 | Balance sheet | NONE |
| `VAT_SETTLEMENT` | `account_role_assignment`, per VAT registration | `vat-returns:settle`, ADR-028 and ADR-080 | Balance sheet | NONE |
| `MIGRATION_CLEARING`, `HISTORY_RESULT` | `account_role_assignment` | Migration (13, 4.1). Required before a migration batch can be opened | Balance sheet, no mandatory dimensions | NONE |
| `GR_IR`, `DROPSHIP_CLEARING` | `account_determination` | Goods receipt and dropship clearing, matched by supplier invoices (10, 7, 11) | Per 10 | **GL_OPEN_ITEM** (no partner) |
| `GR_IR_WRITE_OFF` | `account_determination`, same keys as the other determination roles (10, 3.9, 11, 3.3; catch-all rule allowed) | Counter account of `gr-ir:write-off` and its reversal `gr-ir:reverse-write-off` (11, 7.5, 02, 3). Separate from `PRICE_VARIANCE`: price difference and write-off stay separate in the ledger (17, section 5) | Per 11 (not fixed by D5) | NONE |
| `AR_CONTROL`, `AP_CONTROL` | `account_determination` | Receivable and payable control accounts of invoices (11, 3.3) | Per 11 | **CONTROL** |
| `INVENTORY`, `COGS`, `PRICE_VARIANCE`, `ADJUSTMENT_GAIN`, `ADJUSTMENT_LOSS`, `NEG_STOCK_VARIANCE`, `LANDED_COST_CLEARING`, `STOCK_TRANSFER_CLEARING`, `REVENUE`, `PURCHASE_EXPENSE` | `account_determination` | Inventory and order journals (10, 7, 11, 3.3) | Per 10 and 11 | NONE |

**Role rules (F8).** (1) `open_item_mode` and `account_type` of an account cannot change while a role row references it (the change rejects with `CONFIG.REFERENCED`), also where the field is not yet IAP. (2) One account has one role: an account may appear under several rows of the same `role_code` (per currency, counterpart or registration), never under two role codes (`CONFIG.ROLE_ACCOUNT_RULE_VIOLATED`, rule `ONE_ROLE_PER_ACCOUNT`). (3) `currency_code`: a role row with `currency_code` set needs an account whose `gl_account.currency_code` is null or the same currency. A default row (null currency) needs an account with null `gl_account.currency_code`. (4) `tax_account`: an account with `tax_account` = true accepts only the role `VAT_SETTLEMENT`. The system sets `tax_account` on the account of a `VAT_SETTLEMENT` row (6.1). Every other role rejects a `tax_account` account. Violations reject with `CONFIG.ROLE_ACCOUNT_RULE_VIOLATED`. The same rules apply to the roles of `account_determination` (10, 3.9).

The earlier statement of 10 that "GR_IR must be GL_OPEN_ITEM, others NONE" is replaced by this table. The account type rules of the determination roles stay with 10 and 11 (this table lists only what D5 fixes). Role codes beyond release 1 need an ADR.

Resolution at command time: the most specific row (currency, counterpart and VAT registration match) with the highest `effective_from` not later than now. No match: the command that needs the role is rejected with `CONFIG.ROLE_NOT_ASSIGNED` and the role code in `params`. Companies cannot be activated without the roles needed for the enabled features (11.3).

**Rounding and the writing of role rows (F-IMPL-16, ADR-230, 2026-10-26).**
1. **Which currency the `ROUNDING` row is resolved by.** By the transaction currency of the document: the row with that `currency_code`, else the default row (null currency). A document has one ROUNDING line whose three amounts are the differences in LC, GC and RC (02, 5.2, D9), so the one account serves all three. "Per currency" in the role table means per transaction currency.
2. **Resolution time.** Roles resolve at the time of the command, as written above, not at the posting date. A back-dated posting uses the role in force today. The history of the role table is the audit trail of which account was used when, and the document line carries the account that was used.
3. **Writing a row.** The command is `account-role-assignments:create` and writes the first row or a later version of the same key (role, currency, counterpart, registration). A version needs an `effective_from` later than the newest version of the key (`CONFIG.VALID_FROM_NOT_LATER`). `CONFIG.VALID_FROM_IN_CLOSED_PERIOD` does not apply to this table, because roles resolve at command time and not at a posting date. It writes an audit event `config.version_created` (15, 7) in the same transaction. `account_role_assignment` is a V table, so it has **no** `master_change_log` row (10.1: the version rows are the history). The event refers to the version row: `entity_type` ACCOUNT_ROLE_ASSIGNMENT, `entity_key` company and `assignment_id` (corrected 2026-10-26, replaces the earlier wording).
4. **`VAT_SETTLEMENT`.** A row needs an existing VAT registration (08, 6.2). The system does not set `tax_account` from the role. Both follow the VAT domain.
5. **Role account usable.** A role account that is inactive, posting-blocked or outside its validity at the posting date makes a posting that needs the role fail with `ACCOUNT.ROLE_ACCOUNT_NOT_USABLE` (06, 2.4), and makes the readiness check fail (11.3).

### 6.4 `group_chart_account` (M) and `account_group_mapping` (V)

Group reporting needs a common chart (ADR-011, ADR-017).
- `group_chart_account`: PK (`tenant_id`, `group_id`, `group_account_id`). Unique code. `name`, `account_type`, `active`, and `translation_rate_basis` (CODE, null: `CLOSING`, `AVERAGE` or `HISTORICAL`; null means the default of the account type: ASSET and LIABILITY `CLOSING`, REVENUE and EXPENSE `AVERAGE`, EQUITY `HISTORICAL`; read by the consolidation app only, ADR-227, 23, 4).
- `account_group_mapping` (V): PK (`tenant_id`, `company_id`, `account_id`, `valid_from`). `group_account_id`, `valid_to`. Mapping of a company account to a group account, effective-dated. One group account per company account at a time. The group account must belong to the group the company is a member of at `valid_from`, else `CONFIG.GROUP_ACCOUNT_OTHER_GROUP` (ADR-227). A change of group (5.6) remaps nothing: old mappings stay as history and mappings to the new group's accounts are needed from the date of the change (readiness warning, 11.3). In reads a mapping is resolved at the reporting date (09, 4.1, 23, 4).

### 6.5 Dimensions

#### `dimension_type` (M)

PK: (`tenant_id`, `dimension_type_id`). Unique (`tenant_id`, `type_code`).

| Column | Type | Null | Notes |
|---|---|---|---|
| type_code, name | CODE, TEXT(100) | N | |
| kind | CODE | N | IAP. STANDARD or FREE |
| standard_role | CODE | Y | IAP. For STANDARD only: COST_CENTER, PROJECT, PROFIT_CENTER, BUSINESS_UNIT. Maps to the typed columns on `journal_line` (ADR-034). The four standard types exist in every tenant and cannot be deactivated |
| active | BOOL | N | |

#### `dimension_value` (M)

PK: (`tenant_id`, `dimension_value_id`). Unique (`tenant_id`, `dimension_type_id`, `value_code`).

| Column | Type | Null | Notes |
|---|---|---|---|
| dimension_type_id | ID | N | IAP |
| company_id | ID | Y | Restriction. Null = all companies of the tenant. IAP once referenced |
| value_code, name | CODE, TEXT(100) | N | |
| parent_value_id | ID | Y | Optional rollup hierarchy within the type. No cycles |
| valid_from, valid_to | DATE | N, Y | Posting date must lie within (P11, ADR-010) |
| active | BOOL | N | |

A journal line's typed dimension column must reference a value whose type has the matching `standard_role`, whose `company_id` is null or equals the posting company. A change of `company_id` to a different company is rejected once the value is referenced.

## 7. Currency and exchange rates

### 7.1 `tenant_currency` (M)

PK: (`tenant_id`, `currency_code`). `active`. A currency must be listed here and active to be used as transaction, local, group or reporting currency in the tenant.

### 7.2 `exchange_rate` (M, usage-locked)

ADR-019: rates are configuration, the core never fetches them, apps or integrations load them through the API.
PK: (`tenant_id`, `rate_id`). Unique (`tenant_id`, `rate_type`, `from_currency`, `to_currency`, `valid_from`).
Index: (`tenant_id`, `rate_type`, `from_currency`, `to_currency`, `valid_from`) for the lookup.

| Column | Type | Null | Notes |
|---|---|---|---|
| rate_type | CODE | N | SPOT, CLOSING or VAT (VAT reporting amounts of tax lines, 08, 5.1a), and since ADR-225 AVERAGE and HISTORICAL (7.3). IAP |
| from_currency, to_currency | CODE | N | IAP |
| valid_from | DATE | N | IAP. Rate applies from this date until the next |
| rate | RATE | N | Mutable only while `first_used_at` is null |
| source | TEXT(100) | Y | Provider or feed name |
| first_used_at | TS | Y | S. Set by the posting and revaluation commands when a rate row is used in a posted record. Clearing performs no rate lookup and never sets it (D9, ADR-153). After that the row can be neither changed nor deactivated (ADR-019) |

Derivation (Q9 decided), in this order, for the pair (A to B), rate type and date:
1. **Direct:** the row for A to B valid at the date, with the fallback of ADR-019.
2. **Inverse:** if only B to A exists, rate = 1 / rate(B to A).
3. **Cross:** if neither exists and `tenant_setting.pivot_currency` is set, rate = rate(A to pivot) x rate(pivot to B), each obtained by steps 1 and 2.
4. None found: `RATE.RATE_NOT_FOUND`.
Derived rates are rounded to the scale of the `RATE` type and stored as used on the line. Every contributing table row gets `first_used_at` set. The fallback window applies to each contributing row separately.

An error is corrected by creating a new row only if no row exists for that date. If the wrong rate is already used, correction happens through reversal and repost of the documents, never by changing the rate. Because rates are usage-locked rows, they are an M table with a special guard, and are listed in `master_change_log`.

### 7.3 Rate types of consolidation and `exchange-rates:mark-used` (ADR-225, 23, 5)

- **AVERAGE:** the average rate of a period for a currency pair. `valid_from` is the first day of the period, the row applies until the next row. Computed by the app or a provider, never by the core.
- **HISTORICAL:** the rate at an event date (acquisition, capital contribution, dividend). `valid_from` is the event date, one row per event. The app reads the row with that exact `valid_from`.
- **No core command uses them.** No posting, clearing or revaluation looks up an AVERAGE or HISTORICAL rate: no fallback window, no override tolerance, no inverse or cross derivation (Q9 above) and no `first_used_at`. The pair is loaded explicitly, normally local to group currency. Reading is the generic list with a `rate_type` filter (09, 3).
- **`exchange-rates:mark-used`:** payload `rate_ids[]` (up to `master_batch_max_items`) and `purpose_ref` (TEXT(100), for example the consolidation run reference). Sets `first_used_at` on every named row that has none, for any rate type, so the usage lock above applies (the row can no longer change or be deactivated). Idempotent per key. Writes a `master_change_log` row per rate (field `first_used_at`) and the event `master.changed` (15, 6). Permission `write.config`. An unknown rate id rejects the whole command with `SCHEMA.INVALID_VALUE` and the id in `params`.

## 8. Tax configuration

### 8.1 `tax_class` (M)

PK: (`tenant_id`, `tax_class_id`). Unique code. `name`, `active`. A free list defining classes for items and services (e.g. standard goods, food, books, domestic services). The item master supplies the class through `item.tax_class_id` (10, 3.3), see 8.5.

### 8.2 `tax_return_box` (M)

PK: (`tenant_id`, `country_code`, `return_type`, `box_code`). `name`, `box_group`, `active`. The boxes of the country's VAT returns (ADR-028), per return type (STANDARD, EC_LIST, OSS, IOSS, 08, 6.1). Loaded from the country package.

### 8.3 `tax_code` (M) and `tax_code_version` (V)

`tax_code`: PK (`tenant_id`, `company_id`, `tax_code_id`). Unique (`tenant_id`, `company_id`, `code`). Columns: `code`, `description`, `tax_type` (IAP: OUTPUT, INPUT, EXEMPT, ZERO_RATED), `vat_registration_id` (IAP, FK `company_vat_registration`, 08), `active`.

`tax_code_version`: PK (`tenant_id`, `company_id`, `tax_code_id`, `valid_from`). The version in force at the posting date is stored on every tax line (`tax_code_version_id` in 02).

| Column | Type | Null | Notes |
|---|---|---|---|
| valid_from, valid_to | DATE | N, Y | |
| rate | RATE | N | Percent. 0 for EXEMPT and ZERO_RATED |
| vat_account_id | ID | N | VAT account for the tax line (ADR-026). Balance sheet account |
| reverse_charge | BOOL | N | True: the code produces an output and a deductible tax line (08, 5.2) |
| en16931_vat_category | CODE | Y | VAT category of the standard for e-invoices (S, Z, E, AE, K, G, O, L, M). Required for ZERO_RATED, EXEMPT, reverse charge and intra-EU codes (12, 9.2) |
| exemption_reason_code, exemption_reason_text | CODE, TEXT(200) | Y | Exemption reason of the e-invoice VAT breakdown |
| reverse_charge_account_id | ID | Y | Required when `reverse_charge`: account of the deductible (INPUT) side |
| ec_list_category | CODE | Y | GOODS, SERVICES, TRIANGULATION. Marks the code for the EC Sales List |
| supply_kind | CODE | Y | GOODS or SERVICES. Used by OSS and IOSS return rows |
| evidence_required_type | CODE | Y | Evidence type expected for lines with this code (08, 5.3) |
| deductible_pct | RATE | N | Fixed deductible share of the input tax in percent, 0 to 100, default 100 (ADR-203, 19, 3.1). Only for `tax_type` INPUT (including reverse-charge codes). A version of another type with a value other than 100, a `deduction_key` or a `deduction_cap` is rejected with `CONFIG.DEDUCTION_ON_NON_INPUT_CODE` |
| deduction_key | CODE | Y | Names a deduction key of the code's VAT registration (8.6). The share is `deductible_pct` times the key rate at the tax date. Unknown key: `CONFIG.DEDUCTION_KEY_UNKNOWN` |
| deduction_cap | CODE | N | NONE (default) or SUPPLIED_AMOUNT: the caller supplies the deductible tax amount per line (06, 5.2, `deductible_tax_amount_tc`) |

`tax_code_version_box` (V): PK (`tenant_id`, `company_id`, `tax_code_id`, `valid_from`, `line_side`, `return_type`, `box_code`). Columns `line_side` (PRIMARY, or COUNTER for the deductible side of a reverse-charge pair, 08), `return_type` (STANDARD, EC_LIST, OSS, IOSS: part of the key because `tax_return_box` is keyed (`country_code`, `return_type`, `box_code`), 8.2), `amount_kind` (BASE or TAX), `sign` (+1 or -1). Maps a tax code version to return boxes (ADR-028). **Side derivation:** COUNTER is valid only on a version with `reverse_charge` = true of a code with `tax_type` INPUT, and denotes the deductible INPUT side (account `reverse_charge_account_id`). Every other row is PRIMARY.

### 8.4 `tax_determination_rule` (V) and alternatives

Determines the tax code for a taxed base line (ADR-026). The key set is extensible, because the final design (origin, destination, account, material) is open (Q1): every key column is nullable and null means "any". Adding a key later means a new nullable column, and existing rules keep their meaning.

`tax_determination_rule`: PK (`tenant_id`, `company_id`, `rule_id`, `valid_from`).

| Column | Type | Null | Notes |
|---|---|---|---|
| valid_from, valid_to | DATE | N, Y | Compared with the posting date |
| transaction_type | CODE | Y | SALES or PURCHASE. Derived from the document type (AR types: SALES, AP types: PURCHASE) |
| origin_country | CODE | Y | Country the goods or service come from. Resolved from the line, else the document, else the default by direction: company country for sales, partner country for purchases (Q1 decided) |
| destination_country | CODE | Y | Country the goods or service go to. Same resolution. Default: partner country for sales, company country for purchases |
| origin_eu | BOOL | Y | Derived key (ADR-200): true if the resolved origin country had EU membership at the `tax_date`, false if not, from `ref_country_eu_membership` (4). A country without a valid membership row is false. Null means any. The company's own country is a member or not like any other |
| destination_eu | BOOL | Y | Derived key (ADR-200): the same for the resolved destination country |
| partner_vat_status | CODE | Y | REGISTERED or NOT_REGISTERED, from `partner_tax_registration` for the **destination country** of the line. An absent registration row or an expired one (`valid_to` before the tax date) is NOT_REGISTERED (F1) |
| account_id | ID | Y | The account being posted (the base line's account) |
| tax_class_id | ID | Y | Material or service class: the line's class, else the account's default class |
| priority | SMALLINT | N | Explicit rank: the lowest value wins first (ADR-192). Equal priority is settled by specificity, then by `rule_id` |
| tax_code_id | ID | N | Result |

Matching algorithm:
1. Candidates are rules valid at the posting date whose non-null key columns all equal the request's values (the company is implied). `origin_eu` and `destination_eu` are compared with the EU membership of the resolved origin and destination country at the tax date (ADR-200). A rule with only an EU flag therefore covers every member state, including the company's own country: a domestic rule with explicit countries and a lower `priority` value is the way to exclude it.
2. The candidate with the lowest `priority` wins (explicit rank, ADR-192). Equal priority: the candidate with the most non-null key columns wins (most specific). Still equal (possible for rules with different key sets of the same size): the lowest `rule_id` wins (F1). The result is always deterministic.
3. Equal priority on the same key set is rejected when the rule is written (`CONFIG.OVERLAPPING_RULE`). Rules with different key sets and equal priority are not checked against each other and are settled by specificity and then by the `rule_id` tie-break of step 2.
4. No candidate: `TAX.NO_RULE_MATCHED` (06).

`tax_determination_alternative` (V): PK (`tenant_id`, `company_id`, `rule_id`, `valid_from`, `alt_tax_code_id`). The tax codes a caller may supply instead of the determined one, for rule versions (ADR-026).

**Partnerless documents (F1).** A document without `partner_id` has no partner country. For a taxed base line it needs an explicit `origin_country` and `destination_country` (line or document), else the command is rejected (`TAX.ORIGIN_DESTINATION_REQUIRED`, 06). The direction defaults below apply only when a partner exists.

Request fields that feed the keys: header `partner_id` (for partner country and VAT status), document type (transaction type), line `tax_class_id` (optional), base line `account_id`. Origin and destination are optional fields on the document and on each line (line overrides document, then defaults by direction, 06 and Q1). The resolved origin, destination, partner VAT status and the derived EU flags are stored on `journal_line_tax`.

### 8.5 Tax class on the line

The class used for determination is the line's `tax_class_id` if supplied. Order and invoice lines for items default it from `item.tax_class_id` (10, 3.3) when the order or invoice command builds the line. If no class is supplied, the account's `default_tax_class_id` applies. It is stored on `journal_line_tax` (delta to 02). If none exists, rules with a null `tax_class_id` can still match.

### 8.6 Deduction keys and rates (ADR-203, 19)

A deduction key is a named variable deduction rate of one VAT registration (pro rata, estimate, sector, area). The core does not compute it: it is loaded like an exchange rate (A1 of 19).

`vat_deduction_key` (M): PK (`tenant_id`, `company_id`, `registration_id`, `key_code`). Columns `kind` (PRO_RATA, ESTIMATE, SECTOR, AREA), `description`, `active`, `row_version`. The country package creates the keys its codes use (18), the company creates others. `kind` is IAP once a rate of the key has been used (`CONFIG.DEDUCTION_KEY_REFERENCED`). Deactivation is rejected while an active code version names the key.

`vat_deduction_rate` (V, insert only): PK (`tenant_id`, `company_id`, `registration_id`, `key_code`, `valid_from`).

| Column | Type | Null | Notes |
|---|---|---|---|
| valid_from, valid_to | DATE | N, Y | Compared with the `tax_date` of the tax line (19, A2). V rules of 2.3 apply: a version ends by inserting a row with `valid_to`, never by update |
| rate_pct | RATE | N | 0 to 100 |
| rate_status | CODE | N | PROVISIONAL or FINAL. Informational in release 1, the hook of the year-end adjustment (19, 9) |
| basis_note | TEXT(200) | Y | For example the period of the turnover the rate rests on. Free text, no personal data |
| created_by, created_at | TEXT(100), TS | N | |

Resolution: the row valid at the tax date. None: the posting is rejected with `TAX.DEDUCTION_RATE_NOT_FOUND`. A rate that a posted line used is never changed. A correction is a new version from a later date, and retroactive corrections are an adjustment (19, 9), not a rate edit. Changes are audited in `master_change_log` (key) and by the version rows (rate). Companies with a code that names a key need a rate valid at the first tax date: readiness warning (11.3).

## 9. Partners and banking

### 9.1 `business_partner` (M)

PK: (`tenant_id`, `partner_id`). Unique (`tenant_id`, `partner_code`).

| Column | Type | Null | Notes |
|---|---|---|---|
| partner_code | CODE | N | Business key, no personal data allowed in it |
| partner_kind | CODE | N | IAP. ORGANISATION or PERSON |
| is_customer, is_supplier | BOOL | N | A role can be added any time. Removed only if no posted record uses it |
| ic_company_id | ID | Y | Partner that is a company of the tenant (intercompany). Used by IC accounts and elimination |
| tenant_credit_limit | AMT | Y | Credit limit of the customer across all companies of the tenant, in `tenant_credit_limit_currency`. Informational, never enforced. Compared with the sum of exposures of all companies by `credit-exposures:query` with scope TENANT (11, 8.1). For partners of kind PERSON, the credit limits (this one and the company-level one) are personal data: omitted without `read.pii`, cleared by the anonymisation job |
| tenant_credit_limit_currency | CODE | Y | Required when `tenant_credit_limit` is set |
| status | CODE | N | ACTIVE, BLOCKED, ANONYMISED |
| retention_until | DATE | Y | S. The latest `retention_until` of any record referencing the partner (12, 4.2). Maintained by a **batch job**, not by posting or order commands, so no command locks or writes this row (D3, ADR-147). It is a derived maximum and is recomputed in full by the job. Its change is an S change without `master_change_log` row (2.3, D2) |
| retention_floor | DATE | Y | S. Stored minimum of `retention_until` (E2). Set only by `retention:extend` (12), which is limited to record classes that store a date. The batch recomputation of `retention_until` takes the maximum of the derived value and `retention_floor`, so it can never shorten an extension. Its change is an S change with its own audit event, no `master_change_log` row |
| restriction_status | CODE | N | S. NONE or RESTRICTED. Set only by data subject request commands (12, 5.3). Default NONE |
| anonymised_at | TS | Y | Set by the retention job (P8) |

Ledger rows reference only `partner_id` (P8). Nothing in this table is personal data.

### 9.2 `business_partner_pii` (M, anonymisable)

PK: (`tenant_id`, `partner_id`). 1:1 with `business_partner`.

| Column | Type | Null | Notes |
|---|---|---|---|
| legal_name, trade_name | TEXT(200) | N, Y | |
| address_line_1, address_line_2, postal_code, city | TEXT | Y | |
| country_code | CODE | N | Also drives the partner country for tax rules (not erased: country is kept as a non-identifying value in the tax registration table) |
| email, phone, contact_person | TEXT | Y | |
| electronic_address, electronic_address_scheme | TEXT(100), CODE | Y | Buyer endpoint for e-invoices (12, 9.2) |
| legal_registration_id | TEXT(50) | Y | Legal registration id (12, 9.2) |

The legal snapshot of a document is copied from here at posting (ADR-064). The retention job overwrites the personal columns and sets `business_partner.status` = ANONYMISED. Changes to these fields appear in `master_change_log` with `is_pii` = true and without values (`old_value`, `new_value` null).

### 9.3 `partner_company_relation` (M)

PK: (`tenant_id`, `partner_id`, `company_id`).

| Column | Type | Null | Notes |
|---|---|---|---|
| is_customer, is_supplier | BOOL | N | Role for this company |
| default_payment_terms_id | ID | Y | FK `payment_terms` |
| credit_limit | AMT | Y | Credit limit of the customer in this company, in `credit_limit_currency`. Informational for the core: it is never enforced, apps decide. Compared with exposure by `credit-exposures:query` (11, 8) |
| credit_limit_currency | CODE | Y | Required when `credit_limit` is set |
| default_currency | CODE | Y | |
| payment_block, dunning_block | CODE | Y | Defaults copied to new open items (L2 on the item) |
| status | CODE | N | ACTIVE or BLOCKED. BLOCKED rejects new postings with this partner in this company (`MASTER.PARTNER_INACTIVE`) |

### 9.4 `partner_tax_registration` (M)

PK: (`tenant_id`, `partner_id`, `country_code`, `valid_from`).

| Column | Type | Null | Notes |
|---|---|---|---|
| vat_status | CODE | N | REGISTERED or NOT_REGISTERED in that country. Input to tax determination |
| vat_id | TEXT(30) | Y | Not personal data for organisations. Treated as PII for `partner_kind` = PERSON (Q3) |
| valid_to | DATE | Y | |

VAT ID validation (e.g. against a national service) is an app concern.

### 9.5 `partner_bank_account` (M, anonymisable) and `company_bank_account` (M)

The resource `company-bank-accounts` is built (13.2cu). `partner_bank_account`: PK (`tenant_id`, `partner_id`, `bank_account_id`). `iban`, `bic`, `account_holder`, `currency_code`, `active`. Personal data, anonymised with the partner. Referenced by `journal_line_open_item.bank_account_id` (L2).

`company_bank_account`: PK (`tenant_id`, `company_id`, `bank_account_id`). Columns:

| Column | Type | Null | Notes |
|---|---|---|---|
| account_scheme | CODE | N | Default `IBAN`. `IBAN` is defined by the core. Other values are defined by packages (for example `DK_FIK` for a creditor number of the Danish joint payment slip, `DK_GIRO` for a giro account) and listed in the app content of the package. The core stores the value and does not read the catalogue (ADR-223) |
| iban | TEXT | Y | Nullable since ADR-223. Required when `account_scheme` is `IBAN`, forbidden otherwise |
| account_identifier | TEXT(50) | Y | The identifier of an account that has no IBAN, for example an 8 digit creditor number. Required when `account_scheme` is not `IBAN`, forbidden otherwise. The core checks only that it is present, up to 50 characters, and unique (below). The format and any check digit belong to the package and the app |
| (unchanged) | | | `bic`, `currency_code`, `gl_account_id` (the bank GL account, a creditor number row names the GL account of the real bank account behind it), `payment_means_code` (default code for credit transfer, a row of another scheme carries the code of its means, for example 93 for a FIK creditor number), `use_on_invoices` (12, 9.2) and `active` keep their definitions |

Rules (ADR-223): the combination of `account_scheme` and `iban` or `account_identifier` is unique per company. A company has one row per IBAN, creditor number or giro account, so the same real account can appear in two rows with the same `gl_account_id`. A violation of the required and forbidden rules above is `CONFIG.BANK_ACCOUNT_IDENTIFIER_INVALID`. Bank statement lookup by IBAN (22, 5.1) finds IBAN rows only. Organisation data. The link supports bank statement matching in apps.

### 9.6 `payment_terms` (M)

PK: (`tenant_id`, `payment_terms_id`). Unique code.

| Column | Type | Null | Notes |
|---|---|---|---|
| code, description | CODE, TEXT(100) | N | |
| baseline_rule | CODE | N | DOCUMENT_DATE, POSTING_DATE, END_OF_MONTH |
| net_days | SMALLINT | N | |
| discount_days | SMALLINT | Y | |
| discount_pct | RATE | Y | |
| active | BOOL | N | |

Terms are informational for the core: due dates are supplied by the caller (06, 5.2). Changing terms never affects posted items. Apps use terms to propose due dates.

## 10. Audit and packages

### 10.1 `master_change_log` (E)

Generic and append-only. Covers all M tables (not V tables, whose rows are the history).
PK: (`tenant_id`, `change_id`). Indexes (`tenant_id`, `entity_type`, `entity_id`, `changed_at`) and (`tenant_id`, `correlation_id`) (the latter for audit events by correlation id, 09, 6). The audit stream behind `audit-events:query` is the outbox (15, 7, K3): every change here has an outbox event with `is_audit` = true that refers to the log row, and this table stays the field-level evidence (K2 not adopted).

| Column | Type | Null | Notes |
|---|---|---|---|
| tenant_id, change_id | ID | N | |
| change_set_id | ID | N | Groups all fields of one command |
| entity_type | CODE | N | Table name. Includes `EXTENSION_VALUE` and `EXTENSION_DEFINITION` (15, 3.5, 3.6) |
| entity_id | TEXT(100) | N | Canonical text of the key |
| action | CODE | N | CREATE, UPDATE, DEACTIVATE, REACTIVATE, ANONYMISE (retention job, 12, 4.3), CLEAR (extension values cleared at anonymisation, E3, E4, 15) |
| app_id | ID | Y | The app that made the change (extension entries, 15). Null for other changes (E3) |
| field_name | CODE | Y | Null for CREATE (the whole row is the new state) and DEACTIVATE |
| is_pii | BOOL | N | True for personal-data fields |
| old_value, new_value | TEXT(500) | Y | Always null when `is_pii` |
| reason_code | CODE | Y | |
| changed_by | TEXT(100) | N | |
| changed_at | TS | N | |
| correlation_id | TEXT(100) | N | |
| command_log_id | ID | N | |

No UPDATE or DELETE grants. The log is not part of a hash chain (it is operational audit, not ledger evidence). Anonymisation does not touch it, because it never held the values.

### 10.2 `applied_config_package` (E)

PK: (`tenant_id`, `applied_id`). Columns: `company_id` (null for tenant-level content), `package_code`, `package_version`, `applied_at`, `applied_by`, `command_log_id`, `content_digest` (SHA-256 over the core, policy and app files in fixed order, 18, 4.1; 18, 7.1 calls the same value `manifest_digest`), `summary` (counts per table). Insert only.

Added by ADR-196, ADR-197 and ADR-217 (18, 7.1, 20, 11):

| Column | Type | Null | Notes |
|---|---|---|---|
| country_code | CODE | Y | For kind COUNTRY |
| kind | CODE | N | STANDARD, REGIME or COUNTRY |
| state | CODE | N | The state of the package at apply: DRAFT, REVIEWED, RELEASED or DEPRECATED (18, 6) |
| inputs_digest | BINARY(32) | N | SHA-256 over the canonical inputs. The values themselves are not stored as package content (18, 4.3) |
| requires_snapshot | JSON | N | The package codes and versions applied first, as one list |
| verification_summary | JSON | N | Counts per verification status over the items of the package |
| app_content_digests | JSON | N | The digest list of the app artefacts (18, 4.5). The core stores the digests and never reads the artefacts |
| archive_digest | BINARY(32) | N | SHA-256 of the uploaded archive (20, 11) |
| signing_manifest_digest | BINARY(32) | N | SHA-256 of the signing manifest the signature covers |
| signer_key_id | TEXT(100) | N | The id of the public key whose signature verified (20, 11). With the trust set of the tenant purpose it shows which key admitted the package |

### 10.3 `applied_config_package_item` (E)

ADR-196, 18, 7.1. PK: (`tenant_id`, `applied_id`, `item_no`). Insert only. It lets a later package version know which objects it may extend and gives the audit trail from an object to the verification record of its source item.

| Column | Type | Null | Notes |
|---|---|---|---|
| item_id | TEXT(100) | N | The stable id of the package item, the key of its verification record (18, 4.2) |
| entity_type | CODE | N | The resource of the object, for example GL_ACCOUNT, TAX_CODE |
| entity_id | TEXT(100) | N | Canonical text of the key of the object |
| action | CODE | N | `CREATED`, `VERSIONED`, `SKIPPED_EXISTS`, `SKIPPED_MODIFIED` |
| valid_from | DATE | Y | For versioned objects |

Index (`tenant_id`, `entity_type`, `entity_id`): which package item an object came from.

## 11. Contract for configuration and master data

The envelope, idempotency, error object and VALIDATE mode of 06 apply unchanged. Config and master commands are synchronous, atomic and idempotent, written in P7 together with their audit rows, and recorded in `command_log`.

### 11.1 Generic operations

| Operation | For pattern | Payload | Notes |
|---|---|---|---|
| `{resource}:create` | M, V | Fields of the row, optional `legacy_ref` | V: first version. Duplicate code: `CONFIG.DUPLICATE_CODE` |
| `{resource}:update` | M | Key, `expected_version`, changed fields, optional `legacy_ref` | Conflict: `CONFIG.ROW_VERSION_MISMATCH` with the current version. IAP fields: `CONFIG.IMMUTABLE_AFTER_POSTING` |
| `{resource}:create-version` | V | Key, new validity (`valid_from` or `effective_from`), changed fields | Guards of 2.3 |
| `{resource}:deactivate`, `{resource}:reactivate` | M | Key, `expected_version`, `reason_code` | Referenced mandatory roles block deactivation |
| `{resource}:get`, `:list` | all | Key or filters. `as_of` date or time for V tables | Read contract details in the read-API domain |

Resource names follow the tables (`gl-accounts`, `tax-codes`, `business-partners`, and so on). The organisation resources are `company-groups` (create, update, deactivate, reactivate; the group currency is fixed once the group has members and the cost scope once a member has stock documents, IAP), `companies` (`companies:create` makes the company in DRAFT with its ledger L1, the calendar of the first month, an optional first group membership and the first company setting row; `companies:update` changes the descriptive data only: legal name, registration and electronic address; activation stays a separate step, F-IMPL-30) and `group-memberships` (`group-memberships:assign` moves a company to a group from a date: the membership in force ends that day and a new one starts, ADR-014; list is read only). `business_partner_pii`, relation and registration rows are updated through their parent resource, in one atomic command with one `change_set_id`.

**`legacy_ref` and `upsert` (13, 3.5).** A create or update request may carry `legacy_ref` (`source_system`, `legacy_id`). The command then writes the `legacy_id_map` row in the same transaction. With `upsert` = true the map decides: an unknown legacy id creates, a known one updates the changed fields and requires `expected_version` (single create and update, see the rule below), identical content is a no-op reported as `unchanged`. Without `upsert`, a request whose legacy id already exists follows 13, 3.5 (update under the `expected_version` rules). **Rule (Q14, decided, 14 section 11):** on single `create` and `update`, `upsert` = true on a row that already exists, found by `legacy_ref` or by key, requires `expected_version` and rejects with `CONFIG.ROW_VERSION_MISMATCH` on a mismatch. Without a legacy match, `upsert` inserts and `expected_version` is not allowed. `upsert` without `legacy_ref` is rejected (`SCHEMA.REQUIRED_FIELD_MISSING`). Only the batch variant of 11.5 is exempt from `expected_version`, because the batch is the authority. The batch variant of 11.5 is the same call in a wrapper. Not every resource has a legacy mapping: the map covers the entity types of 13, 3.5.

**Write permissions (D10, ADR-154, Q12).** Create, update, create-version, deactivate, reactivate and the batch variants need exactly one permission by resource. The assignment below is the decided map (14 section 10, Q12), including `exchange_rate` and `payment_terms` under `write.config`:

| Permission | Resources |
|---|---|
| `write.config` | `tenant_setting`, `company_group`, `company` (not activation), `company_setting_version`, `company_consolidation_setting_version`, `company_policy_setting`, `group_membership`, `gl_account`, `account_dimension_rule`, `account_role_assignment`, `group_chart_account`, `account_group_mapping`, `tenant_currency`, `exchange_rate`, `tax_class`, `tax_return_box`, `tax_code` and versions, `tax_determination_rule` and alternatives, `company_vat_registration`, `account_determination`, `company_order_setting_version`, `external_code_mapping`, `business_calendar` and versions and exceptions, `company_calendar_assignment`, `payment_terms`, `vat_deduction_key`, `vat_deduction_rate` |
| `write.master` | `dimension_type`, `dimension_value`, `business_partner` with PII, relations, tax registrations and bank accounts, `company_bank_account`, `item_group`, `item` and unit conversions, `item_company`, `warehouse`, `warehouse_location`, `item_warehouse`, `item_tracking`, `item_partner` |
| `config.apply` | `config-packages:apply` (11.4). The package may touch any resource, the single permission replaces the per-resource ones for that command |
| `company.activate` | `companies:activate` (11.3) |
| `history.open` | `fiscal-years:open-history` (13, 4.2) |
| (reverse commands, 06) | `sales-credit-notes:reverse`, `purchase-credit-notes:reverse`, `sales-returns:reverse`, `purchase-returns:reverse`, `gr-ir:write-off`, `gr-ir:reverse-write-off`, `landed-costs:reverse`, `vat-returns:reverse-settlement` are transaction commands. They need the permission of the original command (06, 8.2; `vat.settle` for `vat-returns:reverse-settlement`), not `write.config` or `write.master` |
| `period.admin` (F3) | `fiscal_calendar`, `posting_window`, `number_series`, `number_series_assignment` (04): `fiscal-calendars:*`, `posting-windows:create`, `number-series:create` and `:update`, `number-series-assignments:create` (06, 7.3). They are **not** under `write.config` |
| `apps.manage` | `app_registration`, `app_namespace`, `app_event_subscription` (15): `apps:register`, `:update`, `:deactivate`, `app-namespaces:create`, `app-subscriptions:set` (06, 7.4) |
| (other specs) | `retention_rule` (`retention.manage`, 12) |

Reads use `read.config` (09). The permission table is fixed (06, 8). A resource not listed above is added to this map by the spec that introduces it.

### 11.2 Error codes (area `CONFIG`)

`DUPLICATE_CODE`, `ROW_VERSION_MISMATCH`, `IMMUTABLE_AFTER_POSTING`, `REFERENCED`, `VALID_FROM_NOT_LATER`, `VALID_FROM_IN_CLOSED_PERIOD`, `OVERLAPPING_RULE`, `ROLE_NOT_ASSIGNED`, `ROLE_ACCOUNT_RULE_VIOLATED` (an account that does not satisfy the role table of 6.3, including the required open-item mode), `REVALUE_FLAG_ON_RETAINED_EARNINGS` (new, 17, section 5: `revalue_flag` on the account of the role `RETAINED_EARNINGS`, either by setting the flag or by assigning the role, 6.1), `INVALID_REFERENCE`, `CURRENCY_NOT_ENABLED`, `DIMENSION_COMPANY_MISMATCH`, `HIERARCHY_CYCLE`, `COMPANY_NOT_READY`, `COST_SCOPE_CONFLICT` (a `group_membership` change or `inventory_cost_scope` change that would give a company with stock documents a different cost scope, 10, Q10), `DEDUCTION_ON_NON_INPUT_CODE` (a tax code version that is not of type INPUT with a `deductible_pct` other than 100, a `deduction_key` or a `deduction_cap`, 8.3), `DEDUCTION_KEY_UNKNOWN` (a code version names a key that does not exist for its registration, 8.3), `DEDUCTION_KEY_REFERENCED` (a change of `kind` of a key whose rates were used, 8.6).
Added by ADR-224 and ADR-227 (spec 23): `NOT_A_GROUP_MEMBER`, `OWNERSHIP_INVALID`, `OWNERSHIP_CYCLE`, `TRANSLATION_METHOD_INVALID` (5.6a) and `GROUP_ACCOUNT_OTHER_GROUP` (6.4).

### 11.3 Company readiness and activation

`companies:check-readiness` (read-only) and `companies:activate` verify that a company can post:

| Check | Source |
|---|---|
| Local, reporting and group currency enabled in `tenant_currency` | 7.1 |
| Fiscal calendar assigned, at least one fiscal year open (04) | 04 |
| Current `company_setting_version` exists | 5.5 |
| Number series assigned for each document type in use (04), including the order management document types when orders are used (11, 3.2). **"In use" (F-IMPL-12, 2026-10-26):** a type is in use when the core itself needs it or an enabled feature does. The core needs `JOURNAL` and `REVERSAL` (the mirror of `journal-documents:reverse`, 06, 5.3, F-IMPL-15). The other external types (`AP_INVOICE`, `AP_CREDIT`, `AR_INVOICE`, `AR_CREDIT`, `PAYMENT`) are not required by the check: a posting of such a type without an assignment is rejected at posting with `SERIES.NO_ASSIGNMENT`. The types of a feature (orders, inventory, VAT settlement, year-end, migration) are required when the feature is enabled | 04 |
| An active default `ledger` and a `group_membership` valid today. What the posting command needs and this list did not yet name (F-IMPL-12) | 5.4a, 5.6 |
| A current `company_order_setting_version` exists when orders are used (11, 3.1, 5.7), with `sales_invoice_mode` set | 11 |
| Roles: `ROUNDING` and the two `FX_UNREALISED` roles: a default row, or a row for each of the local, group and reporting currency of the company ("each currency in use" means these three, because the core cannot know which transaction currencies will be used, F-IMPL-16g). `TAX_ROUNDING`, `FX_REALISED`, `FX_UNREALISED_GAIN` and `_LOSS`, `RETAINED_EARNINGS`; IC roles per counterpart if intercompany is used; `VAT_SETTLEMENT` per VAT registration if VAT is used | 6.3 |
| Account rules of role accounts satisfied, including the required open-item mode of the role table, and every role account usable (active, not posting-blocked, valid today, 6.3 item 5) | 6.3 |
| Account determination: every role needed by the enabled features (inventory, orders, dropship) has at least a catch-all rule (all keys null) | 10, 3.9 |
| At least one active `company_vat_registration` if VAT codes are used | 08, 4.1 |
| Migration roles `MIGRATION_CLEARING` and `HISTORY_RESULT` assigned when a migration batch is open or about to be opened | 13, 4.1 |
| Role `GR_IR_WRITE_OFF` resolvable in account determination (at least a catch-all rule) when `gr-ir:write-off` is used (warning, not error: the command is rejected with `CONFIG.ROLE_NOT_ASSIGNED` if the role is missing when it runs) | 6.3, 11, 7.5 |
| A retention rule in force for the classes `LEDGER` and `LEGAL_SNAPSHOT`, because every document dates its legal snapshot from them (check `RETENTION_RULES`, error, F-IMPL-27). A rule for each other record class of the company stays a warning | 12, 4.1 |
| Tax determination covers every active tax code (warning, not error) | 8.4 |
| A rate valid at the first tax date for every deduction key that an active tax code version names (warning, not error) | 8.6 |
| `einvoice_rule_set` set in the current `company_setting_version` when the company has a seller `electronic_address` (warning, not error) | 5.5, 12, 10 |
| A company whose current `company_consolidation_setting_version` has a method other than `NOT_CONSOLIDATED` is a member of a group today (warning, not error) | 5.6a, 23, 9 |
| A company that is a member of a group with group accounts has at least one `account_group_mapping` row valid today (warning, not error) | 6.4, 23, 9 |
| After a change of group the company has mappings to accounts of its current group (warning, not error) | 6.4, 23, 9 |

The result lists every failed check with the code `CONFIG.COMPANY_NOT_READY`. A company in DRAFT status accepts configuration but no postings. `companies:check-readiness` needs `read.config`, `companies:activate` needs `company.activate` (06, 8). Apps, extensions, calendars and `item_partner` are not checked (3.4).

### 11.4 `config-packages:apply`

Applies a versioned package (JSON document) to a company or the tenant: creates accounts, dimension types and values, tax classes, return boxes, tax codes with versions, determination rules, role assignments, payment terms. Rules:
- Create-only and idempotent per `package_code` and `package_version` for a company. Re-applying the same version changes nothing. A new version creates only objects that do not exist.
- The package is validated as a whole in VALIDATE mode first (all references resolve, role accounts satisfy rules, no overlapping rules).
- One audit record in `applied_config_package`, and `master_change_log` rows (CREATE) for M objects.
- Packages are maintained outside the data model (platform repository). Format, ownership, apply semantics and the verification gate are specified in 18-country-packages (DRAFT v0.2, ADR-193 to ADR-197 ACCEPTED 2026-10-14). Signing, trust sets and the repository are in 20, section 11 (ADR-217). Q10 is closed by them.
- **Payload.** `archive` (the signed package archive, uploaded to the API, never fetched by the core, at most 20 MB, 20, 11), `company_id` (required when the package has company-scope files, null for the tenant-scope part), `inputs` (the values of the input schema of the manifest, 18, 4.3) and `package_ref` (code and version, an assertion: a value that differs from the manifest is `SCHEMA.INVALID_VALUE`). VALIDATE mode checks the whole package without writing (18, 7).
- **Order of checks (P2, 20, 11).** Signature against the trust set of the tenant `purpose` (`PACKAGE.SIGNATURE_INVALID`), file digests against the signing manifest (`PACKAGE.DIGEST_MISMATCH`), the copied manifest fields against `package.json`, `format_version` (`PACKAGE.UNKNOWN_FORMAT_VERSION`), `requires` (`PACKAGE.REQUIRES_NOT_SATISFIED`), the gate: on a PRODUCTION tenant the state must be RELEASED (`PACKAGE.NOT_RELEASED`, 18, 6), inputs (`PACKAGE.INPUT_INVALID`), policy keys and values against the closed catalogue (`PACKAGE.UNKNOWN_POLICY_KEY`, `PACKAGE.POLICY_VALUE_NOT_AVAILABLE`), references (`PACKAGE.REFERENCE_UNRESOLVED`). The engine does not judge legal content, it checks that the verification record exists and is complete.
- **Items and user changes.** Every object the apply creates, versions or skips is one row of `applied_config_package_item` (10.3). An existing object is `SKIPPED_EXISTS`, an object a user changed since the package created it is `SKIPPED_MODIFIED`: the package never overwrites (18, 7). Policy selections go to `company_policy_setting` with `applied_id`. The apply is one transaction and writes the event `package.applied` (15, 6).
- **Reads.** `config-packages:diff` (read-only, permission `read.config`): payload `archive`, optional `company_ids[]` (default: every company that applied the package code) and optional `inputs`. It runs the checks above and returns, per company, the action each item would take (create, version, skip existing, skip modified), without writing. Without `inputs` the items that depend on inputs are listed as `INPUT_DEPENDENT`. `config-packages:list-applied` and `config-packages:get` are the generic `list` and `get` of the resources `applied-config-package` and `applied-config-package-item` (09, 3), permission `read.config`.
- Permission `config.apply` (06, 8) for the apply. Country packages may also create business-calendar exceptions (public holidays, 16, 3.2).

### 11.4a `companies:copy-setup` (F-IMPL-163)

PROPOSED, written down so that spec and code agree. The basic set-up of a source company is copied to a target company in the same tenant and country. The target must be in DRAFT. Permission `company.copy_setup`. Payload: `source_company_id`, `target_company_id`, `first_fiscal_year_start` (the date the set-up takes effect from), `dry_run` (reads and reports, writes nothing) and, when the source has a VAT registration, `vat_id` of the target (optional `filing_frequency`, `ec_list_frequency`, `correction_method`, which default to the source's). **Copied** (each object through the command of its resource, so the target gets the checks of a hand-made one): the active chart of accounts, number series and their assignments (without a ledger), the company setting, retention rules (the current version of each class and country), the order setting, account determination rules in force, account roles (the intercompany roles are not copied), and the VAT content: the registration, deduction keys, the tax codes of the registration with their current version and box mappings, determination rules in force with their alternatives, and the roles of the registration. Account ids are translated by account number. **Create-only:** an object that the target has is never changed (`SKIPPED_EXISTS`); the one exception is the company setting, whose current row on a DRAFT company is set when it starts at or after `first_fiscal_year_start` (no document was posted under it), otherwise a version from that day is added. **Not copied** (reported as `NOT_COPIED`): deduction key rates (a fact of the target), dimension values and account dimension rules, bank accounts, partner tax registrations, consolidation settings and posting windows. **Resumable, not atomic:** every step has its own idempotency key made from the request key, so the same request again replays what is done and continues; a step that the handler rejects stops the copy and its errors are returned with the item in `params.copy_item`. **The record:** `core.company_setup_copy` (migration 0085, insert-only, unique per request key) names the source, the target, the date and the counts. The result lists every item with its action (`CREATED`, `WOULD_CREATE` in a dry run, `SKIPPED_EXISTS`, `NOT_COPIED`). The company must still get a fiscal year (`fiscal-years:open`) and be activated.

### 11.5 Batch variants for master data (13, Q12 decided)

For the resources `gl-accounts`, `business-partners` (with PII, company relations, bank accounts and tax registrations as one object), `items` (with unit conversions and company and warehouse settings), `dimension-values`, `tax-codes` (with versions), `warehouses`, `payment-terms`, `exchange-rates`: `{resource}:upsert-batch`.

| Aspect | Rule |
|---|---|
| Payload | `items[]` (at most `tenant_setting.master_batch_max_items`, default 500), each with `item_ref` (unique in the call), its own `idempotency_key`, `legacy_ref` (required for `upsert`), and the object in the shape of `{resource}:create` |
| Semantics | A wrapper of independent atomic commands (as `post-batch`, ADR-062): items are processed sequentially in array order, each in its own transaction with its own pipeline and `master_change_log` rows, no batch transaction |
| Upsert | By `legacy_ref` through `legacy_id_map` (13, 3.5): unknown creates, known updates changed fields (no `expected_version` needed, the batch is the authority), identical content is a no-op with `unchanged`. The same `legacy_ref` and `upsert` fields exist on the single-record create and update, where `expected_version` applies to an existing row (decided rule, 11.1, Q14). `upsert` without `legacy_ref` is rejected |
| Response | `summary` and per-item status (`CREATED`, `UPDATED`, `UNCHANGED`, `REJECTED`, `FAILED`, `NOT_PROCESSED`) with errors as in 06 |
| Dependencies | An item may refer to objects created earlier in the same call or in earlier calls (by `legacy_ref`). The ETL orders the loads |
| Immutable fields | IAP fields (`IMMUTABLE_AFTER_POSTING`) reject on update as usual |
| Permission | The permission of the resource (11.1): `write.config` or `write.master`. VALIDATE mode supported |

## 12. What the transaction specs need from this layer

| Needed by | Needs | Table |
|---|---|---|
| 02 `journal_line.account_id`, rules on post | Account, open-item mode, tax code rule, default tax class, validity, blocked flag | `gl_account` |
| 02 dimension columns and rules | Dimension types, values with validity and company restriction, account rules | `dimension_type`, `dimension_value`, `account_dimension_rule` |
| 02 open item `partner_id`, `payment_terms_id`, `bank_account_id` | Partner, terms, partner bank account | 9.x |
| 02 legal snapshot (ADR-064) | Partner name and address at posting | `business_partner_pii` |
| 02 tax lines, ADR-026 | Tax code versions, rules, alternatives, return boxes | 8.x |
| 02 rates and tolerances (ADR-019) | Rates, fallback days, override tolerance | `exchange_rate`, `tenant_setting`, `company_setting_version` |
| 02 rounding and tax rounding mode | Role accounts, rounding mode | 5.5, 6.3 |
| 03 realised FX | `FX_REALISED` role | 6.3 |
| 04 posting window, series, calendar | Already specified | 04 |
| 05 revaluation | `revalue_flag`, FX gain/loss roles, closing rates | 6.1, 6.3, 7.2 |
| 05 year-end | `RETAINED_EARNINGS` role, account types for P&L | 6.1, 6.3 |
| 03, 05 IC | `IC_RECEIVABLE`, `IC_PAYABLE` per counterpart, partner `ic_company_id` | 6.3, 9.1 |
| 06 contract | Currency scale per currency (`minor_units`) | `ref_currency` |
| 06 permissions | Write permission per resource | 11.1 |
| 08 VAT | Registrations, `VAT_SETTLEMENT` per registration | `company_vat_registration` (08, 4.1), 6.3 |
| 02, 06, 19 partial deduction | Deduction attributes of the code version, keys and key rates | 8.3, 8.6 |
| 02, 06, 08 EU scenarios | `origin_eu` and `destination_eu` rule keys, EU membership by date | 8.4, 4 |
| 10 inventory, 11 orders | Role table with required open-item mode, account determination catch-all check, `item.tax_class_id`, order settings | 6.3, 11.3, 8.5, 5.7 |
| 12 compliance | Retention rules and external code mappings as configuration, personal data inventory | 3.2, 9, 10 |
| 13 migration | Roles, `legacy_id_map`, `legacy_ref` and `upsert`, `tenant.purpose`, batch variants | 6.3, 3.2, 11.1, 11.5 |
| 15 platform | Registrations, namespaces, extension definitions, outbox, settings | 3.3, 5.2 |
| 16 planning data | `item_partner`, business calendars | 3.2, 11.1 |

## 13. Deltas to earlier specs

### 13.1 Deltas applied at v0.1 (with this spec's first draft)

| Spec | Change |
|---|---|
| 02 `journal_line_tax` | New column `tax_class_id` (ID, nullable, L1): the class used in determination (8.5). Included in the line hash |
| 06 `journal-documents:post` | New optional line field `tax_class_id`. New optional `origin_country` and `destination_country` on the document (defaults) and on the line (override) |
| 02 `journal_line_tax` | Also new L1 columns `origin_country`, `destination_country`, `partner_vat_status` (resolved determination inputs) |
| 06 section 2.4 | Add error area `CONFIG` (11.2) |
| 02 and 06 partner reference | `partner_id` references `business_partner`. Blocked or inactive partners reject (`MASTER.PARTNER_INACTIVE`) |
| 05 | Gain/loss, retained earnings and FX roles are rows of `account_role_assignment`. 05 Q7 (one account per company with currency overrides) is exactly the `currency_code` column of the role table |

These deltas are applied in 02 and 06 with this spec.

### 13.2cp Tracked items in deliveries and receipts (F-IMPL-136, 2026-12-02)

PROPOSED, written down so that spec and code agree. It builds on 10, 3.8 and 11, 6.3 and 7.1.

1. **Built.** `tracking` (`tracking_no`, `expiry_date`, `production_date`, `supplier_ref`) on the lines of `sales-deliveries:post` and `purchase-receipts:post`, passed to the derived stock document. A receipt creates the lot or serial in the same transaction, a delivery names an existing one. The tracking id of the movement is stored on the delivery or receipt line (it is in the line hash) and carried onto the reversal lines. The tracking is part of the request fingerprint.
2. **Errors.** `INVENTORY.TRACKING_REQUIRED` for a tracked item without tracking, `SCHEMA.INVALID_VALUE` for tracking on an untracked item, `CONFIG.INVALID_REFERENCE` for an unknown lot on a delivery, all from the stock engine.
3. **Returns (F-IMPL-140).** `sales-returns:post` and `purchase-returns:post` take the lot or serial of the source delivery or receipt line (nothing to supply), store its tracking id on the return line, and the reversal of a return carries it.
4. **Not built.** Tracked lines in dropship and reservations of tracked items from the order flows (`auto_reserve` skips them).

### 13.2cr The set-up reads (F-IMPL-138, 2026-12-02)

PROPOSED, written down so that spec and code agree. It builds on 09, 3.

1. **Built.** `{resource}:list` and, for a table with one id as its key, `{resource}:get` for the set-up tables: `companies`, `ledgers`, `gl-accounts`, `fiscal-calendars`, `fiscal-years`, `fiscal-periods`, `posting-windows`, `number-series`, `number-series-assignments`, `account-role-assignments`, `exchange-rates`, `payment-terms`, `tax-classes`, `tax-codes`, `tax-code-versions`, `tax-return-boxes`, `company-vat-registrations`, `vat-deduction-keys`, `dimension-types` and `dimension-values`. Permission `read.config`. The filters are equal-to on the columns named in `MasterReads.SetupSpecs`. `fiscal-years`, `fiscal-periods` and `tax-return-boxes` have a composite key and no get. A table without an active flag lists all rows.
2. **Not built.** `as_of`, sort and includes, `vat-deduction-rates` and `tenant-currencies`.

### 13.2cq Price differences of FIFO items, lots and warehouse cost keys (F-IMPL-137, 2026-12-02)

PROPOSED, written down so that spec and code agree. It builds on 10, 4.3, 5.6, 6.6 and 11, 7.2.

1. **Built.** Migration 0075 (the posting and clearing roles may write `stock_layer_adjustment`). `purchase-invoices:post` finds the movement of the receipt line it matches and reads its cost key: lot, cost warehouse and, for a FIFO item, the layer of that line. The on-hand part of a difference is the share of the matched quantity that is still on hand: for FIFO the quantity left in the layer of the receipt line, otherwise the quantity of the cost key of that lot or warehouse. The `COST_ADJUST` movement carries `tracking_id` and `cost_warehouse_id` and raises that cost key, and a FIFO layer takes the value through `stock_layer_adjustment`. The rest goes to COGS as before.
2. **Plain key unchanged.** An item at moving average without lot and without cost scope WAREHOUSE follows the first slice exactly.
3. **Credit notes and reversals (F-IMPL-143, no migration).** `purchase-credit-notes:post` (amount credit) finds the cost key of the receipt line as the invoice does and takes the on-hand part (the credited amount times the quantity on hand of the key over the invoiced quantity) out of that key: for FIFO out of the layer (a negative `stock_layer_adjustment`), for a lot out of the lot's cost key, for a cost warehouse out of its key. `purchase-invoices:reverse` copies tracking and cost warehouse to the mirror movements, reads the cost balance of that key and reverses the layer adjustments of the original with the opposite sign. **Not built.** A return credit (`ReturnId`) of a FIFO, lot or warehouse key still stops with `LIMIT.STOCK_COST_ADJUSTMENT_KEY_NOT_BUILT`.

### 13.2cs The dimension defaults of stock journals (F-IMPL-139, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 10, 7 (Q14, ADR-102) and 07, 6.2.

1. **Built.** No migration (the default columns exist since 0035). The derived journal of every stock document, and of landed costs, takes cost center, profit center and business unit per line: the warehouse default if it has one, else the item group default, per dimension. For a transfer the destination applies to the debit line and the source to the credit line. A type that the line's account forbids is left out. A mandatory type with no default is `ACCOUNT_RULE.DIMENSION_REQUIRED`. A default that is not valid is `ACCOUNT_RULE.DIMENSION_VALUE_INVALID` (type, active, validity at the posting date, company restriction), the same checks as for a caller's values.
2. **Not built.** Project and free dimensions are not defaulted (as in the spec). Journals of supplier invoices and of dropship confirmations carry the dimensions of their own request, not these defaults.

### 13.2ct The list invoice-issue-records (F-IMPL-141, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 09, 3 and 12, 11.

1. **Built.** No migration. `invoice-issue-records:list` (`read.ledger`): filters `company_id`, `invoice_kind`, `invoice_id`, `document_id`, `delivery_channel`, `document_sha256` (hexadecimal, case-insensitive), `issued_from` and `issued_to`; order `issued_at`, `issue_id`; signed cursors, default limit 100, maximum 500. Errors `READ.INVALID_FILTER`, `READ.CURSOR_INVALID`, `READ.LIMIT_EXCEEDED`. Implemented in `InvoiceIssueReads`.
2. **Not built.** Nothing of the list itself (the `issue_state` filter and the include `issue_records` of the invoice lists exist since F-IMPL-90).

### 13.2dj Seller address, account holder and rounding of the e-invoice data set (F-IMPL-159, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 12, 10 and 13.2cu. **Migration 0080 (the owner applies it).** Implemented in `EinvoiceReads`.

1. **Built.** `company` gets `address_line_1`, `address_line_2`, `postal_code` and `city` (all optional, set by provisioning like the other company facts); the data set gives them as BG-5 of the seller (BT-35, BT-36, BT-37, BT-38, BT-40). `company_bank_account` gets `account_holder` (a field of `company-bank-accounts:create` and `:update`), given as BT-85 of each account of BG-17.
2. **Rounding.** BT-115 (amount due) is the receivable of the journal document, the sum of the amounts in document currency of the lines with an open item of the customer; BT-112 stays net plus tax and BT-114 is the difference (zero unless the document carries a rounding). The core posts no cash rounding itself.
3. **Unit code.** BT-130 is the unit code of the line. The units of the core are the UN/ECE Recommendation 20 codes (`platform.ref_unit`), so no mapping is needed; this closes the open point of 13.2cu.
4. **Not built, and why.** `partner_bank_account` (07, 9.5): nothing in the core reads it, the payment files and bank matching are apps, and it needs its own anonymisation, subject export and read logging, which are not specified. **The term list of the rule set** (13.2cu item 2) is not changed: it must be checked against the standard, which was not available here, and a released rule set is never edited (12, 10).
### 13.2di Split of a covered receipt line in the base unit (F-IMPL-158, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 11, 7.1 and 10, 5.6.1. No migration. Implemented in `FulfilmentCommands` (`PostCoreAsync`, the split of a covered line).

1. **Built.** A receipt line that an earlier invoice covers in part is split in two movement lines (the covered units at the invoice value, the rest at the order price). When the covered quantity is not a whole number of the unit of the receipt line (10 pieces on a line of 2 pallets of 24), the two movement lines are in the base unit of the item, in base quantities. The receipt line keeps its own quantity and unit; only the movements of the stock document are in the base unit. `LIMIT.RECEIPT_SPLIT_UNIT_NOT_BUILT` stays for a quantity that exceeds the quantity scale of the base unit.
### 13.2dh Supplier invoice after the return of a receipt line (F-IMPL-157, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 11, 7.2 (quantity D1) and on 13.2br and 13.2bq. No migration. Implemented in `PurchaseInvoiceCommands` (`ReadReceiptLinesAsync`, `ComputeSharesAsync`). `LIMIT.INVOICE_AFTER_RETURN_NOT_BUILT` is removed from the catalog.

1. **Built.** A THREE_WAY (and the received part of a TWO_WAY) stock line may be invoiced after a posted, not reversed purchase return of its receipt lines. The limit of the line is received less returned (`OpenToInvoice`), and the allocation to receipt lines takes at most received less returned less invoiced of each receipt line, so a returned quantity is never matched. The share of the GR/IR credit item that an invoice clears is proportional to the base quantity of the receipt line as before; the invoice that completes what is left of a returned line takes the item less the returned share, so the returned part (the value at which the return took the goods out) stays on the item.
2. **Open items.** The return debits GR/IR at the receipt value, in a stock document of its own. The returned part of the receipt credit item and the debit item of the return therefore stay open and net to zero in the GR/IR account. They are cleared by `purchase-credit-notes:post` of kind RETURN (13.2bq, when the supplier credits the return) or by `gr-ir:write-off` (their residual is part of the order line, 13.2br). No clearing between the two is made by the invoice.
3. **Not built.** A clearing of the returned part of the item against the debit item of the return in the invoice transaction.
### 13.2dg Auto-reservation for tracked items, added lines, growing quantities and reversed deliveries (F-IMPL-155 and F-IMPL-156, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 11, 3.1, 4.4, 10, 4.5 and on 13.2bm. No migration. Implemented in `OrderCommands.Reservations` (`ReserveLineAsync`).

1. **Built.** With the company setting `auto_reserve` on, (a) a tracked item (LOT or SERIAL) is reserved like any stocked item, at the warehouse with no lot named, so that a delivery of any lot consumes the reservation (the check of 10, 4.5 allows a reservation without lot); (b) a line added by `sales-orders:add-line` (and `ic-orders:add-line` on the sales side) is reserved best effort, the result carries `reservations`; (c) when the quantity of a line grows (`sales-orders:change`), the reservation of the line is topped up with what is available (an `INCREASE` event on the existing reservation, else a new one), best effort up to the open quantity.
2. **A reversed delivery** (`sales-deliveries:reverse`, also the seller side of `ic-deliveries:reverse`) puts the goods back on hand, and each open stocked line of its sales order is reserved again, best effort up to the open quantity, when the setting is on (the reservation the delivery consumed is gone). It runs in the transaction of the reversal under the item lock that the stock document took, and needs no new right.
3. **Not built.** The reservation of a specific lot or serial by the order flows (the caller can still reserve a lot with `reservations:create`).

### 13.2df Return dispositions QUARANTINE and BLOCKED (F-IMPL-154, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 11, 5.4, 10, 3.6 and on 13.2y. No migration (the columns `disposition` and `stock_status` of 0041 allow the values). Implemented in `ReturnCommands`.

1. **Built.** A line of `sales-returns:post` takes the disposition `QUARANTINE` or `BLOCKED` besides `AVAILABLE`: the goods come back at the original issue cost as in any return (the cost of goods sold is reversed, inventory is debited), but the `RETURN_IN` movement, the return line (`stock_status`) and the line hash carry that stock status, so the stock is on hand but neither available nor deliverable (10, 3.6). `location_id` as before. `sales-returns:reverse` mirrors the status.
2. **Not built.** `SCRAP` (no stock re-entry; the journal treatment of scrapped goods is not specified), a disposition on a purchase return (the goods leave stock, there is no status to choose), and on dropship returns: all `LIMIT.RETURN_DISPOSITION_NOT_BUILT`. Any other value is refused with the same code.

### 13.2de Reads of intercompany document pairs (F-IMPL-153, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 11, 8, 6.7 and on 13.2cv, 13.2cw, 13.2da. No migration. Implemented in `DocumentReads`.

1. **Built.** `sales-deliveries:list`, `purchase-receipts:list`, `sales-invoices:list` and `purchase-invoices:list` take the filter `ic_transaction_id` (the id of the order pair, 6.7): the documents of the company that belong to that pair (a delivery or receipt through `ic_delivery_link`, a reversal included; an invoice through its own `ic_transaction_id`). The filter is part of the signed cursor. The lists of returns reject it (`READ.INVALID_FILTER`).
2. **Counterpart.** The `:get` of the same four resources takes the include `ic_pair`: for a delivery or receipt the row of `ic_delivery_link` with `counterpart_company_id` and `counterpart_document_id` (the receipt of the buyer or the delivery of the seller); for an invoice the same two fields of the invoice posted with it (the side keys `#1` and `#2` of 6.7), `ic_transaction_id` included. A document that is not part of a pair gives `ic_pair` null. The include is not offered for returns (`READ.INVALID_FILTER`).
3. **Not built.** A list of the invoice pairs as pairs (one row per pair); the buyer's tax derived from the seller's per line.

### 13.2dd Add line and dates for an intercompany order pair (F-IMPL-152, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 11, 4.4, 6.7 and on 13.2cy, 13.2cz. No migration. **11, 6.7 gets two commands that it did not list**, `ic-orders:add-line` and `ic-orders:change-line-dates` (permission `ic.order`), because the guard of 13.2cy (`ORDER.IC_PAIR_CHANGE_REQUIRED`) leaves no other way to add a line to a pair or to change its dates.

1. **Built.** `ic-orders:add-line`: `ic_transaction_id`, `sales_expected_version`, `purchase_expected_version`, `line` in the shape of a line of `ic-orders:create` (`buyer_warehouse_id` is the buyer's warehouse). The line is added to both orders on the paths of `sales-orders:add-line` and `purchase-orders:add-line` and gets the same line number on both sides. `ic-orders:change-line-dates`: the same versions and `lines` of `line_no` with `requested_date` and `confirmed_date`, applied to both orders on the path of `:change-line-dates`; `confirmed_date` also needs the promise permission (`AUTH.PERMISSION_MISSING`).
2. **Header date.** `ic-orders:change` accepts the header field `delivery_date` besides `header_text`: it is `requested_delivery_date` of the sales order and `expected_receipt_date` of the purchase order.
3. **As the other IC commands.** Each side with its own expected version, in company order, one transaction, one `command_log` row, the side keys `key#1` and `key#2`, a rejected side rejects the pair with the path prefix `sales_order` or `purchase_order`. The result is the pair of orders.
4. **Not built.** A filter on the pair in the lists of deliveries and invoices, reads of invoice pairs, the buyer's tax derived from the seller's per line.

### 13.2dc Tax between the companies of an intercompany invoice (F-IMPL-151, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 11, 6.7, 8.4 and on 13.2cv, 13.2db. No migration. It replaces `LIMIT.IC_INVOICE_TAX_NOT_BUILT` (13.2cu item 5), which is removed.

1. **Built.** `ic-invoices:create`: each line takes the optional fields `buyer_tax_code_id` and `buyer_tax_amount`, stated together (else `SCHEMA.INVALID_VALUE`; the amount is 0 or more). The seller's AR invoice is taxed by the tax planner as any sales invoice (the order line's tax class and geography). The buyer's AP invoice takes the stated code and amount as the input tax of the line, and its declared gross is the net plus tax of the lines; the buyer's own tax check (08, 5.2: `TAX.AMOUNT_OUT_OF_TOLERANCE`, `TAX.CODE_DIFFERS_FROM_DETERMINED`) applies and rejects the pair with the path `purchase_invoice/...`.
2. **Equal tax.** After both sides the tax of the two invoices must be the same amount, otherwise the pair is rejected with `ORDER.IC_INVOICE_TAX_MISMATCH` (`tax_sales`, `tax_purchase`) and nothing is kept. The buyer's lines without a tax code carry no tax, so a taxed seller invoice over untaxed buyer lines is a mismatch.
3. **Reversal.** `ic-invoices:reverse` reverses both invoices with their tax lines (tested).
4. **Not built.** The buyer's tax is not derived from the seller's per line: the caller states it. Add line and changed dates for a pair, a filter on the pair in the lists of deliveries and invoices.

### 13.2db Foreign currency in intercompany documents (F-IMPL-150, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 11, 6.7, 7.2 and on 13.2bb, 13.2cv, 13.2cw. No migration.

1. **Checked and built.** An order pair in a foreign currency (one order currency for both sides, 6.7) is delivered, received, invoiced and reversed on the paths that already carry foreign currency: each company converts at its own rates (ADR-016), the buyer's receipt is valued at the order price at the rate of the receipt date, and the GR/IR clearing of the invoice posts the exchange difference (03) when the rates of the two dates differ. Tests: a service pair in USD invoiced and reversed (both receivables and payables 4200 at the rate 7.0, the reconciliation has no difference), and a goods pair in USD delivered, invoiced and both reversed.
2. **Fix.** `ic-invoices:create` did not catch the rejection that the matching of the buyer's invoice raises under its locks (here `SERIES.NO_ASSIGNMENT`: the buyer has no series for the document type of the exchange difference); it escaped as an exception. It is now a rejection of the pair with the path `purchase_invoice/...` and nothing is kept.
3. **Not built.** Tax between the companies, add line and changed dates for a pair, a filter on the pair in the lists of deliveries and invoices.

### 13.2da Reads of intercompany order pairs (F-IMPL-149, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 11, 6.7, 8 and on 13.2ba, 13.2cv. No migration, no new command.

1. **Built.** `sales-orders:list` and `purchase-orders:list` take the filter `ic_transaction_id` (11, 8): the order of the pair in each company. The header of `:get` and `:list` shows `ic_transaction_id` as before.
2. **Built.** `sales-orders:get` and `purchase-orders:get` take the include `ic_pair`: the row of `ic_order_link` (the two companies and the two orders) and `deliveries`, the rows of `ic_delivery_link` of the pair (`delivery_id`, `receipt_id`, and for a reversal `reversal_of_ic_delivery_id`), oldest first. An order with no `ic_transaction_id` has no `ic_pair`.
3. **Not built.** A filter on the pair in the lists of deliveries, receipts and invoices, the reads of the invoice pairs (their link is the key of 13.2cw), tax between the companies, add line and changed dates for a pair.

### 13.2cz Cancelling and short-closing an intercompany order pair (F-IMPL-148, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 11, 4.4, 6.7 and on 13.2cy. No migration. **11, 6.7 gets two commands that it did not list**, `ic-orders:cancel` and `ic-orders:close-line` (permission `ic.order`), because the guard of 13.2cy leaves no other way to end a line of a pair.

1. **Built.** `ic-orders:cancel`: `ic_transaction_id`, `sales_expected_version`, `purchase_expected_version`, `reason_code`, optional `line_no` (one line, else both orders). `ic-orders:close-line`: the same with a required `line_no`, the short-close of a line that is partly delivered or invoiced. The result is the pair of orders.
2. **Pair.** One transaction, each side on the path of `:cancel` and `:close-line` of the single-company orders (only the undelivered and uninvoiced part is cancelled, `ORDER.LINE_HAS_PROGRESS`; an order with no open line is CLOSED or CANCELLED), the order rows locked in company order. A rejected side rejects the pair, its paths prefixed `sales_order` or `purchase_order`. One log row, side keys `#1` and `#2`.
3. **Changes to the single-company code.** `OrderCommands.EndLinesCoreAsync` runs the end in the transaction of the caller (`owned: false`); `ValidateEnd` is the shape check.
4. **Not built.** Add line and changed dates for a pair, the reads of the link rows, tax between the companies.

### 13.2cy Changing an intercompany order pair (F-IMPL-147, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 11, 4.4, 6.7 and on 13.2ba. No migration.

1. **Built.** `ic-orders:change` (`ic.order`): `ic_transaction_id`, `sales_expected_version`, `purchase_expected_version`, optional `fields` (only `header_text`, applied to both orders) and `lines[]` with `line_no` and `fields`. A line change names the fields of 6.1 that both lines have (`quantity`, `unit_price`, `discount_pct`, `description`, `line_text`, `origin_country`, `destination_country`, the tolerances) and is applied to both lines; `warehouse_id` is the seller's and `buyer_warehouse_id` the buyer's. The result is the pair of orders as of `ic-orders:create`.
2. **Pair.** One transaction; each order is changed on the path of `sales-orders:change` and `purchase-orders:change` (the rules of 4.4: quantity not below progress, price locked once invoiced, warehouse locked once fulfilled), the order rows locked in company order, each side with its own expected version (`CONFIG.ROW_VERSION_MISMATCH`). A rejected side rejects the pair and its paths are prefixed `sales_order` or `purchase_order`. One log row; the side keys are the key with `#1` and `#2`.
3. **Guard.** Every change command of the single-company orders (`:change`, `:add-line`, `:close-line`, `:cancel`, `:change-line-dates`) rejects an order that has an `ic_transaction_id` with `ORDER.IC_PAIR_CHANGE_REQUIRED` (11, 6.7: a change of one order of the pair alone).
4. **Changes to the single-company code.** `OrderCommands.ChangeCoreAsync` runs the change in the transaction of the caller (`owned: false`); `ValidateChange` is the shape check; `OpenForChangeAsync` has the guard of 3 unless it is called by the pair.
5. **Not built.** Add line and changed dates for a pair (the guard blocks the single commands, there is no pair command; cancel and close line are 13.2cz), the reads of the link rows, tax between the companies.

### 13.2cx Stock lines in intercompany invoices (F-IMPL-146, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 11, 6.7, 7.2 and on 13.2bb, 13.2cv. No migration, no new command.

1. **Built.** `ic-invoices:create` takes lines of goods (`fulfilment_type` STOCK) as it takes service lines: `order_line_no` and `quantity`. The seller's invoice is limited by the delivered quantity (policy DELIVERED) or the ordered quantity (ORDERED), as in 6.4. The buyer's invoice matches the receipts of `ic-deliveries:post` (three-way, first receipt first) at the price of the purchase order line, so the price difference is zero and the GR/IR credit of the receipt is cleared against the GR/IR debit of the invoice at the same value (7.2).
2. **Tests.** A delivery of 5 of 8 pieces invoiced for 5: both gross amounts 500, the GR/IR of the buyer nets to zero and has no open item, one more piece is refused, and the reversal of the pair (13.2cw) opens the GR/IR item again.
3. **Not built.** Naming the delivery of a line (`ic_delivery_id`, the receipts are taken in order), tax between the companies, `ic-orders:change`, the reads of the link rows.

### 13.2cw Reversal of intercompany invoices (F-IMPL-145, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 11, 6.7, 6.4, 7.4 and on 13.2bb. No migration.

1. **Built.** `ic-invoices:reverse` (`ic.invoice`): `ic_transaction_id`, `sales_invoice_id` (the seller's invoice of the pair; an order pair has any number of invoice pairs), `reason_code`, optional `posting_date`. The buyer's invoice is the one that was posted with it: the key of the buyer's invoice is the key of the seller's with `#2` instead of `#1` (no link table). An invoice that is not of the pair, or not posted by `ic-invoices:create`, is `REVERSAL.NOT_FOUND`.
2. **Pair.** One transaction of the clearing role (both receivable and payable have open items that the automatic clearing of the mirror closes). Both sides are reversed on the paths of `sales-invoices:reverse` and `purchase-invoices:reverse` with the side keys of the command (`#1`, `#2`) in company order; the mirror journals carry the id and the marker as their originals. One log row, one commit; a rejected side (closed period, a cleared receivable or payable, a credit note) rejects the pair and its error paths are prefixed `sales_invoice` or `purchase_invoice`. A replay returns the same pair.
3. **Progress.** The invoiced quantity of both order lines is restored by the mirror link rows, so the quantity can be invoiced again.
4. **Change to the single-company commands.** `SalesInvoiceCommands.ReverseInternalAsync` and `PurchaseInvoiceCommands.ReverseInternalAsync` take the transaction of the caller (`shared`): no permission check, no log row, no commit, the fingerprint of the pair. `sales-invoices:reverse` and `purchase-invoices:reverse` call them without it.
5. **Not built.** the reads of the link rows, tax between the companies, add line, close line and cancel for a pair (13.2cy).

### 13.2cv Intercompany deliveries (F-IMPL-144, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 11, 6.7, 5.1, 5.2 and on 13.2bb. **Migration 0079** (the owner applies it).

1. **Built.** `ic-deliveries:post` (`ic.deliver`): `ic_transaction_id` (the pair of `ic-orders:create`), `delivery_date`, optional `seller_warehouse_id`, `buyer_warehouse_id`, `source_document_ref`, `lines[]` with `line_ref`, `order_line_no` (the same line number in both orders), `quantity`, `unit_code`, optional warehouse and location per side and `tracking` (the lot or serial is the same on both sides). The sales delivery of the seller and the purchase receipt of the buyer are posted in one transaction on the paths of `sales-deliveries:post` and `purchase-receipts:post`, so every rule of those commands applies to each side (stock cover, tolerance, tracking, periods).
2. **Values.** The seller's stock leaves at its own cost (COGS against INVENTORY). The buyer's receipt is valued at the price of its purchase order line against GR/IR. The journals of both sides carry no intercompany marker (11, 6.7): the marker belongs to the invoices.
3. **Pair.** Side keys are the key of the command with `#1` (sales) and `#2` (purchase); the sides are posted in company order. One log row, one commit; a rejected side rejects the pair and the path of its errors is prefixed `sales_delivery` or `purchase_receipt`. A replay returns the same pair; the same key with another request is `IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST`.
4. **Link (migration 0079).** `ic_delivery_link` (`ic_delivery_id`, `ic_transaction_id`, `sales_company_id`, `delivery_id`, `purchase_company_id`, `receipt_id`, `reversal_of_ic_delivery_id`, audit columns). Append only.
5. **Reversal.** `ic-deliveries:reverse` (`ic.deliver`): `ic_delivery_id`, `reason_code`, optional `posting_date`. Both sides are reversed with the same reason on the paths of `sales-deliveries:reverse` and `purchase-receipts:reverse`; the reversal is a link row of its own with `reversal_of_ic_delivery_id`. Codes: `REVERSAL.NOT_FOUND`, `REVERSAL.ALREADY_REVERSED`, `REVERSAL.TYPE_NOT_REVERSIBLE` (a reversal), `REVERSAL.REASON_REQUIRED`, `REVERSAL.REASON_NOT_ALLOWED`.
6. **Changes to the single-company commands.** `FulfilmentCommands.PostSideAsync` and `ReverseSideAsync` run one side in a transaction of the caller (`owned: false`, no log row, no commit); `PostReceiptAsync`, `PostDeliveryAsync` and the reversals call them with `owned: true`.
7. **Not built.** `ic-orders:change`, the reads of the link rows, tax between the companies.

### 13.2cu The e-invoice data set (F-IMPL-142, 2026-12-03)

PROPOSED, written down so that spec and code agree. It builds on 12, 10 and 22.

1. **Built (data set).** `einvoice-datasets:get` (`read.orders`): `sales_invoice_id`, optional `purpose_code`; the business terms of 12, 10 as JSON keyed by BT and BG numbers (document level, credit note reference BT-25, seller, buyer as on the invoice, ship-to, BT-83, VAT breakdown, totals, lines), amounts unsigned in the document currency, `completeness` NOT_CHECKED without a rule set. A reversal is `SCHEMA.INVALID_VALUE`. The buyer snapshot is logged as `LEGAL_SNAPSHOT` and the ship-to as `ORDER_ADDRESS`. Implemented in `EinvoiceReads` (F-IMPL-142). The unit code BT-130 is the UN/ECE Recommendation 20 code of `platform.ref_unit`; the seller address (BG-5) and rounding (BT-114) are built (13.2dj). Not built: the dropship and credit note line references.

2. **Built (rule set, migration 0076).** `company_setting_version.einvoice_rule_set` (null or `EN16931_2017_A1`, a check constraint; the closed list grows with the core release). The rule set in force at the invoice date turns the completeness check on: `COMPLETE` or `INCOMPLETE` with `gaps[]` of `term`, `group`, `line_no`. EN16931_2017_A1 requires BT-1, BT-2, BT-5, BT-27, BT-34, BT-40, one of BT-31 and BT-30, BT-44, BT-49, BT-55, BT-118 of every breakdown row, BT-151 and BT-153 of every line and BT-25 of a credit note. **The term list is a first reading and must be verified against the standard (12, 10).** No command writes the column yet (settings are set by provisioning), so `CONFIG.EINVOICE_RULE_SET_UNKNOWN` is not raised; the check constraint rejects an unknown code.
3. **Built (company bank accounts, migration 0077).** Table `company_bank_account` (07, 9.5, ADR-223) as the master resource `company-bank-accounts` (`:create`, `:update`, `:deactivate`, `:reactivate` with `write.config`, `:get`, `:list` with `read.config`): `company_id`, `account_scheme` (default IBAN), `iban` or `account_identifier`, `bic`, `currency_code`, `gl_account_id`, `payment_means_code`, `use_on_invoices`. A wrong combination of scheme, iban and identifier is `CONFIG.BANK_ACCOUNT_IDENTIFIER_INVALID`; the same scheme and number twice in a company is `CONFIG.DUPLICATE_CODE`. BG-17 of the data set lists the active accounts with `use_on_invoices` of the invoice currency or of no currency; BT-81 is a gap when an account has no `payment_means_code`. The account holder (BT-85) is built (13.2dj). Not built: the IBAN check digits, `partner_bank_account`, the bank statement lookup.
### 13.2co The ledger, valuation and lot trace reads (F-IMPL-135, 2026-12-02)

PROPOSED, written down so that spec and code agree. It builds on 10, 6.3 and 8.

1. **Built.** `stock-ledgers:query` (item, optional warehouse, location and lot, dates, keyset paging), `stock-valuations:query` (group by `ITEM`, `ITEM_GROUP`, `WAREHOUSE`, with the reconciliation to the INVENTORY accounts) and `lot-traces:query` (`direction` `IN` or `OUT`). All sum by posting date and never use the running columns for a past date.
2. **Reconciliation.** The stock value is the sum of `value_lc` of the whole company up to the date, all stock statuses. The GL side is the sum of `amount_lc` per account of the INVENTORY determinations valid at the date. The filters narrow the rows, not the reconciliation. The difference is zero unless something was posted directly to those accounts.
3. **Lot trace.** TRANSFER and STATUS movements are shown with the direction of their sign. Quantity on hand is the sum over all statuses and warehouses.

### 13.2cn The daily anonymisation run (F-IMPL-134, 2026-12-02)

PROPOSED, written down so that spec and code agree. It builds on 12, 4.3 (Q2) and 13.2ck, 13.2cl. No migration.

1. **Built.** A scheduler outside the database calls `financecore-platform anonymisation run` once a day. It runs `anonymisation:run` as a SCHEDULED run under `job:anonymisation` with the key of the day.
2. **Built.** The dry-run period (Q2): the first scheduled run of a tenant starts it, `anonymisation_dry_run_weeks` (default 4) long. Runs inside it are DRY_RUN and are reported as `retention.applied`, runs after it are EXECUTE with no approval of each run. The period is derived from the first SCHEDULED run record.
3. **Open.** A job host in the API, the outbox purge in the same run (`outbox_events_purged` stays 0), `retention:extend`, and whether a REHEARSAL tenant is to be run.

### 13.2cm Data subject requests and the restriction (F-IMPL-133, 2026-12-02)

PROPOSED, written down so that spec and code agree. It builds on 12, 5.1 to 5.3 and 13.2cl. Migration 0074.

1. **Built.** `data-subject-requests:create`, `:update-status`, `:decide`, `:complete` and `:withdraw` (`dsr.manage`). The statuses and the decision codes follow 5.1. A FULFILLED decision keeps the request IN_PROGRESS until `complete`, so a decision and its fulfilment are two audit events. An ERASURE is completed only once the partner is anonymised.
2. **Built.** The processing restriction follows the requests of the partner (RESTRICTION and OBJECTION while open or completed, a refused or partial ERASURE until the partner is anonymised, never after a withdrawal) and each change is `partner.restricted`.
3. **Built.** An open request other than an ERASURE stops the anonymisation of its partner (4.3 B, condition 5, outcome `SKIPPED_REQUEST`).
4. **Already in place.** `MASTER.PARTNER_RESTRICTED` is enforced in the posting of invoice documents, order placement and header change, deliveries, receipts, stock receipts, returns, sales and purchase invoices and credit notes and the dropship commands, and `READ.PARTNER_RESTRICTED` in the partner reads; the column they read is the one these commands now write. Intercompany orders are organisations and cannot be restricted by a request.
5. **Open.** Exports for ACCESS and PORTABILITY, reads of the requests, and an erasure as the authority to anonymise an ACTIVE partner (4.3 B, condition 1).

### 13.2cl Partner anonymisation (F-IMPL-132, 2026-12-02)

PROPOSED, written down so that spec and code agree. It builds on 12, 4.3 B and 13.2ck. Migration 0073.

1. **Built.** `anonymisation:run` takes the record class PARTNER (default with the two snapshot classes). A BLOCKED partner is anonymised when its recomputed `retention_until` has passed, no active hold covers it and no open item or open order line refers to it. The personal master data is overwritten, a person loses its credit limits, and the change is logged (`master_change_log` ANONYMISE, `partner.anonymised`).
2. **Choices.** The partner maximum is derived from the stored dates of the snapshots (4.1 consistency rule), because no other class stores a date. ACTIVE partners are reported only when their stored maximum has passed. Uninvoiced deliveries are not checked separately, an open order line stands for them.
3. **Open.** Data subject requests (5.1) and their blocking state, the `is_pii` extension values, vat ids of persons and bank accounts (their tables do not exist), the scheduled run with its dry-run period, `retention:extend` and the partner floor writer.

### 13.2ck The anonymisation run for snapshots (F-IMPL-131, 2026-12-02)

PROPOSED, written down so that spec and code agree. It builds on 12, 4.3 A, 4.4 and 4.5, and on 13.2cj. Migration 0072.

1. **Built.** `anonymisation:run` (`retention.manage`, role `cmd_retention`) clears the personal columns of the document legal snapshot and the order address snapshot once `retention_until` has passed and no active hold covers the snapshot. Mode DRY_RUN is the default and writes the run, its items and the audit event `retention.applied`, and changes no data. EXECUTE also writes the change log (reason SYSTEM, field names, no values, new value the marker) and one `partner.anonymised` event per snapshot.
2. **Built.** The retention role has no command log, so the run record carries the idempotency key (unique per tenant). The same request replays the run, another one is `IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST`.
3. **Choices.** The address snapshot got `anonymised_at` (S) so that a cleared snapshot is told from one that never had data. A DOCUMENT_SET hold does not cover an address snapshot, as it names journal documents. A run takes at most 5000 snapshots per class, the rest is left for the next run.
4. **Open.** Partner anonymisation (target B), the scheduled run with its dry-run period (`anonymisation_dry_run_weeks` exists, nothing reads it), the counters for skipped retention and open items, `retention:extend`, the outbox purge.

### 13.2cj Legal holds (F-IMPL-130, 2026-12-02)

PROPOSED, written down so that spec and code agree. It builds on 12, 2.1, 4.4 and 13. Migration 0071.

1. **Built.** `legal-holds:place`, `legal-holds:add-documents` and `legal-holds:release` (`hold.manage`, role `cmd_config`). A hold has a scope: TENANT (no references), COMPANY (a company), PARTNER (a partner) or DOCUMENT_SET (a company and journal documents of it). Reason, authority and case reference are mandatory, a release needs a reason. Every command is idempotent by key and writes the audit event `legal_hold.changed` (kind PLACED, DOCUMENTS_ADDED or RELEASED, references only) in its transaction.
2. **Built.** Tables `core.legal_hold` and `core.legal_hold_document`. Only the status and release columns of a hold change, once, ACTIVE to RELEASED. Nothing is deleted, the document rows are append-only and only a DOCUMENT_SET hold that is ACTIVE takes documents of its own company. Errors: `HOLD.NOT_FOUND`, `HOLD.NOT_ACTIVE`, `HOLD.NOT_A_DOCUMENT_SET`.
3. **Open.** The holds are not read by anything yet: the anonymisation job and the tenant deletion (12, 4.4, 6.3) evaluate them and are the next slices. No reads (`legal-holds:list`, `:get`) are built.

### 13.2ci The daily anchor run and the retry of the stamping (F-IMPL-129, 2026-12-02)

PROPOSED, written down so that spec and code agree. It builds on 13.2cg and 13.2ch, 02, 9.5 and 20, 9. No migration.

1. **Built.** The daily run (Q7): per ACTIVE company and chain type `anchors:create` with the key of the day under `job:anchor-daily`, then the stamping job. It is started by a scheduler outside the database, `financecore-platform anchors run`. A rehearsal tenant is not anchored externally.
2. **Built.** The retry of the stamping waits 1, 2, 4 ... minutes after a failure, at most 6 hours, counted from the `anchor.stamp_failed` events. A failed attempt is an audit event (20, 9). The PENDING deadline warning of 13.2ch stays the alert.
3. **Choices.** The signature of a token is checked by decoding it against the certificate it carries. The chain to a trusted root, revocation data and their storage with the token are not built (object storage, 20, 10). The API has no job host, so the run is a CLI command.
4. **Open.** A real RFC 3161 authority (procurement, 20, 9), object storage for the certificate chain and the export, the chain check of the certificate.

### 13.2ch The anchor check of chains:verify (F-IMPL-128, 2026-12-01)

PROPOSED, written down so that spec and code agree. It builds on 13.2cg, 02, 9.5 and 06, 7.3. No migration.

1. **Built.** `chains:verify` compares the stored anchors of the chain with the recomputed chain: digest, row hash at the anchored sequence, sequence not beyond the head, and for a STAMPED anchor a token that decodes as RFC 3161 and covers the digest. A mismatch is a break with the sequence of the anchor.
2. **Built.** A PENDING anchor older than `anchor_pending_deadline` hours is the warning `ANCHOR.PENDING_OVERDUE` in `warnings` of the result. It never fails the chain (02, 9.5, A2).
3. **Choices.** The signature and the certificate chain of the authority are not checked: the chain and its revocation data are to be stored with the token in object storage (20, 9), which does not exist yet. The break codes are slice codes, 02 and 06 name kinds only.

### 13.2cg Anchor requests and the stamping job (F-IMPL-127, 2026-12-01)

PROPOSED, written down so that spec and code agree. It builds on 02, 9.5 and 20, 9. Migration 0070.

1. **Built.** `anchors:create` writes the anchor requests (PENDING) of a chain type, or of one ledger, under share locks on all heads of the company (`core.lock_all_heads_share`), with an `anchor.created` audit event per anchor and no external call. A head that already has an anchor at its sequence and hash gets none (reported as unchanged).
2. **Built.** The job stamps PENDING anchors: the digest goes to the authority outside any transaction, and the token, `tsa_id` and `stamped_at` are stored once (PENDING to STAMPED, guard of 0029). A failure keeps the row PENDING and writes `anchor.stamp_failed`. The job role `cmd_anchor` may update only the S columns of `chain_anchor` and write outbox events.
3. **Choices.** `anchor_ref` is null until object storage exists. One authority per run, as 20, 9 says. The RFC 3161 client checks the response against its own request (message imprint and nonce) before a token is stored. F-IMPL-13 (the lock function for chain heads) was built in 0029.
4. **Open.** The scheduler (daily `anchors:create` per company and the job), the PENDING deadline warning and the anchor check in `chains:verify` (06, 7.3), retry backoff, storage of the certificate chain with the token.

### 13.2cf The dropship pair of returns (F-IMPL-126, 2026-12-01)

PROPOSED, written down so that spec and code agree. It builds on 13.2br, 13.2cc, 13.2ce and 11, 5.4 and 5.6. **Migration 0069** (the table `dropship_return_pair`), to be applied by the owner.

1. **Built.** The second return of a pair (a sales return and a purchase return of the same confirmations in the same quantities) names the first in `paired_return_id`; the link is a row of its own, written once and never changed. `sales-returns:reverse` and `purchase-returns:reverse` of a paired return reverse both returns in one transaction, the sales return first (the lock order of the order rows), with one command log entry for the requested return, and need both permissions `sales.return` and `purchase.return`. A return without a pair, and a return whose partner is reversed already, is reversed alone.
2. **Choices.** The pairing is explicit and made when the second return is posted; an earlier return cannot be paired afterwards. The link is outside the chain hash because the headers change only their status. A dropship sales return that a supplier credit note by return credits is not reversed before the credit note (`ORDER.RETURN_CREDITED`), also when it is not in a pair.
3. **Not built.** A pair of three or more returns, a partial reversal of one side only while the pair stands, and the pairing of returns posted before migration 0069.

### 13.2ce Credit note by return of a dropship line (F-IMPL-125, 2026-12-01)

PROPOSED, written down so that spec and code agree. It builds on 13.2bq, 13.2cc, 13.2cd and 11, 7.3. No migration.

1. **Built.** A credit note of kind RETURN credits an invoice line that matched a dropship confirmation by naming the sales return of that confirmation: the credit clears the share of the debit item of the return (Dr DROPSHIP_CLEARING) that the returned quantity gives, the difference to the credit is cost of goods sold (no stock). In a foreign currency the share is in the currency of the item at its book value and the rest is the realised exchange difference. The reversal of the credit note resets the clearing.
2. **Choices.** The return named is the sales return (it holds the debit item); the purchase return of the dropship pair posts nothing and cannot be named. The credit is capped by the returned quantity of the return line and by the invoice line, as for receipts.
3. **Not built.** The pair reversal of 5.6.

### 13.2cd Supplier invoice after the return of a dropship confirmation (F-IMPL-124, 2026-12-01)

PROPOSED, written down so that spec and code agree. It builds on 13.2bn, 13.2cb and 13.2cc. No migration.

1. **Built.** A dropship purchase line whose confirmation was returned can be invoiced for what is left: the quantity of a confirmation is its quantity less its sales returns (reversals count back), the quantity limit of the line is the confirmed less the purchase returns less the invoiced, and a part of a confirmation takes its share of what is left of the credit item after the return clearing (the part that completes it takes the rest, in every currency). The difference to the invoice value is cost of goods sold, a foreign currency adds the realised exchange difference as in 13.2cb.
2. **Choices.** The sales return reduces the quantity of the confirmation, the purchase return reduces the quantity limit of the line; a return posted on one side only leaves the other limit unchanged (the invoice is then refused for want of quantity or leaves a residual that can be written off).
3. **Not built.** The credit note by return of a dropship line and the pair reversal of 5.6.

### 13.2cc Clearing of the debit item of a dropship return (F-IMPL-123, 2026-12-01)

PROPOSED, written down so that spec and code agree. It builds on 13.2br, 13.2cb and 03, 5.4. No migration.

1. **Built.** The sales return of a dropship confirmation takes the transaction, local, group and reporting amounts as the cumulative share of the confirmation (the last return takes the rest). In the same transaction its debit item (Dr DROPSHIP_CLEARING) is cleared against the credit item of the confirmation, one clearing of method AUTO_MATCH per return line, when that item still holds the share in every currency. Otherwise (the supplier invoice has cleared it) the debit item stays open for a credit note. The reversal of the return resets the clearing before it mirrors the journal.
2. **Choices.** The CLEARING head is locked before the FULFILMENT head. The purchase return posts no journal and clears nothing. The group and reporting amounts of a return in local currency are now the share of the confirmation, not those of the return date.
3. **Not built.** the credit note by return of a dropship line; the pair reversal of 5.6.

### 13.2cb Dropship lines in a foreign currency (F-IMPL-122, 2026-12-01)

PROPOSED, written down so that spec and code agree. It builds on 13.2bk, 13.2bs, 13.2bt, 13.2bu and 13.2bx. No migration.

1. **Built.** A dropship confirmation of a purchase line in a foreign currency posts its DROPSHIP_COST journal in the order currency (the quantity share of the line net amount); the local value is that at the rate of the confirmation date and is the `value_lc` of the confirmation. The supplier invoice in that currency matches the DROPSHIP_CLEARING item: the price difference is cost of goods sold at the rate of the invoice date and the clearing carries the realised exchange difference document. A credit note by amount takes COGS out at the book rate of the confirmation (its `value_lc` over the transaction amount of its journal), the rest to the amount at the rate of the credit date is the exchange difference. A sales return posts its journal in the currency of the confirmation with the cumulative transaction share and the book value in local currency; the return that completes the confirmation takes the rest in both currencies. The reversals of all of these use the existing paths.
2. **Choices.** The transaction value of a confirmation is read from the COGS line of its journal, no column is added. A sales return takes the group and reporting amounts at the rate of the return date, not at the book rate of the confirmation. The lines of one return must have confirmations in one currency (`SCHEMA.INVALID_VALUE`). Test rates must agree across currencies (USD to EUR is USD to DKK times 0.134), else a cleared amount exceeds the line (a DB check).
3. **Not built.** The clearing of the debit item of a return against the credit of its confirmation (also not built in local currency, 13.2br); a sales invoice in a foreign currency for the sales side of a dropship line is not touched; the confirmation of a line whose purchase currency differs from its sales currency posts the cost in the purchase currency only.

### 13.2ca Invoice before receipt in a foreign currency (F-IMPL-121, 2026-11-30)

PROPOSED, written down so that spec and code agree. It builds on 13.2bt, 11, 7.1 and 7.2. No migration.

1. **Built.** A TWO_WAY line, or the waiting part of a mixed line, in a foreign currency: the GR/IR debit is in the invoice currency at the rate of the invoice date, `unreceived_gr_ir_lc` is its local value, and the transaction value is the `net_amount` of the row. A mixed line clears its received part with the share of the item in all currencies (the exchange difference is posted as for a matched invoice) and leaves the waiting part open at its own local value. A receipt that covers the waiting part values the covered units at the invoice value in both currencies: the transaction value pro rata by quantity (the pieces add up to the net amount), the local value as before; the clearing nets to zero in every currency.
2. **Choices.** The local value of a covered line is given to the stock engine (`LineValuesLc`) and is not the rate of the receipt date. The group and reporting amounts of the covered credit are derived from its local value at the receipt date; the rates must agree with the items, else the cleared amount exceeds the line (a DB check).
3. **Not built.** Dropship lines in a foreign currency.

### 13.2bz GR/IR write-off of items in a foreign currency (F-IMPL-120, 2026-11-30)

PROPOSED, written down so that spec and code agree. It builds on 13.2bs, 13.2bu and 11, 7.5. No migration.

1. **Built.** `gr-ir:write-off` of GR/IR items in a foreign currency: the document is in that currency, its GR/IR lines and its counter lines carry the local, group and reporting amounts of the items they clear (an embedded posting names them, `PostEmbedding.LocalAmounts` and `GroupAmounts`), so the items net to zero in every currency and no exchange difference arises. The reversal mirrors the document.
2. **Choices.** One currency per write-off; a mix of currencies is `LIMIT.INVOICE_FOREIGN_CURRENCY_NOT_BUILT`. The lines of the public request cannot name amounts in other currencies than the transaction currency.
3. **Not built.** Dropship lines in a foreign currency. The invoice before receipt is built in 13.2ca.

### 13.2by Reversal of documents whose clearing has a difference document (F-IMPL-119, 2026-11-30)

PROPOSED, written down so that spec and code agree. It builds on 13.2bt, 13.2bx and 03, 5.4 and 5.6. No migration.

1. **Built.** The reversal of a purchase invoice or credit note whose GR/IR clearing has a realised difference document resets the clearing as before and posts D', the mirror of the difference document (type CLEARING_RESET, opposite lines at the original rates), with its offset line cleared by the reset; the difference document is reversed. The cost adjustment of a foreign-currency invoice is mirrored at its own values (the mirror stock movement copies value_tc, 13.2bu).
2. **Locks.** The counter of the series CLEARING_RESET is locked in the precheck, before the chain heads (03, 5.6); D' is posted under the LEDGER head that the reversal holds, and the reversal then reads the head again.
3. **Not built.** An invoice reversal when the series CLEARING_RESET has no assignment answers SERIES.NO_ASSIGNMENT.

### 13.2bx Return credit in a foreign currency (F-IMPL-118, 2026-11-30)

PROPOSED, written down so that spec and code agree. It builds on 13.2bw, 13.2bt and 11, 7.3. No migration.

1. **Built.** A credit note of kind RETURN for a return of a receipt in a foreign currency: the share of the debit item of the return is taken in the transaction currency, and in local, group and reporting currency at the book value of the item (pro rata, the last part takes the rest). The pair of GR/IR lines of the credit and the share net to zero in the transaction currency; the residual in the other currencies is the realised exchange difference, posted as the difference document of the clearing (03, 3.1), as at the invoice. A price difference between the credit and the share is split as before and taken out of stock at the book value of the receipt (13.2bu).
2. **Choices.** The group and reporting amounts of the share are rounded to two decimals.
3. **Reversal (F-IMPL-119).** The reversal of such a credit note works as that of an invoice, see 13.2by.

### 13.2bw Return of a receipt in a foreign currency (F-IMPL-117, 2026-11-30)

PROPOSED, written down so that spec and code agree. It builds on 13.2bs and 11, 4.3. No migration.

1. **Built.** A purchase return of a receipt line valued in a foreign currency is valued at the book value of the receipt: the local value as before (the layer or the average), the transaction value pro rata of the original (the last part takes the rest). The journal is in the currency of the receipt: the GR/IR debit in that currency, the local amount the book value, so no exchange difference arises. The reversal of the return mirrors both values.
2. **Choices.** A return of a delivery in a foreign currency (sales) is not built. One currency per document, a mix with local lines is refused.
3. **Built later in the same finding set (F-IMPL-118).** The return credit for such a return: see 13.2bx.

### 13.2bv Landed cost in a foreign currency (F-IMPL-116, 2026-11-30)

PROPOSED, written down so that spec and code agree. It builds on 13.2bu and 10, 4.7. No migration.

1. **Built.** A supplier invoice charge with treatment LANDED_COST in a foreign currency is booked to the clearing account in the invoice currency at the rate of the invoice date. The allocation (`landed-costs:allocate`) works in local currency on the local amount of that line, so stock and the clearing account are right in local currency; the reversal of the allocation likewise.
2. **Choices.** The group and reporting amounts of the allocation are derived from local currency at the date of the allocation, so the clearing account in those currencies keeps the rate difference between the invoice and the allocation.
3. **Not built.** Allocation in the transaction currency.

### 13.2bu Stock out at book value, credit note for stock in a foreign currency (F-IMPL-115, 2026-11-30)

PROPOSED, written down so that spec and code agree. It builds on 13.2bt, 02, 5.2 and 11, 7.3. No migration.

1. **Built.** A posting embedded in a command (not the public request) may name the local amount of a base line (`PostEmbedding.LocalAmounts`): the group and reporting amounts stay derived from the transaction amount at the rate of the posting date, and the difference between the local amount and the derived one is posted as an FX_REALISED line (TC 0, rate 1, group and reporting 0) on the account of the role of that name. A purchase credit note for stock in a foreign currency, an amount credit of a THREE_WAY line, takes stock and cost of goods sold out at the book value of the receipt (the local value over the transaction value of its movement), the pair of GR/IR lines nets to zero, and the rest of the credit is the exchange difference.
2. **Choices.** The group and reporting amounts of the stock are taken out at the rate of the credit, so the stock account in those currencies drifts by the rate difference. The credit note is reversed at its own values (the mirror stock movement copies the original `value_tc`, the exchange difference line is mirrored with the rest). A return credit and a dropship line in a foreign currency stay `LIMIT.INVOICE_FOREIGN_CURRENCY_NOT_BUILT`.
3. **Not built.** Group and reporting book values of stock.

### 13.2bt Supplier invoice for stock in a foreign currency (F-IMPL-114, 2026-11-30)

PROPOSED, written down so that spec and code agree. It builds on 13.2bs, 03, 3.1 and 11, 7.2. No migration.

1. **Built.** A supplier invoice in a foreign currency that is matched THREE_WAY to receipts valued in the same currency (an invoice at the rate of its date): the match difference is worked out in the invoice currency and valued at the rate of the invoice date; the GR/IR clearing nets to zero in the transaction currency and the residual in local, group and reporting currency is posted as the realised exchange difference (the difference document of 03, 3.1, with the offset line on the GR/IR account cleared by the clearing).
2. **Choices.** The invoice is refused with `LIMIT.INVOICE_FOREIGN_CURRENCY_NOT_BUILT` for a receipt whose GR/IR item is in another currency. The reversal of such an invoice is refused (the clearing has a difference document, the cost adjustment would be valued in the invoice currency).
3. **Not built.** Two-way and dropship lines, landed cost and credit notes for stock in a foreign currency, the reversal of an invoice with a realised difference, `gr-ir:write-off` of foreign-currency items.

### 13.2bs Receipts in a foreign currency (F-IMPL-113, 2026-11-30)

PROPOSED, written down so that spec and code agree. It builds on 10, 4.2, 7, 11, 7.1 and 13.2bn. No migration.

1. **Built.** A priced receipt, direct or against a purchase order in a foreign currency, is valued in that currency and converted at the rate of the posting date; the journal and the GR/IR item are in the currency; the reversal mirrors it.
2. **Choices.** One currency per document. Cost layers and balances stay local. A return of such a receipt is not built.
3. **Not built.** The supplier invoice and credit note for stock in a foreign currency, landed cost in a foreign currency, the realised exchange difference at the GR/IR clearing of the order commands.

### 13.2br Returns of dropship confirmations, first slice (F-IMPL-112, 2026-11-30)

PROPOSED, written down so that spec and code agree. It builds on 11, 5.4, 5.6 and 13.2bk, 13.2bq.

1. **Built.** Migration 0068. A sales return and a purchase return name a confirmation; the sales return posts the journal, the purchase return does not; the caps, the value share, the reversal of each, the chain verification.
2. **Choices.** One journal for the pair (on the sales side) so that the event is counted once. The pair rule of 5.6 is not enforced.
3. **Not built.** The pair reversal, the clearing of the debit item against the credit of the confirmation, the credit note by return.

### 13.2bq Credit note, write-off and query of dropship items (F-IMPL-111, 2026-11-30)

PROPOSED, written down so that spec and code agree. It builds on 11, 7.3, 7.5, 8 and 13.2bp. No migration.

1. **Built.** Amount credit of a dropship invoice line (all cost of goods sold), `gr-ir:query` with the source DROPSHIP and the roles GR_IR and DROPSHIP_CLEARING, `gr-ir:write-off` of dropship items by order line or open item.
2. **Choices.** A return credit of a dropship line is rejected. The confirmation is not in the digest of the credit rows.
3. **Not built.** Returns of a confirmation and their credit.

### 13.2bp Supplier invoice of a dropship line (F-IMPL-110, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 11, 5.3, 6.6, 7.2 and 13.2bk, 13.2bo.

1. **Built.** Migration 0067: `purchase_invoice_line.dropship_confirmation_id`. `purchase-invoices:post` matches a dropship purchase line to its confirmations: the DROPSHIP_CLEARING credit is cleared, the difference to the confirmed value is cost of goods sold, no stock. The reversal gives the quantity back; a matching invoice protects the confirmation.
2. **Choices.** The confirmation id is not in the digest of the link records. A TWO_WAY dropship line is matched as THREE_WAY.
3. **Not built.** Credit notes of such lines, the write-off and the read of dropship items in `gr-ir`, returns of a confirmation, foreign currency.

### 13.2bo Sales invoice of a dropship line (F-IMPL-109, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 11, 6.4, 6.6 and 13.2bk. No migration.

1. **Built.** A DROPSHIP sales line is invoiced by the quantity that its confirmations count as delivered; a confirmation cannot be reversed below what is invoiced.
2. **Choices.** The invoice names no confirmation: the protection is by quantity, `dropship_confirmation_id` of the invoice line is not set. A dropship line takes no delivery references.
3. **Not built.** The supplier invoice matching of the DROPSHIP_CLEARING credit, returns of a confirmation.

### 13.2bn Foreign currency on supplier invoices and credit notes, first slice (F-IMPL-108, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 11, 7.2, 7.3, A2 and ADR-019. No migration.

1. **Built.** Supplier invoices and credit notes in the currency of the order for lines without stock: service and non-stock lines, EXPENSE charges.
2. **Choices.** The journal is in the invoice currency, the pipeline converts at the rate of the invoice date. The check of the currency of the matched orders stays.
3. **Not built.** Stock lines, direct receipts and landed cost in a foreign currency, receipts of foreign-currency purchase orders, the realised exchange difference at the GR/IR clearing of the order commands.

### 13.2bm Reservations in the order flows (F-IMPL-107, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 11, 3.1, 4.4, 6.2, 6.3, 10, 4.5 and 13.2bf.

1. **Built.** Migration 0066: `core.lock_item_company` and the insert rights of the order role on the reservation tables. Best effort auto-reservation at placement, consumption by deliveries, release by short-close, cancellation and a change of warehouse, reduction when the quantity falls.
2. **Choices.** The result of `sales-orders:create` has `reservations` only when the setting is on. A tracked item is not reserved. The counter of the order is locked before the item rows.
3. **Not built.** Nothing of the list (growth with the quantity, lines added later, tracked stock and the reversed delivery since 13.2dg).

### 13.2bl Address snapshots of orders (F-IMPL-106, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 11, 4.5, 4.7, 09, 5.2 and 12, 4.1.

1. **Built.** Migration 0065: `order_address_snapshot`. The snapshots are written at placement (SHIP_TO and BILL_TO of a sales order, SHIP_FROM of a purchase order), `addresses` on the create requests, the default destination country from the ship-to address, `include=addresses` with a read log row of the field group ORDER_ADDRESS.
2. **Choices.** A tenant without an ADDRESS_SNAPSHOT retention rule gets `retention_until` null. The read log row names the partner and the company, not a document.
3. **Not built.** The retention job (anonymisation, clearing of search columns), the change log entries of the snapshot, a change of an address after placement.

### 13.2bk Dropship, first slice (F-IMPL-105, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 11, 4.2, 4.6, 5.3, 5.5, 6.6 and 13.2w, 13.2bf.

1. **Built.** Migration 0063: `dropship_confirmation` (a node of the FULFILMENT chain, one row per confirmed line), the views `sales_fulfilment_line` and `purchase_fulfilment_line`. The link of a DROPSHIP sales line to a purchase line at placement, `dropship-confirmations:post` and `:reverse`, the DROPSHIP_COST journal, the chain verification of the confirmations.
2. **Choices.** One confirmation per line of the command (the spec has one row with the sales line columns). The unit price of the purchase line is not in the hashed line. Deliveries and receipts of a linked line are rejected.
3. **Not built.** The invoicing of a dropship line on either side, returns of a confirmation, foreign-currency purchase orders.

### 13.2bj Credit note across several invoices (F-IMPL-104, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 11, 7.3 and 13.2ah.

1. **Built.** Migration 0062: `purchase_invoice_line.credits_purchase_invoice_id`. `PurchaseCreditLineInput.purchase_invoice_id` (optional, default the invoice of the command). One credit note credits lines of several invoices of one supplier and currency; caps per invoice line; the invoice reversal and the credit note reversal follow.
2. **Choices.** The header `credits_invoice_id` stays the invoice named in the command. Rows before 0062 have no line value and count for the header's invoice.

### 13.2bi Partial deduction on order-built purchase documents (F-IMPL-103, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 11, 7.2, 7.3, 19, 10 and ADR-206. No migration.

1. **Built.** `ORDER.PARTIAL_DEDUCTION_NOT_SUPPORTED` (P4, path `/lines/{index}`) in `purchase-invoices:post` and `purchase-credit-notes:post`: the tax plan of the document has a tax line with `deductible_pct` below 100, a deduction key or a cap, and one of its base lines is a stock line or a LANDED_COST charge.
2. **Choices.** The check runs on the planned tax lines under the locks, so a determined code and a named code are treated alike. The pipeline's `LIMIT.PARTIAL_DEDUCTION_NOT_BUILT` on such a line is renamed to the order code. Service, non-stock and EXPENSE lines are not restricted.
3. **Not built.** The non-deductible part in the cost layer (19, 10).

### 13.2bh Order management, supplier of a direct receipt, mixed two-way line, chain range (F-IMPL-100 to 102, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 11, 7.1, 7.2, 5.5 and on 13.2ae, 13.2ak, 13.2an and 02, 9.6.

1. **Supplier of a direct receipt (F-IMPL-100).** Migration 0061: `stock_document.supplier_partner_id` (nullable, a reference outside the row hash like `header_text`, only on STOCK_RECEIPT, foreign key to the partner). `stock-documents:post` takes an optional `supplier_partner_id` on a RECEIPT: the partner must be a supplier (`CONFIG.INVALID_REFERENCE`), not restricted (`MASTER.PARTNER_RESTRICTED`), and a document of another type with a supplier is `SCHEMA.INVALID_VALUE`. `purchase-invoices:post` rejects a line with `receipt_ref` whose receipt names another supplier than the invoice with `MATCH.NO_RECEIPT` (reason "another supplier"). A receipt posted without a supplier cannot be checked and is matched as before.
2. **Mixed TWO_WAY line (F-IMPL-101).** An order line with `match_mode` TWO_WAY that is partly received is no longer `LIMIT.INVOICE_TWO_WAY_MIXED_NOT_BUILT`. The quantity that is received and not invoiced (net of coverage) is matched to the oldest or the named receipt lines as a THREE_WAY line; the rest gets a link row of its own with no receipt and `unreceived_gr_ir_lc` set. The journal keeps one main line with the whole net value: the clearing against the GR/IR credits of the receipts clears the main item only by the value of the received part (status PARTIAL), so the part that waits stays an open GR/IR debit that a later receipt covers at the invoice value (7.1), exactly as for a line that is wholly waiting. THREE_WAY lines and direct receipts still reject a quantity beyond what is received (`MATCH.QUANTITY_EXCEEDS_RECEIVED`).
3. **Range of `chains:verify` (F-IMPL-102).** `from_seq` and `to_seq` are accepted for all chain types. Deviation from 02, 9.6: the chain is recomputed from its start (the verifiers read a whole chain), and the answer keeps the breaks whose `chain_seq` lies in the range; a break without a sequence number (head, count) is kept only when the range runs to the end of the chain, and `checked` is the number of records of the range. `LIMIT.CHAIN_RANGE_NOT_BUILT` is gone. The cost of a range is that of a whole chain.
4. **Not built from 11.** Foreign currency on supplier invoices, credit notes and receipts (`LIMIT.INVOICE_FOREIGN_CURRENCY_NOT_BUILT`, `LIMIT.STOCK_FOREIGN_CURRENCY_NOT_BUILT`), a credit note across several invoices (the header and `credits_invoice_id` name one invoice), partial deduction on order-built stock lines (`ORDER.PARTIAL_DEDUCTION_NOT_SUPPORTED`, ADR-206), dropship confirmations, address snapshots (`order_address_snapshot`) and reservations in the order flows (`auto_reserve`).

### 13.2bg Landed costs (F-IMPL-99, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 10, 4.7, 6.6 and 6.8.

1. **Built.** Migration 0060: `landed_cost_allocation` with lines. `landed-costs:allocate` and `:reverse`, the mirror allocation, `INVENTORY.ALLOCATION_EXISTS` on `purchase-invoices:reverse`. A FIFO layer takes the on-hand part through `stock_layer_adjustment` (0059).
2. **Choices.** The amount defaults to the remaining amount of the cost line; one COST_ADJUST line per target also when zero; the reversal is the generic stock reversal for the document type.
3. **Not built.** A cost line in a foreign currency; a receipt that covered negative stock.

### 13.2bf Reservations (F-IMPL-98, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 10, 4.5 and 6.5.

1. **Built.** Migration 0060: `stock_reservation` and its events. `reservations:create`, `:adjust`, `:release`, `availability:query`, the check `INVENTORY.STOCK_RESERVED` and the consumption by an issue that names the reservation.
2. **Not built.** `auto_reserve`, reservations in the order flows.

### 13.2be FIFO (F-IMPL-97, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 10, 4.3, 5.3 and 5.5.

1. **Built.** Migration 0059: `stock_cost_layer`, `stock_layer_consumption`, `stock_layer_adjustment`. Layers in the engine, the movement digest over the consumption rows, reversal and verification of layers.
2. **Choices.** One layer per creating movement line, so a FIFO transfer under the cost scope WAREHOUSE has an IN line per consumed layer.
3. **Not built.** `receipt_legacy_ref`, FIFO price differences of purchase invoices (built for the invoice itself in 13.2cq).

### 13.2bd The stock engine: tracking, negative stock, transfers (F-IMPL-96, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 10, 3.8, 3.10, 4.2, 5.4 and 6.2.

1. **Built.** Migration 0059: `item_tracking`. Lots and serials, the cost key by lot, the cost scope, negative stock with its settlement, TRANSFER and STATUS_CHANGE, the location types, `item-trackings:set-status` and the reads of lots.
2. **Not built.** Tracking in the return flows. The dimension defaults (13.2cs), the ledger, valuation and lot trace reads (13.2co) and tracking in deliveries and receipts (13.2cp) are built.

### 13.2bc Extension attributes (F-IMPL-95, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 15, 3.2 to 3.6a and 4, and on 09, 2.4.2.

1. **Built.** Migration 0058: namespaces, definitions, values and the counter. `app-namespaces:create`, `extension-definitions:create`, `:update`, `:deactivate`, `extensions:set`, `:clear`, `extension-definitions:list`; `include=extensions` and the filters `ext` on partners, the master resources items, warehouses, item-companies and item-warehouses, orders and open items.
2. **Rules.** The caller is an app and writes only in its own namespace; one namespace per command; the counter of the record and namespace is compared with `expected_version` and increased by one by every successful command; values are typed, limited and listed by the definition; `is_pii` is locked once a value exists and its values are logged on read with PII_EXTENSION.
3. **Not built.** `extensions:set-batch`, anonymisation clearing, `app_id` on the change log, the entity types DIMENSION_VALUE, WAREHOUSE_LOCATION and ITEM_PARTNER.

### 13.2az The jobs of the read access log (F-IMPL-93, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 09, 5.2 and Q6 and on 15, 5.1.

1. **Built.** Migration 0057: `tenant_setting.read_log_retention_days`, `read_log_summary_state`, and the retention role may append events and move the outbox head. `ReadLogJobs.SummariseAsync` writes one `access.summary` event per UTC day, company and field group (counts only) and is idempotent through the state. `PurgeAsync` deletes summarised rows older than the retention.
2. **Retention.** The setting, else the longest retention rule of the tenant (class READ_LOG, else any class); no rule, no purge.
3. **Not built.** A scheduler or CLI verb for the jobs.

### 13.2ay Several companies in one read (F-IMPL-92, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 09, 4.1.2, 4.1.3 and 4.5.

1. **Built.** `balances:query` and `aging:query`: `company_ids` or `group_id` (one of company_id, company_ids, group_id), `read.cross_company` for several companies and for a group, merging per key and currency combination, `company_id` as a group key, the group read as the members at the reporting date.
2. **Result.** Totals are null when the companies have more than one currency combination, and the totals by currency are given instead.
3. **Not built.** Several companies in the other reports; company access beyond the tenant.

### 13.2ax Search (F-IMPL-91, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 09, 2.4.1 and 5.3 and on 20, 8.

1. **Built.** Migration 0056: `core.search_norm`, `core.search_pattern` and trigram expression indexes. `contains` on `journal-documents:list` (with a scope) and on name and description of the generic master lists; `business-partners:search`, logged with the field group SEARCH.
2. **Deviation.** No stored search column: the database normalises both sides with one function (20, 8 has the application do it).
3. **Not built.** `contains` on `journal-lines` (no list exists) and on extension values.

### 13.2aw Cursors and issue state in the reads of orders (F-IMPL-90, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 09, 2.4 and 3, 11, 8 and 22, delta 6.

1. **Built.** A signed offset cursor, bound to the query, on `open-orders:query`, `uninvoiced:query`, `gr-ir:query` and the six document lists; `page {next_cursor, limit}`. `issue_state` on the invoice lists and on `journal-documents:list` for the four invoice document types; the include `issue_records` on the invoice lists.
2. **Not built.** As-of reconstruction of `gr-ir:query`.

### 13.2av The legacy tax summary in returns and settlement (F-IMPL-89, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 08, 7.1 and 7.3 and on 13.2au.

1. **Built.** `vat-returns:prepare` (and `:preview`) takes the legacy rows of the VAT period of its registration and return type: an original return the rows that no return reported, a replacement the rows of the returns it replaces, a supplementary return none.
2. **Rows.** Legacy and tax-line amounts add up in `base_amount` and `tax_amount`; `legacy_base_amount` and `legacy_tax_amount` show the legacy part. A legacy row counts as one line of its row.
3. **Marker.** An original return sets `reported_in_return_id` in its own transaction; the marker never moves.
4. **Settlement.** `vat-returns:settle` adds the legacy ledger amounts per VAT account of the return and of the returns it replaces, so the opening balance of the VAT account is cleared once.
5. **Not built.** `VAT_PERIOD_COMPLETE`, legacy rows in `vat-positions:get`.

### 13.2au The legacy tax summary, first slice (F-IMPL-88, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 13, 3.6, Q1, 5 and 8 and on 08, 7.1.

1. **Built.** Migration 0055: `legacy_tax_summary` (E + S; one row per result row of a return, `reported_in_return_id` is the S column). The record type `LEGACY_TAX_SUMMARY` is staged, validated, reconciled and committed in the chunk LEGACY_TAX.
2. **Record.** `registration_vat_id`, `fiscal_year`, `vat_period_no`, `return_type`, the row keys of the return type, `base_amount`, `tax_amount`, and with a VAT account `vat_account_no`, `ledger_lc`, `ledger_gc`, `ledger_rc`.
3. **Checks.** The registration of the company by VAT id and its scheme, the VAT account, the partner, the VAT period that holds the cutover date. `VAT_VS_TB`: ledger amounts per VAT account against the declared balance, no tolerance.
4. **Commit and rollback.** A chunk LEGACY_TAX is planned only when the batch has such records. Rollback deletes the unreported rows of the batch.
5. **Not built.** Inclusion in `vat-returns:prepare` (and `reported_in_return_id`), the legacy ledger amounts in the settlement, `VAT_PERIOD_COMPLETE`.

### 13.2at The read vat-positions:get (F-IMPL-87, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 09, 4.10 and 08, 7.4.

1. **Built.** `vat-positions:get` (`read.ledger`): `registration_id`, `return_type`, optional `as_of_date` (default today). Result: the VAT period that holds the date, the number of tax lines and late lines, and the rows (BOX, EC_LIST or OSS) in the shape of a return row.
2. **Lines.** The tax lines of the registration with a tax date up to the date that no current snapshot holds. The checks of `vat-returns:prepare` (closed periods, earlier return, existing returns) do not apply.
3. **Late.** A line with a tax date before the start of the VAT period of the date; counted per row (`late_line_count`) and in total.
4. **Non-deductible tax.** A BOX row returns `nondeductible_amount` (19, 7): the allocated non-deductible tax of its lines times the VAT rate, with the sign of the tax part of the mapping. Informational, never part of `tax_amount`.
5. **Errors.** VAT.NO_REGISTRATION, VAT.REGISTRATION_INACTIVE, VAT.PERIOD_NOT_FOUND, SCHEMA.INVALID_VALUE (return type, scheme).
6. **Not built.** The missing-evidence warning, a position at a past date by reconstruction.

### 13.2as The FULFILMENT chain in chains:verify (F-IMPL-86, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 11, 5.5 and 06, 7.4.

1. **Built.** `chains:verify` with `chain_type` FULFILMENT: the one chain over deliveries, receipts, sales returns and purchase returns of a company, whole chain only.
2. **Checks.** Row hash and line digest from the stored columns, the links across the four tables, the gapless `chain_seq`, the head, the line count, and that the stock document of a document carries its row hash as `detail_digest`.
3. **Codes.** `FULFILMENT.LINE_COUNT_MISMATCH` (structure), `FULFILMENT.LINE_DIGEST_MISMATCH` and `FULFILMENT.DETAIL_DIGEST_MISMATCH` (digest_mismatch), besides the common CHAIN.* codes.
4. **Not built.** A range (from_seq, to_seq), a check that a reversal names a document of the same kind.

### 13.2ar The get and list of the documents of orders (F-IMPL-85, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 11, 8.

1. **Built.** `<resource>:get` and `<resource>:list` (`read.orders`) for `sales-deliveries`, `purchase-receipts`, `sales-returns`, `purchase-returns`, `sales-invoices` and `purchase-invoices`.
2. **Get.** `id` and `include`: the header without tenant and chain columns (row hash as hex), `lines`, and for an invoice `journal_document` and `issue_records`. Another include is READ.INVALID_FILTER, an unknown id READ.NOT_FOUND.
3. **List.** `company_id`, `partner_id`, `date_from`, `date_to`, `status` (posted or reversed; for an invoice INVOICE, CREDIT_NOTE or REVERSAL) and `limit` (default 200, max 1000); newest first, `truncated` when cut.
4. **Not built.** A cursor, the filter by issue state, the include of the stock document, `dropship-confirmations`.

### 13.2aq The reads open-orders:query and uninvoiced:query (F-IMPL-84, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 11, 8.

1. **Built.** `open-orders:query` (`company_id`, `kind` SALES or PURCHASE, `partner_id`, `item_id`, `warehouse_id`, `limit`): the lines of open orders with a quantity left, with ordered, fulfilled and open base quantity and the line dates.
2. **Uninvoiced.** `uninvoiced:query` (`company_id`, `kind`, `partner_id`, `item_id`, `limit`): SALES delivered less invoiced; PURCHASE received less returned less invoiced; the value is the quantity at the net price of the order line.
3. **Not built.** A cursor, a date range, the as-of reconstruction, the purchase value at the GR/IR value of the receipt.

### 13.2ap The read gr-ir:query (F-IMPL-71, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 11, 8 and 7.5.

1. **Built.** `gr-ir:query` (`read.orders`): `company_id`, `state` (OPEN, WRITTEN_OFF, CLEARED or ALL, default OPEN), `purchase_order_id`, `supplier_partner_id`, `as_of`, `limit`.
2. **Items.** The open items without partner on the GR/IR accounts of the company: the journal line, the document type and posting date, the age in days, the amount, the cleared amount and the residual, the state, the source (RECEIPT, DIRECT_RECEIPT, RETURN, INVOICE, CREDIT_NOTE, WRITE_OFF and its id), the supplier and the orders of the document.
3. **State.** OPEN is open or partly cleared; WRITTEN_OFF is cleared by `gr-ir:write-off` and not reset; the lines of the write-off document itself are CLEARED.
4. **Reconciliation.** `total_open_lc` (the residual of all open items) and `gl_balance_lc` (the balance of the GR/IR accounts) are unfiltered and equal.
5. **Not built.** A cursor, past states, the order line of an item, `uninvoiced:query`, `open-orders:query` and the get and list of the documents.

### 13.2ao Return credit of a purchase credit note (F-IMPL-70, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 11, 7.3 and 13.2ah to 13.2al.

1. **Built.** `purchase-credit-notes:post` with `credit_kind` RETURN. A line names `invoice_line_no`, `return_id`, `return_line_no`, `quantity` (base units), `credit_amount_net` and `tax_amount`.
2. **Caps.** The returned quantity of the return line and the invoiced quantity of the invoice line, each less what is credited (ORDER.CREDIT_EXCEEDS_INVOICED, cap_source RETURN_LINE or INVOICE_LINE); the net amount of the invoice line less what is credited.
3. **Document.** Cr GR/IR with the tax facts; the GR/IR debit of the return is cleared by its share of the credited quantity; the difference between the credit and that share is given back on a second GR/IR line and credited to INVENTORY and COGS as the invoice line posted its own price difference (on hand and consumed); the part on hand is a COST_ADJUST at the warehouse of the return.
4. **Clearing.** One AUTO_MATCH clearing per GR/IR account holds the credit lines and the share of the return; the item of the return is PARTIAL until all its quantity is credited.
5. **Reversal.** `purchase-credit-notes:reverse` resets the clearing and mirrors the rows with the return line and the positive quantity; `purchase-returns:reverse` is refused with ORDER.RETURN_CREDITED while a credit note credits the return.
6. **Not built.** A credit against a receipt without an order, a credit across several invoices.

### 13.2an Charges of a supplier invoice (F-IMPL-69, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 11, 7.2 and 13.2ad.

1. **Built.** `purchase-invoices:post` takes `charges[]`: `{line_ref, description, net_amount, tax_code_id, tax_amount, treatment}`. EXPENSE goes to the account of the role PURCHASE_EXPENSE, LANDED_COST to the account of the role LANDED_COST_CLEARING (ORDER.ACCOUNT_DETERMINATION_MISSING without a rule). An invoice may have charges only.
2. **Control total.** The net amounts and the tax of the lines and of the charges equal `gross_amount` within the tax tolerance (MATCH.GROSS_MISMATCH).
3. **Link rows.** A charge has a row with `line_kind` CHARGE, `description`, `charge_treatment`, no order, no receipt, quantity 0 and the journal line. It changes no quantity of the match.
4. **Reversal.** The mirror row has the opposite net and tax and keeps the kind and the treatment.
5. **Not built.** The allocation of landed cost (`landed-costs:allocate`), the partial deduction check of a LANDED_COST charge.

### 13.2am Invoice before receipt, TWO_WAY stock lines (F-IMPL-68, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 11, 7.1 and 7.2 and on 13.2ad to 13.2al.

1. **Invoice.** A stock line of an order line with `match_mode` TWO_WAY (the company allows invoicing before receipt, MATCH.TWO_WAY_NOT_ALLOWED) is limited by ordered plus the line over tolerance less invoiced (MATCH.QUANTITY_EXCEEDS_ORDERED). The receipt lines that are received, not invoiced and not covered are matched first, as three-way. When none is left the line waits: a link row without receipt with `unreceived_gr_ir_lc`, a debit on GR/IR (an open item without partner) with the tax facts, no difference, no stock document. A line partly received is LIMIT.INVOICE_TWO_WAY_MIXED_NOT_BUILT.
2. **Receipt.** The first units of a receipt line cover the waiting invoice lines of the order line, oldest first, at the value of the invoice. A receipt line that is covered in part is split in two stock lines, INVOICE for the covered units and COMPUTED at the order price for the rest; the receipt line has `stock_document_line_count` 2.
3. **Clearing.** In the same transaction the GR/IR credit of the covered units is cleared against the GR/IR debit of the invoice lines, per GR/IR account, with partial amounts; the item of an invoice line is PARTIAL until all its quantity is covered.
4. **Coverage.** `purchase_invoice_coverage` records what a receipt line covers of an invoice line (insert-only). Matching skips covered units, and a line of two movements is matched through its second one.
5. **Reversal.** `purchase-receipts:reverse` resets the clearings of the covered units and gives the coverage back; the invoice then waits for those units again. An invoice whose item a receipt cleared is reversed after the receipt (REVERSAL.HAS_CLEARED_LINES).
6. **Not built.** A partly received TWO_WAY line, a split in a unit that does not divide, returns of covered units.

### 13.2al Credit note against a receipt without an order (F-IMPL-67, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 13.2ah and 13.2ak.

1. **Built.** `purchase-credit-notes:post` credits a line of an invoice that was matched to a receipt without an order. The facts of the line (item, tax class, countries, warehouse) are those of the receipt movement; a stock item is credited as a stock line: GR/IR pair, INVENTORY for the part on hand (the warehouse and location of the movement) and COGS for the part consumed, a COST_ADJUST movement for the part on hand.
2. **Link rows.** Without an order the credit row has no order id and no order line number.
3. **Caps and reversal.** As 13.2ah and 13.2ai.
4. **Not built.** The return credit, returns of a receipt without an order.

### 13.2ak Receipts without an order (F-IMPL-66, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 11, 7.2 (D3), 10, section 7 and 13.2ad to 13.2aj.

1. **Reference.** A line of `purchase-invoices:post` names an order line or, as `receipt_ref` = `{stock_document_id, line_no}`, the receipt movement of a stock document posted by `stock-documents:post` without an order. Exactly one form (ORDER.INVOICE_LINE_REFERENCE_MISSING).
2. **Match.** The movement must be a RECEIPT with a value of a posted, not reversed STOCK_RECEIPT (MATCH.NO_RECEIPT). The line is THREE_WAY: the invoiced quantity of the movement plus this quantity is at most the received quantity (MATCH.QUANTITY_EXCEEDS_RECEIVED). The price difference, the on-hand and consumed parts and the clearing with the GR/IR credit of the movement are as for an order line.
3. **Facts of the line.** The tax class is that of the item, the origin the country of the supplier, the destination the country of the warehouse. The link row has no order and no receipt id, but `stock_document_id` and `stock_document_line_no`. No order progress changes.
4. **Not checked.** That the receipt belongs to the supplier of the invoice: `stock-documents:post` does not record a supplier.
5. **Reversal.** `purchase-invoices:reverse` mirrors the link rows with the stock document columns. `stock-documents:reverse` of the receipt is refused with ORDER.RECEIPT_INVOICED while an invoice that is not reversed is matched to it.
6. **Write-off.** `gr-ir:write-off` takes `receipt_ref` as a selector for the residual of that movement.
7. **Not built.** A credit note against a line of a direct receipt, the supplier check, returns of a direct receipt.

### 13.2bb Intercompany invoices (F-IMPL-83, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 11, 6.7, 6.4, 7.2 and on 13.2ax, 13.2ba. No migration.

1. **Built (service lines).** `ic-invoices:create` (`ic.invoice`): `ic_transaction_id` (the pair of `ic-orders:create`), `invoice_date`, `lines[]` with `line_ref`, `order_line_no` (the same line number in both orders) and `quantity`, and optional `posting_date`, `due_date`, `supplier_invoice_number`, `source_document_ref`. The AR invoice of the seller is the path of `sales-invoices:create` (mode CORE_BUILDS; the service lines need the policy ORDERED), the AP invoice of the buyer the path of `purchase-invoices:post`: its lines take quantity, price and discount from the purchase order line and are matched against the ordered quantity; its gross is the sum of the net amounts. Without `supplier_invoice_number` the buyer's number is derived from the pair and the key.
2. **Pair.** One transaction; both journals have origin ORDER, carry `ic_transaction_id` and the other company as counterpart, and both link rows carry the id. The marker is on every BASE line, the AR and AP control lines included, and on no tax line. The sides are posted in company order, with the keys `<key>#1` (AR) and `<key>#2` (AP); a failure of one side (an exceeded quantity, a closed period) keeps nothing of the other. The command log has the base key; the replay loads both invoices.
3. **Progress.** The invoiced quantity of both order lines grows by the same amount; a quantity that one side cannot take rejects the pair.
4. **Changes to the single-company commands.** `SalesInvoiceCommands.CreateCoreAsync` and `PurchaseInvoiceCommands.PostCoreAsync` take the pair id, the counterpart and `owned` (no log row, no commit); both header inserts write `ic_transaction_id`. `purchase-invoices:post` sends no tax amount to the journal for a line without tax code and with tax amount 0 (it was refused as `tax_amount_tc` without a code).
5. **New codes.** `ORDER.IC_ORDER_PAIR_NOT_FOUND`; `LIMIT.IC_INVOICE_TAX_NOT_BUILT` (an invoice with tax on either side).
6. **Not built.** Tax between the companies, a default quantity from what is open, `ic-orders:change`.

### 13.2ba Intercompany orders (F-IMPL-82, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 11, 6.7, 13.2u and ADR-016. Migration 0054.

1. **Built.** `ic-orders:create` (`ic.order`): `sales_company_id` (the seller), `purchase_company_id` (the buyer), `order_date`, `order_currency`, `customer_partner_id` (the buyer as customer of the seller), `supplier_partner_id` (the seller as supplier of the buyer), `lines[]` and optional `delivery_date`, `header_text`, `source_document_ref`, `ship_from_country`. A line is a line of a sales order (11, 6.1) with the optional `buyer_warehouse_id`, the warehouse of the buyer's line. Table `ic_order_link` (migration 0054, insert-only, one pair per order).
2. **Rules.** The customer partner names the buyer as `ic_company_id` and the supplier partner names the seller, else `CONFIG.INVALID_REFERENCE` with the path of the partner. Each side is checked as a `sales-orders:create` and a `purchase-orders:create` (paths prefixed `sales_order` and `purchase_order`); a failure of one side keeps nothing of the other.
3. **One transaction.** The two orders are created in company order (the number counters are locked in one order), both carry `ic_transaction_id`, the keys are the key of the command with #1 (sales) and #2 (purchase), the command log has the base key and replays both orders. The order events and outbox events of the single-company create are written for each order.
4. **Refactor.** `OrderCommands.ValidateCreate` is the shape check of a create, and `CreateCoreAsync` takes the transaction of the caller (no log row, no commit) and the `ic_transaction_id`.
5. **Deviations.** The purchase side needs a ship-from country for its lines (6.2); it is `ship_from_country` of the request and not derived from the seller's warehouse. `ic-orders:change` and the rule that either order is rejected for change while the pair exists are not built.
6. **Not built.** `ic-orders:change`, the reads of `ic_order_link` and the filter `ic_transaction_id` of the order reads.

### 13.2az `ic-reconciliations:query` (F-IMPL-81, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 23, 7.2 and on 13.2aw, 13.2ax, 13.2ay. Read-only, no migration.

1. **Built.** `ic-reconciliations:query` (`read.ledger` and `read.cross_company`): `as_of_date`, exactly one of `company_ids` (at least two) and `group_id` (the members at `as_of_date`), `view` (`BALANCES` default, or `DOCUMENTS`), `tolerance_gc` (default 0). One snapshot; the result lists the companies and the LEDGER position of each.
2. **BALANCES.** One row per unordered pair {A, B} with A the smaller id and at least one marked line: `a_to_b` and `b_to_a` (LC, GC, RC of the marked ASSET and LIABILITY lines to the date), `difference_gc`, `difference_tc` by transaction currency, `pnl_a_to_b_gc`, `pnl_b_to_a_gc` and `pnl_difference_gc` (marked BASE lines of REVENUE and EXPENSE accounts of the fiscal year of the date, YEAR_END and CLOSING left out) and the flags `BALANCE_DIFFERENCE` and `PNL_DIFFERENCE` when the absolute difference is above the tolerance.
3. **DOCUMENTS.** Per `ic_transaction_id` (originals only): `ONE_SIDED` (fewer than two documents), `DATE_DIFFERENT`, `TC_DIFFERENT` (the marked BASE lines do not offset in one transaction currency), `GC_DIFFERENT` (the marked BASE lines do not offset in group amount) and `ONE_SIDE_REVERSED`. Each finding names the documents.
4. **Not built.** `COUNTERPART_NOT_VISIBLE` (no company access exists), a finding for postings to IC accounts without marker (CT-08), the listing of a pair by document in the balance view, `read.cross_company` per company.

### 13.2ay Reversal of intercompany pairs (F-IMPL-80, 2026-11-26)

PROPOSED, written down so that spec and code agree. It builds on 13.2ax and 06, 5.5. No migration.

1. **Built.** `intercompany-documents:reverse` (`intercompany.post`): `ic_transaction_id`, `reason_code` (CORRECTION or ERROR), optional `reversal_date` (default the posting date of each document) and `reason_text`. Both originals are reversed in one transaction; the result lists the two mirrors in company order.
2. **Mirrors.** A mirror keeps the document type of its original and carries its `ic_transaction_id` and counterpart, so the pair and its mirrors are four documents under one id; the line marker is copied. The documents use the keys `<key>#1` and `<key>#2`, the command log has the base key. Replays answer with the mirrors; the replay of `intercompany-documents:post` looks only at documents that are not mirrors.
3. **Refusals.** A reversed pair is `REVERSAL.ALREADY_REVERSED`, an unknown id `REVERSAL.NOT_FOUND`, a closed period in either company a `PERIOD.*` code, a cleared open item `REVERSAL.HAS_CLEARED_LINES`; any refusal leaves both sides posted (tested with a hard-closed period).
4. **Change of the reverser.** `DocumentReverser.ReverseCoreAsync` runs the reversal in a transaction of the caller (no log row, no commit); the mirror of any document copies `ic_transaction_id` and the header counterpart of its original (null for the documents that are not IC documents). The role is the clearing role when either original has open items.
5. **Not built.** The reversal of order-built IC pairs (both are built, 13.2cv and 13.2cw), the check that both periods are open before any lock (the first refusal ends the command), `AUTH.COMPANY_NOT_ALLOWED`.

### 13.2ax Intercompany documents (F-IMPL-79, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 06, 5.5, ADR-016, ADR-226, 02, 5.4 and 13.2aw. No migration.

1. **Built.** `intercompany-documents:post` (`intercompany.post`): `document_date`, `posting_date`, `transaction_currency`, `ic_reference` and exactly two `sides[]` of different companies, each with `document_type`, `lines[]` (as in 06, 5.2), optional `ledger_id`, `partner_id`, `header_text`, `external_reference`. The result lists both documents in the order of the sides and the `ic_transaction_id`.
2. **Generated line.** Each side gets one line on the IC account of the counterpart: the role `IC_RECEIVABLE` when the base lines of the side leave a debit, `IC_PAYABLE` when they leave a credit (`CONFIG.ROLE_NOT_ASSIGNED` otherwise, path `sides[i]`). The line ref `IC` is reserved. The base lines of the two sides must offset in the transaction currency (`BALANCE.UNBALANCED_TC`).
3. **Marker.** Both documents carry `ic_transaction_id` and the other company as `ic_counterpart_company_id`; the marker is set on every BASE line, including the generated one, and never on tax, rounding or derived lines. The marker is in the line hash and the LEDGER chain verifies.
4. **Atomic.** One transaction; the sides are posted in company order, so the ledger heads are locked in the same order whatever the request order; a failure of one side rolls back the other. The documents use the keys `<key>#1` and `<key>#2` (position in the request), the command log has the base key and replays both documents. Origin EXTERNAL (06, 3).
5. **Reversal.** `journal-documents:reverse` refuses a document with an `ic_transaction_id` (`REVERSAL.TYPE_NOT_REVERSIBLE`, owning command `intercompany-documents:reverse`). The group amount is the same on both sides because both documents take the rate of the same posting date.
6. **Not built.** `intercompany-documents:reverse`, `AUTH.COMPANY_NOT_ALLOWED` (no company-level access exists), `ic-deliveries:*` and `ic-invoices:*` (11, 6.7), the group rate override for sides with different rates, the markers on the control line of an AR or AP side beyond what the generic posting gives.

### 13.2aw Group keys of `balances:query` (F-IMPL-78, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 23, 4 and 7.1, 09, 4.1 and 13.2au.

1. **Built (one company).** `balances:query` takes the group keys `group_account_id` and `ic_counterpart_company_id`, and the filters `group_account_id`, `ic_counterpart_company_id` and `is_intercompany` (marker not null). No migration.
2. **Group account.** The key resolves through `account_group_mapping` at the reporting date (`as_of_date`, or `to_date` of a movement). The row carries `group_account_code`, `group_account_name`, `group_account_type` and `translation_rate_basis` (the stored basis, or the default of the account type); an unmapped line forms the row with these keys null. The join is made only when the key or the filter is used.
3. **Not built.** `group_id` in place of `company_ids` (the read takes one company), `read.cross_company`, the `ledger_seq` per company, `ic-reconciliations:query`. No IC command exists yet, so no line carries the marker (23, 6) and `ic_counterpart_company_id` is null in every row; the key and the filters are tested on that.

### 13.2av Consolidation readiness warnings and the list of settings (F-IMPL-77, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 11.3, 23, 9 and 13.2ar, 13.2au.

1. **Built.** Three warnings in `companies:check-readiness` and `companies:activate`: `CONSOLIDATION_MEMBERSHIP` (the current method is not `NOT_CONSOLIDATED` and the company is in no group today), `GROUP_ACCOUNT_MAPPING` (the group has active group accounts and no account of the company is mapped today) and `GROUP_CHANGE_MAPPING` (a mapping valid today points to a group account of another group than the current one). The reference date is today.
2. **Form.** `ReadinessCheck` gets `IsWarning`; a failed warning check is listed in the report, does not make the company not ready, and is returned as the warning `CONFIG.READINESS_WARNING` with `check` and `detail`. `CONSOLIDATION` leaves the list of checks that are not checked yet.
3. **List.** `company-consolidation-settings:list` (`read.config`): every version, filters `company_id`, `parent_company_id`, `consolidation_method`, `translation_method`.
4. **Not built.** The check of the second warning does not look at whether the company ever changed group: a missing mapping to the current group is reported by `GROUP_ACCOUNT_MAPPING`.

### 13.2au Mapping of company accounts to group accounts (F-IMPL-76, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 6.4, 23, 4 and ADR-227 and on 13.2at.

1. **Built.** `account-group-mappings:create` (`write.config`): `company_id`, `account_id`, `group_account_id`, `valid_from`; and `account-group-mappings:list` (`read.config`, all versions, filters `company_id`, `account_id`, `group_account_id`). Table `account_group_mapping` (migration 0053), pattern V with an exclusion constraint against overlap.
2. **Rules.** The account belongs to the company and the group account exists and is active (`CONFIG.INVALID_REFERENCE`); the company is a member of a group at `valid_from` (`CONFIG.NOT_A_GROUP_MEMBER`); the group account belongs to that group (`CONFIG.GROUP_ACCOUNT_OTHER_GROUP`); `valid_from` is later than the latest mapping of the account (`CONFIG.VALID_FROM_NOT_LATER`).
3. **One at a time.** The open mapping of the account gets `valid_to` = the new `valid_from`; a trigger lets only that change through, every other update is refused. The result names the start of the row that was closed.
4. **Deviation.** The spec has no command name for the mapping; the generic verb `create` of the resource is used, and there is no `deactivate`: a mapping ends by a later one. A mapping that should end without a successor is not possible yet.
5. **Not built.** A closing command, the deactivation guard of group accounts that are mapped, the readiness warnings of 23, 9.

### 13.2at Group chart of accounts (F-IMPL-75, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 6.4, 23, 4 and ADR-227.

1. **Built.** `group-chart-accounts:create`, `:update`, `:deactivate`, `:reactivate` (`write.config`) on the generic master commands and `group-chart-accounts:get`, `group-chart-accounts:list` (`read.config`). Table `group_chart_account` (migration 0052), pattern M. Fields: `group_id`, `code`, `name`, `account_type` and `translation_rate_basis` (null, `CLOSING`, `AVERAGE` or `HISTORICAL`). A row is addressed by `id` (`group_account_id`).
2. **Rules.** The group must exist (`CONFIG.INVALID_REFERENCE`), the code is unique in the group (`CONFIG.DUPLICATE_CODE`). Group and account type are set at creation only (an update with them is `SCHEMA.UNKNOWN_FIELD`). `GroupChartFields.EffectiveBasis` gives the default of an account type for the consolidation app.
3. **Deviation.** Unique key (`tenant_id`, `group_id`, `code`) and a unique (`tenant_id`, `group_id`, `group_account_id`), with `group_account_id` as the primary key beside `tenant_id`, because the generic commands address a row by one id.
4. **Not built.** `account_group_mapping` and `CONFIG.GROUP_ACCOUNT_OTHER_GROUP`; nothing blocks a deactivation until the mapping exists.

### 13.2as Usage lock of rates for apps (F-IMPL-74, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 7.2, 7.3 and ADR-225.

1. **Built.** `exchange-rates:mark-used` (`write.config`): `rate_ids[]` and `purpose_ref`. It sets `first_used_at` on the rows that have none, for any rate type; the guard trigger then refuses a change. Rows that are used stay as they are and are returned as `already_used`. An unknown id rejects the whole command with `SCHEMA.INVALID_VALUE`. One `master_change_log` row (entity `EXCHANGE_RATE`, field `first_used_at`) and one `master.changed` event per marked rate. Replay by key. No migration: the table already allows AVERAGE and HISTORICAL (0003) and the configuration role may set `first_used_at` (0006).
2. **Deviations.** `master_batch_max_items` has no home in the settings yet, so the limit is a constant of 500 ids. `purpose_ref` is part of the request fingerprint and the answer, not of the log row.
3. **Not built.** The generic list of rates with a `rate_type` filter (09, 3) and the loading of rates of the new types by a command.

### 13.2ar Consolidation settings per company (F-IMPL-73, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 23, 3.1 and ADR-224.

1. **Built.** `company-consolidation-settings:create-version` (`write.config`): `fields` with `effective_from`, `parent_company_id`, `ownership_pct`, `consolidation_method` and `translation_method`. Table `company_consolidation_setting_version` (migration 0050), insert-only, a new version needs a later `effective_from`.
2. **Rules at `effective_from`.** The company is a member of a group (`CONFIG.NOT_A_GROUP_MEMBER`); the parent is another member of the same group and the percentage is above 0 and present exactly with a parent (`CONFIG.OWNERSHIP_INVALID`); the parent chain, read from the versions in force at that date, does not return to the company (`CONFIG.OWNERSHIP_CYCLE`); `NONE` exactly when the local currency equals the group currency (`CONFIG.TRANSLATION_METHOD_INVALID`).
3. **Deviations.** A percentage above 100 is `SCHEMA.INVALID_VALUE` (the rate type of the field registry), not `CONFIG.OWNERSHIP_INVALID`. The cycle is checked at `effective_from` only, not at every later date.
4. **Not built.** The read of the versions, the three readiness warnings (23, 9), `translation_rate_basis`, the mapping rule `CONFIG.GROUP_ACCOUNT_OTHER_GROUP`, the rate types AVERAGE and HISTORICAL, `exchange-rates:mark-used`, the marker on base and control lines, the group keys of `balances:query` and `ic-reconciliations:query`.

### 13.2aq Issue evidence of invoices (F-IMPL-72, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 12, 11 and 22, delta 1.

1. **Built.** `invoices:record-issue` (`sales.invoice`): `invoice_kind`, exactly one of `invoice_id` and `document_id`, `format`, `document_reference`, `document_sha256` (64 hexadecimal characters), `delivery_channel`, optional `issued_at`. Table `invoice_issue_record` (migration 0049), insert-only.
2. **Targets.** A link record of the stated kind that is not a reversal, or a journal document of type `AR_INVOICE`, `AR_CREDIT`, `AP_INVOICE` or `AP_CREDIT` that is not an owned mirror; the kind follows from the document type. `ORDER.ISSUE_TARGET_INVALID`, `ORDER.ISSUE_TARGET_NOT_FOUND`, `ORDER.ISSUE_DOCUMENT_TYPE_INVALID`.
3. **Event.** `invoice.issued` with references only.
4. **Open point.** 22, 3 gives `purchase.invoice` to supplier documents, 12, 11 gives `sales.invoice` to both kinds. The code follows 12.
5. **Not built.** The `issue_state` filter (the list is built, 13.2ct), `einvoice_rule_set`, the bank account columns of ADR-223, the retention class.

### 13.2aj Write-off of GR/IR residuals (F-IMPL-64, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 11, 7.5 and 7.5a and on the clearing domain (03).

1. **Built.** `gr-ir:write-off` (`purchase.invoice`): `posting_date`, `reason_code`, `reason_text` (required) and `items[]` with exactly one selector (`open_items`, an order line, or `receipt_ref`, which is LIMIT.GRIR_DIRECT_RECEIPT_NOT_BUILT) and `expected_residual_lc`.
2. **Residual.** The residual of an item is its line amounts less its cleared amounts. An entry whose sum differs from `expected_residual_lc` is ORDER.GRIR_RESIDUAL_CHANGED with the current value; an item that is not an open GR/IR item of the company, or has no residual, is ORDER.GRIR_ITEM_INVALID.
3. **Document and clearing.** A GR_IR_WRITE_OFF document: a GR/IR line of the opposite sign per residual and the counter line on the account of the role GR_IR_WRITE_OFF; the residual items and the new lines are cleared against each other in one clearing per GR/IR account. No stock movement, no change of order progress.
4. **Reversal.** `gr-ir:reverse-write-off`: the reason is CORRECTION or ERROR; the clearing is reset and a mirror document of the same type is posted; ORDER.GRIR_WRITE_OFF_NOT_FOUND, ORDER.GRIR_WRITE_OFF_REVERSED.
5. **Not built.** The direct receipt selector, foreign currency, `gr-ir:query`.

### 13.2ai Reversal of purchase credit notes (F-IMPL-63, 2026-11-25)

PROPOSED, written down so that spec and code agree. It builds on 13.2af and 13.2ah and on 11, 7.3.

1. **Built.** `purchase-credit-notes:reverse` (`purchase.invoice`), fields `credit_note_id`, `reason_code` (the external list of 6.8), `posting_date` (default the posting date of the credit note). It is the owning command of the AP_CREDIT: `journal-documents:reverse` refuses it.
2. **Steps.** The clearing of the GR/IR pair of the credit is reset, the journal document is reversed (mirror of type AP_CREDIT, the open items are cleared against the mirror), the cost adjustment is mirrored by a STOCK_REVERSAL document, and mirror link rows (positive) are inserted that keep the credited invoice line.
3. **Caps.** The mirror rows give the credited amount back: a reversed credit note no longer counts against ORDER.CREDIT_EXCEEDS_INVOICED.
4. **Refusals.** REVERSAL.ALREADY_REVERSED, REVERSAL.HAS_CLEARED_LINES (the payable of the credit is cleared), REVERSAL.TYPE_NOT_REVERSIBLE (an invoice is not reversed by this command), INVENTORY.RECEIPT_CONSUMED.
5. **Order of reversal.** Credit notes first, then the invoice (ORDER.INVOICE_HAS_CREDIT_NOTES, 7.4).
6. **Not built.** The return credit and its reversal.

### 13.2ah Purchase credit notes, the amount credit (F-IMPL-62, 2026-11-23)

PROPOSED, written down so that spec and code agree. It builds on 13.2ad to 13.2af and on 11, 7.3.

1. **Built.** `purchase-credit-notes:post` (`purchase.invoice`), fields `purchase_invoice_id`, `credit_kind` (AMOUNT built, RETURN is LIMIT.CREDIT_RETURN_NOT_BUILT), the supplier's credit note number, the credit date, the control total, a reason code and lines `{line_ref, invoice_line_no, credit_amount_net, tax_amount, tax_code_id}`. The invoice must exist, be an invoice and not be reversed (ORDER.INVOICE_REVERSED).
2. **Caps.** The net amount of a line is at most the net amount of the credited invoice line less what is credited (ORDER.CREDIT_EXCEEDS_INVOICED, cap_source INVOICE_LINE). The control total and the supplier's tax follow 7.2 (MATCH.GROSS_MISMATCH, TAX.AMOUNT_OUT_OF_TOLERANCE).
3. **Document.** An AP_CREDIT with origin ORDER. A service or non-stock line credits PURCHASE_EXPENSE. A stock line credits GR/IR (the line with the tax facts), gives it back on a second GR/IR line and credits INVENTORY for the part on hand and COGS for the part consumed; the two GR/IR lines are cleared against each other. The part on hand is a COST_ADJUST movement of a STOCK_COST_ADJUSTMENT document whose derived journal is the credit's journal (13.2ae). The payable is debited as the balance, an open item that the caller clears against the invoice.
4. **Link rows.** Negative net, tax and parts, quantity 0, `credits_invoice_line_no` the credited link row; the digest of the rows is bound by the journal document.
5. **Order of reversal.** `purchase-invoices:reverse` is refused with ORDER.INVOICE_HAS_CREDIT_NOTES while a credit note stands.
6. **Not built.** The return credit, `purchase-credit-notes:reverse`, a credit against several invoices, partial deduction, foreign currency.

### 13.2ag Verification of the STOCK chain (F-IMPL-61, 2026-11-23)

PROPOSED, written down so that spec and code agree. `chains:verify` accepts `chain_type` STOCK (06, 7.4; 10, 4.1).

1. **Hash and links.** The movement digest and the row hash of every stock document are recomputed from the stored columns; the links, the gapless chain_seq, the head and the movement count are checked.
2. **Journal binding.** The journal document of a stock document binds the row hash of the stock document; for a document derived by a purchase invoice (external journal mode) it binds the digest of the detail digest and the row hash (STOCK.DETAIL_DIGEST_MISMATCH, kind digest_mismatch).
3. **Cost key.** For the movements that move value the quantity and value after a movement are those before plus the movement (STOCK.COST_KEY_MISMATCH).
4. **Not built.** The FULFILMENT chain, the range (from_seq, to_seq), TRANSFER and STATUS lines in the cost key check.

### 13.2af Reversal of purchase invoices (F-IMPL-60, 2026-11-23)

PROPOSED, written down so that spec and code agree. It builds on 13.2ad, 13.2ae and 11, 7.4, 6.8.

1. **Built.** `purchase-invoices:reverse` (`purchase.invoice`), fields `purchase_invoice_id`, `reason_code` (the external list of 6.8), `posting_date` (default the posting date of the invoice). It is the owning command of the AP_INVOICE: `journal-documents:reverse` refuses it.
2. **One transaction.** The clearings that the invoice made are reset (a RESET clearing, the GR/IR items of the receipts and of the invoice are open again), the journal document is reversed (mirror of type AP_INVOICE, the open items of the invoice are cleared against the mirror), the cost adjustment is mirrored, and mirror link rows with negative quantities and amounts are inserted.
3. **Cost adjustment.** A STOCK_REVERSAL document with one COST_ADJUST line per original line at the original value, opposite sign; the original stock document is reversed. If the cost key would be left with a negative value, or with a value and no quantity, the reversal is refused with INVENTORY.RECEIPT_CONSUMED and nothing is posted.
4. **Digests.** The mirror journal document binds the digest of the mirror link rows and the row hash of the stock mirror, as the invoice does.
5. **Refusals.** REVERSAL.ALREADY_REVERSED, REVERSAL.HAS_CLEARED_LINES (a payable cleared by a payment, a GR/IR item cleared by a write-off), ORDER.INVOICE_HAS_CREDIT_NOTES, INVENTORY.RECEIPT_CONSUMED. `purchase-receipts:reverse` is refused with ORDER.RECEIPT_INVOICED while an invoice that is not reversed is matched to a line of the receipt.
6. **Not built.** The partial deduction check, the allocation rule (no landed costs), purchase credit notes, FIFO.

### 13.2ae Price difference of a purchase invoice (F-IMPL-59, 2026-11-23)

PROPOSED, written down so that spec and code agree. It builds on 13.2ad and on 10, 5.6 and 6.6.

1. **Difference.** For each link of a stock line, I is the invoice share and R the share of the GR/IR credit item of the receipt line. The difference I minus R is never rejected (7.2). The main GR/IR line stays at I with the tax facts; a second GR/IR line (open item without partner) gives the difference back, so GR/IR keeps R; INVENTORY gets the on-hand part and COGS the consumed part (signs follow the difference).
2. **Split.** Moving average: on hand is the lesser of the matched quantity and the quantity of the cost key; on-hand part = difference x on hand / matched quantity, rounded to the currency; the consumed part is the rest. The cost state is read before the posting and again under the STOCK head lock, a change is SYSTEM.CONFLICT (retryable).
3. **Stock document.** The on-hand parts are COST_ADJUST movements (quantity 0, cost_source INVOICE) of one STOCK_COST_ADJUSTMENT document (series STOCK_DOC_COST_ADJUSTMENT) whose derived journal is the journal document of the invoice. The stock document binds the digest of the link records; the journal document binds the digest of that digest and the row hash of the stock document. The link rows store the difference and its two parts, the invoice stores the stock document.
4. **Lock order.** LEDGER (the poster), CLEARING, STOCK; the receipt items are locked in id order before the clearing.
5. **Not built.** Verification of the STOCK chain, FIFO layers, foreign currency, the reversal of the adjustment (with the reversal of the invoice).

### 13.2ad Purchase invoices, first slice (F-IMPL-58, 2026-11-23)

PROPOSED, written down so that spec and code agree. It builds on 11, 7.1 and 7.2 and on the clearing domain (03).

1. **Built.** `purchase-invoices:post` (`purchase.invoice`), migration 0046. A request has the company, the supplier, the supplier invoice number, the invoice date, the currency, the control total `gross_amount` and lines `{line_ref, purchase_order_id, purchase_order_line_no, quantity, unit_price, net_amount, tax_code_id, tax_amount, receipt_line_refs}`; `tax_amount` is required (7.2).
2. **Three-way lines.** A line for a stock item takes at most received less returned less invoiced (MATCH.QUANTITY_EXCEEDS_RECEIVED) and is allocated to the named receipt lines or the oldest with uninvoiced quantity; one link row per receipt line. **Two-way lines.** A line for a service or non-stock item is matched against ordered plus the line over tolerance (MATCH.QUANTITY_EXCEEDS_ORDERED, a code of this slice) and booked to PURCHASE_EXPENSE.
3. **Document.** An AP_INVOICE with origin ORDER: a debit per line (GR/IR as an open item without partner for stock, PURCHASE_EXPENSE otherwise), the tax of the pipeline checked against the supplier's amount with the ADR-027 tolerance, the payable as the balance with the supplier's open item. The control total is checked against the same tolerance (MATCH.GROSS_MISMATCH). The link rows are bound by the detail_digest of the journal document. The supplier invoice number is used once per supplier and company (ORDER.DUPLICATE_SUPPLIER_INVOICE).
4. **GR/IR match.** In the same transaction one clearing of method AUTO_MATCH per GR/IR account clears the share of the receipt's GR/IR credit that the invoice takes against the invoice debit. The share is proportional to the base quantity; the share that completes a receipt line is the rest of the item, so no rounding remains on the account. The items net to zero in every currency.
5. **Price difference.** Built in 13.2ae. Before that slice a stock line whose invoice value differs from the receipt value was rejected with LIMIT.INVOICE_PRICE_DIFFERENCE_NOT_BUILT; the code remains for a difference between the GR/IR account of the receipt and that of the invoice line.
6. **Not built.** TWO_WAY stock lines, order lines with returns, foreign currency, direct receipts, charges, the reversal, purchase credit notes, the partial deduction check, service receipts, the write-off of GR/IR residuals, the reads.

### 13.2ac Sales credit notes (F-IMPL-57, 2026-11-23)

PROPOSED, written down so that spec and code agree. It builds on 13.2aa and 13.2ab (11, 6.5, 6.9, 5.6).

1. **Built.** `sales-credit-notes:create` and `:reverse` (`sales.invoice`), migration 0045. A request has the company, the invoice, `credit_kind` RETURN or AMOUNT, the credit date, optional posting and due date, a reason code (required for AMOUNT) and lines `{line_ref, invoice_line_no, return_id, return_line_no, quantity}` or `{line_ref, invoice_line_no, credit_amount_net}`.
2. **Return credit.** The returned quantity at the unit price, discount and tax code of the invoice line. Capped by the returned quantity of the return line and by the invoiced quantity of the invoice line, less what is credited (ORDER.CREDIT_EXCEEDS_INVOICED, cap_source RETURN_LINE or INVOICE_LINE). The default quantity is the smaller cap.
3. **Amount credit.** A net amount with the tax of the invoice line, capped by the net amount of the invoice line less what is credited; no quantity.
4. **Document.** An AR_CREDIT with origin ORDER: the revenue account of the original line debited, the tax derived by the pipeline, the receivable credited as the balance with an open item of the customer. The link rows are negative and their digest is the detail_digest of the journal document. A credit note does not clear against the invoice; the caller does that through the clearing domain.
5. **Reversal.** A mirror AR_CREDIT through the finance reversal, mirror rows with the opposite sign (the caps are restored), the credit open item cleared against its mirror. ORDER.CREDIT_NOTE_NOT_FOUND, ORDER.CREDIT_NOTE_ALREADY_REVERSED.
6. **Order of reversal.** `sales-invoices:reverse` is refused with ORDER.INVOICE_HAS_CREDIT_NOTES and `sales-returns:reverse` with ORDER.RETURN_CREDITED while a credit note that is not reversed stands. A credit against a reversed invoice is ORDER.INVOICE_REVERSED.
7. **Not built.** Purchase credit notes, the reads, the credited measure of the order progress, a credit across several invoices.

### 13.2ab Reversal of sales invoices (F-IMPL-56, 2026-11-19)

PROPOSED, written down so that spec and code agree. It builds on 13.2aa (11, 6.4, 6.3, 6.8).

1. **Built.** `sales-invoices:reverse` (`sales.invoice`): `sales_invoice_id`, `reason_code` (CORRECTION or ERROR), optional `posting_date` that defaults to the posting date of the invoice. Migrations 0043 and 0044.
2. **Effect.** The journal document is reversed through the finance reversal: a mirror AR_INVOICE (origin ORDER, system generated), the open item of the receivable cleared against its mirror, the tax rows mirrored. The mirror link rows (kind REVERSAL, negative quantities and amounts, same references) are inserted in the same transaction and their digest is the detail_digest of the mirror journal document. The invoiced quantity of the order line and of the delivery line is restored.
3. **Refusals.** REVERSAL.HAS_CLEARED_LINES if the receivable is cleared otherwise, ORDER.INVOICE_HAS_CREDIT_NOTES while a credit note is not reversed, REVERSAL.ALREADY_REVERSED, REVERSAL.TYPE_NOT_REVERSIBLE for a mirror or a credit note. `journal-documents:reverse` rejects the journal by its origin.
4. **Delivery protection.** `sales-deliveries:reverse` is refused with ORDER.DELIVERY_INVOICED while an invoice that is not reversed names a line of the delivery, and when the delivered quantity of a DELIVERED line would fall below the invoiced quantity.
5. **Found.** The clearing role could not insert the tax rows of a mirror, so no taxed document with an open item could be reversed; fixed by migration 0044.
6. **Not built.** Credit notes, purchase invoices and matching, the reads.

### 13.2aa Sales invoices from orders (F-IMPL-55, 2026-11-19)

PROPOSED, written down so that spec and code agree. It is the first slice of invoicing in 11 (6.4, 6.9, 4.3, 4.4) and builds on 13.2w.

1. **Built.** `sales-invoices:create` (`sales.invoice`), migration 0042. A request has the company, the invoice date, optional posting date and due date, and lines `{line_ref, sales_order_id, sales_order_line_no, quantity, unit_code, tax_code_id, delivery_line_refs, unit_price, discount_pct}`. The mode is the company setting in force: CORE_BUILDS takes the quantity (default what is open to invoice) and the price from the order and refuses a supplied price; APP_SUPPLIES needs the quantity, the price and the discount, and for a goods line with policy DELIVERED the delivery lines.
2. **One transaction.** The order rows are locked first, the open quantity is computed under the lock (DELIVERED: delivered less invoiced, ORDERED: ordered plus over tolerance less invoiced), then the pipeline of 06 posts an `AR_INVOICE` with origin ORDER: a revenue line per invoice line (account by the REVENUE determination, tax from the tax class, origin, destination and tax point of the order line), the tax lines the pipeline derives, and the receivable (AR_CONTROL) as the balance, an open item with the customer and the due date. The link records are written in the same transaction and their digest is the detail_digest of the journal document.
3. **Rules.** The orders of one invoice share customer, currency and payment terms; a restricted customer is refused; a cancelled order or line is refused; a dropship line is not built. The tax point is the delivery date of a goods line with a named delivery line, else the invoice date. A named delivery line gives at most its own quantity less what invoices take of it. The due date defaults to the invoice date when the order has no payment terms.
4. **Price lock and the other rules of 4.4.** The unit price and the discount of a sales order line cannot change once an invoice line names it (ORDER.PRICE_LOCKED_INVOICED); a quantity cannot fall below the larger of delivered and invoiced; the tax geography is locked by the first invoice; a line with invoices is short-closed, not cancelled (ORDER.LINE_HAS_PROGRESS).
   **Pre-invoicing** is the policy ORDERED of the order line (fixed at creation, both modes). A line with ORDERED is invoiced without delivery up to the ordered quantity plus the over tolerance; the default quantity is the ordered less the invoiced, the tolerance is only the ceiling. A line with DELIVERED defaults to the delivered less the invoiced.
5. **Not built.** The reversal, credit notes, the protection of a delivery against reversal while an invoice names it, dropship, intercompany, purchase invoices and matching, GR/IR, the reads.

### 13.2z Reversal of returns (F-IMPL-54, 2026-11-19)

PROPOSED, written down so that spec and code agree. It builds on 13.2x and 13.2y (11, 5.6).

1. **Built.** `sales-returns:reverse` (`sales.return`) and `purchase-returns:reverse` (`purchase.return`): `return_id`, `reason_code` (CORRECTION or ERROR), optional `posting_date` that defaults to the return date. No migration.
2. **Effect.** A mirror return as the next node of the FULFILMENT chain (negative base quantities, reason code, id of the original), the reversal of its STOCK_RETURN document and journal by the stock command, the original return reversed. The returned quantity of the delivery or receipt line is restored, and the whole quantity can be returned again at the original cost.
3. **Refusals.** ORDER.RETURN_NOT_FOUND, ORDER.RETURN_ALREADY_REVERSED, REVERSAL.TYPE_NOT_REVERSIBLE for a mirror, INVENTORY.RECEIPT_CONSUMED if the returned goods are gone, REVERSAL.HAS_CLEARED_LINES if the GR/IR debit is cleared otherwise.
4. **Not built.** ORDER.RETURN_CREDITED (credit notes do not exist yet) and the dropship pair.

### 13.2y Returns of delivered and received goods (F-IMPL-53, 2026-11-19)

PROPOSED, written down so that spec and code agree. It builds on 13.2w and 13.2x (11, 5.4, 5.5; 10, 5.3).

1. **Built.** `sales-returns:post` (`sales.return`) and `purchase-returns:post` (`purchase.return`), migration 0041. A request has the company, the return date and lines of `{line_ref, delivery (or receipt), line number, quantity, unit_code, reason_code, disposition, location_id}`. One transaction in the lock order of 11, 9.
2. **Lines.** A line names a goods line of a posted delivery or receipt that is not a reversal; the lines of one return belong to one customer or supplier, a restricted partner is refused, one line for each delivery or receipt line. A return can exceed neither the delivered or received quantity nor what is already returned (`ORDER.RETURN_EXCEEDS_DELIVERED`), computed under the order lock. The goods go to the warehouse and location of the original line.
3. **Value.** The stock moves at the value of the original movement in proportion to the returned quantity; the return that takes the last of the quantity takes the rest of the value. A sales return is a `RETURN_IN` and debits inventory against COGS, a purchase return is a `RETURN_OUT` and debits GR/IR against inventory. A purchase return of goods that are gone is refused with INVENTORY.RECEIPT_CONSUMED. The movements name the original movement (`valuation_ref_*`).
4. **Chain.** A return is a node of the FULFILMENT chain; its row hash is the detail_digest of the STOCK_RETURN document. The delivery or receipt cannot be reversed while a return that is not reversed names it.
5. **Not built.** The reversal of a return, dispositions other than AVAILABLE (QUARANTINE and BLOCKED on sales returns since 13.2df), service lines, tracking, dropship returns, migrated documents, FIFO, return credit notes, the clearing of the GR/IR debit against the receipt credit.

### 13.2x Reversal of stock documents, deliveries and receipts (F-IMPL-52, 2026-11-19)

PROPOSED, written down so that spec and code agree. It builds on 13.2v and 13.2w (10, 5.5, 6.2; 11, 6.8).

1. **Built.** `stock-documents:reverse` (`stock.reverse`), `sales-deliveries:reverse` (`sales.deliver`) and `purchase-receipts:reverse` (`purchase.receive`), migration 0040. A request has the company, the document, a `reason_code` (CORRECTION or ERROR) and an optional `reversal_date` that defaults to the date of the original and is never moved.
2. **Stock mirror.** One movement per movement of the original, same type, opposite sign, original value, `reversal_of_line_no`; the document is STOCK_REVERSAL (series key `STOCK_DOC_REVERSAL`), links to the original and the original gets status reversed. The journal is the mirror of the original journal (type STOCK_REVERSAL, origin STOCK, its detail_digest the stock row hash); a GR/IR open item is cleared against its mirror in the same transaction.
3. **Consumption.** A mirror that takes stock out is refused with INVENTORY.RECEIPT_CONSUMED if the quantity or the value of the cost key, or the quantity of the stock key, would turn negative, or if a quantity of zero would keep a value. A mirror that brings stock in is always possible. Nothing is written by a refusal.
4. **Owning commands.** `stock-documents:reverse` rejects documents with a detail_digest (deliveries and receipts), mirrors and every other type than RECEIPT, ISSUE and ADJUSTMENT with REVERSAL.TYPE_NOT_REVERSIBLE; the journal command rejects the journal by its origin.
5. **Fulfilment mirror.** A delivery or receipt is reversed as a new node of the FULFILMENT chain: negative quantities and values, the id of the original, the reason code, the mirror stock document by id. The order lines are open again by the reversed quantity. The documents of services only have no stock document and no journal.
6. **Not built.** The refusals that need invoices and returns (ORDER.DELIVERY_INVOICED, ORDER.DELIVERY_RETURNED, ORDER.RECEIPT_INVOICED), receipts covered by a supplier invoice, FIFO layers, tracking and negative stock.

### 13.2w Fulfilment of orders on the stock ledger (F-IMPL-51, 2026-11-19)

PROPOSED, written down so that spec and code agree. It is the second slice of 11 (5.1, 5.2, 5.5, 6.3, 7.1) and builds on 13.2v.

1. **Built.** `sales-deliveries:post` (`sales.deliver`) and `purchase-receipts:post` (`purchase.receive`), migration 0039. A request has the company, the date and lines of `{line_ref, order, order line, quantity, unit_code, warehouse_id, location_id}`. One transaction in the lock order of 11, 9: the order rows, the item rows, the counters, the LEDGER and STOCK heads, then the FULFILMENT head.
2. **Lines.** The orders of one document have one customer or supplier and are open, the lines are open, a restricted partner is refused. The base quantity follows 10, 3.4, the limit is the ordered quantity plus the over tolerance less what is done, computed under the order lock and with two lines of one order line added (`ORDER.OVER_DELIVERY`, also for receipts). A goods line is one movement of the stock document (ISSUE at cost for a delivery, RECEIPT at the share of the net amount of the order line for a receipt), a service line has none, and a document of service lines only has no stock document.
3. **Chain.** A delivery or a receipt is a node of the FULFILMENT chain (`FulfilmentHash2`: the header block, the digest of the lines, the stock document by id). The `detail_digest` of the stock document is the row hash of the node. The stock document and the journal are those of 13.2v, with the command name of the fulfilment command.
4. **Progress.** `sales-orders:get` and `purchase-orders:get` take the include `progress`: per line the ordered, fulfilled and open base quantity, the limit and the status. The open quantity is the ordered less the fulfilled, never below zero, over tolerance not counted, zero for a line that is not open.
5. **Order rules now enforced (4.4).** A quantity cannot fall below what is delivered or received (`ORDER.QUANTITY_BELOW_PROGRESS`), the warehouse of a line is fixed after its first delivery or receipt, and a line or an order with a delivery or receipt is short-closed and not cancelled (`ORDER.LINE_HAS_PROGRESS`). The rules that need invoices (price lock, tax geography, match mode) wait for them.
6. **Not built.** Tracking, reservations and CONSUME, the coverage of a receipt by an earlier supplier invoice, dropship, intercompany, reversal of a delivery or receipt, foreign-currency orders, the reads of deliveries and receipts, `open-orders:query`, and the verification of the FULFILMENT and STOCK chains by `chains:verify`.

### 13.2v The stock ledger (F-IMPL-50, 2026-11-19)

PROPOSED, written down so that spec and code agree. It is the third slice of 10 (4, 5.2, 6.2, 7) and the base of the fulfilment of 11.

1. **Built.** `stock-documents:post` (`stock.post`) for RECEIPT, ISSUE and ADJUSTMENT, `stock-documents:get` (include `movements`), `:list` and `stock-balances:query` (`read.inventory`), migration 0038, role `cmd_stock`. One transaction: the item rows of 6.4 locked in item order, the counters, the LEDGER and then the STOCK head, the period in share mode, then the documents, the chain and the events (`stock.document_posted`, `stock.balance_changed` per stock key, `ledger.document_posted` for the journal).
2. **Valuation.** Moving average (5.2): a receipt adds quantity and value, an issue takes `ROUND(value × issued / quantity)` and the issue of the whole quantity takes the whole value, an adjustment in is valued at the average (`COMPUTED`) or at a supplied unit price (`SUPPLIED`; with no stock and no price `INVENTORY.VALUE_REQUIRED`). A price is not accepted on an issue. A receipt with no price is quantity-only, needs a reason and has no journal. A count (`TO_COUNTED`) compares `expected_book_quantity` with the stock key balance (`INVENTORY.BOOK_QUANTITY_CHANGED`) and posts the difference, none for a difference of zero.
3. **Journal (7).** A system document of the stock type with origin STOCK, debit and credit lines per valued movement through the account determination of 3.9 (`INVENTORY.ACCOUNT_DETERMINATION_MISSING`): receipt INVENTORY against GR_IR, issue COGS (or ADJUSTMENT_LOSS for a loss reason) against INVENTORY, adjustment in INVENTORY against ADJUSTMENT_GAIN, out ADJUSTMENT_LOSS against INVENTORY. The journal binds the stock document: its `detail_digest` is the stock row hash. `journal-documents:reverse` rejects it.
4. **Numbers.** The stock document takes the series assigned to the key `STOCK_DOC_RECEIPT`, `STOCK_DOC_ISSUE` or `STOCK_DOC_ADJUSTMENT`, its journal the series assigned to its document type.
5. **Not built.** FIFO and layers, tracking, status changes, transfers, returns, cost adjustments, landed costs, reversal, reservations, negative stock, locations other than STANDARD, foreign-currency prices, the dimension defaults, the cost scope WAREHOUSE and the verification of the STOCK chain by `chains:verify`. Each is refused with its `LIMIT.STOCK_*` code or is absent from the contract.

### 13.2u The orders without fulfilment (F-IMPL-49, 2026-11-18)

PROPOSED, written down so that spec and code agree. It is the first slice of 11 (4 and 6.1 to 6.2): the orders and their amendments, with nothing delivered, received or invoiced.

1. **Built.** `sales-orders` and `purchase-orders` with `:create`, `:change`, `:add-line`, `:close-line`, `:cancel`, `:change-line-dates` (permission `sales.order` or `purchase.order`) and `:get` and `:list` (`read.orders`), and `company-order-settings:create-version` (`write.config`). Migration 0037, role `cmd_order`. Each command locks the order row, checks `expected_version`, writes `order_change_log` and `order_event` and the outbox event of 15, 6 (`order.created`, `order.changed`, `order.line_closed`, `order.cancelled`, `order.date_changed`) in its transaction, and raises `row_version` once.
2. **Request.** `fields` (the header, with `company_id`) and `lines` (dictionaries). A line takes the fields of 6.2; `confirmed_date` on create or add-line is `ORDER.CONFIRMED_DATE_ON_CREATE`. `:change` takes header fields and `lines` of `{line_no, fields}`, `:close-line` a `line_no` and a `reason_code`, `:cancel` a `reason_code` and an optional `line_no` (none cancels the order), `:change-line-dates` lines of `{line_no, fields}` with `requested_date` and `confirmed_date` (the latter needs `order.promise`, dates 1900 to 2200, `ORDER.DATE_INVALID`).
3. **Derived by the core.** Base quantity through the unit conversion of 10, 3.4 (`INVENTORY.UNIT_CONVERSION_MISSING`, `INVENTORY.QUANTITY_SCALE_EXCEEDED`), net amount at the scale of the order currency, the defaults of the line (fulfilment type and invoice policy by item type, tolerances and match mode from the settings in force at the order date, the tax class of the item, the origin country from the warehouse, the company or the supplier). `destination_country` must be given on a sales line until the address snapshot exists.
4. **Checks.** The partner has an ACTIVE relation of the right kind in the company and is not restricted (`MASTER.PARTNER_RESTRICTED`), the currency is enabled, the item is active, not blocked and activated in the company, a stock sales line is a goods item with a warehouse of the company, a purchase line of a goods item has a receiving warehouse, TWO_WAY on a stock item needs `allow_invoice_before_receipt`. An order or line that is not open is `ORDER.ORDER_NOT_OPEN` or `ORDER.LINE_NOT_OPEN`. An order with no open line is CLOSED when a line was closed and CANCELLED when every line was cancelled.
5. **Not built.** The rules that need progress (the floor of a quantity, the lock of price, warehouse, geography and match mode, the cancel of a part), address snapshots, reservations, dropship, intercompany and migrated orders, and 5 to 8 (deliveries, receipts, returns, invoices, GR/IR and the other reads). A dropship line is `LIMIT.ORDER_DROPSHIP_NOT_BUILT`.

### 13.2t The account determination of inventory and order events (F-IMPL-48, 2026-11-18)

PROPOSED, written down so that spec and code agree. It is the second slice of 10 and builds 3.9 on the pattern of the tax determination rules (8.4).

1. **Built.** `account-determinations:create` (a new determination of a company) and `:create-version` (a later version of one), permission `write.config`, and `account-determinations:list` (`read.config`, filters on company, role, the four keys and the determination id, all versions). Migration 0036. The stock and order commands resolve through `AccountDeterminationResolver`.
2. **A version.** Role (the fifteen roles of 3.9), the keys item group, warehouse, partner and item (null means any), `valid_from`, `valid_to`, `priority` (0 or more) and the account. Versions are insert-only. A version needs a `valid_from` after the latest of its determination (`CONFIG.VALID_FROM_NOT_LATER`) and holds until its `valid_to` or the day before the next version starts.
3. **Rules built.** The account has the open-item mode of the role: GL_OPEN_ITEM for `GR_IR` and `DROPSHIP_CLEARING`, CONTROL for `AR_CONTROL` and `AP_CONTROL`, NONE for the others (`CONFIG.ROLE_ACCOUNT_RULE_VIOLATED`, rule OPEN_ITEM_MODE). The keys and the account must exist, and a warehouse belongs to the company. Equal role, keys and priority over an overlapping time are `CONFIG.OVERLAPPING_RULE`.
4. **Resolution.** The versions that hold at the posting date and whose keys are null or equal; the most specific key set first, then the lowest priority number, then the lowest determination id. `DROPSHIP_CLEARING` falls back to the rules of `GR_IR` when it has none (11, 5.3). No match is the caller's `INVENTORY.ACCOUNT_DETERMINATION_MISSING`.
5. **Not built.** Company readiness (11.3) does not yet check that a role has a catch-all rule, and the account and determination id are not yet stored on a journal line (no stock journal exists). `item_tracking`, the stock ledger, reservations, landed costs and the stock reads are the next slices of 10.

### 13.2s The master data of items and warehouses (F-IMPL-47, 2026-11-18)

PROPOSED, written down so that spec and code agree. It is the first slice of 10 and builds the tables of 10, 3.1 to 3.7 on the generic master commands of 11.1.

1. **Built.** `item-groups`, `items`, `item-unit-conversions`, `unit-conversions`, `warehouses`, `warehouse-locations`, `item-companies` and `item-warehouses`, each with `:create`, `:update`, `:deactivate` and `:reactivate` (permission `write.config`) and `:get` and `:list` (`read.config`), and `units:list` for the global unit codes (migration 0035). The log is `master_change_log` and the events are `master.*`, as for every master table.
2. **Addressing.** A row is addressed by `id`: `{id, expected_version, fields}` for an update, `{id, expected_version, reason_code}` for a deactivation. item_company, item_warehouse and item_unit_conversion keep the business key of 10 as a unique key and have a surrogate id.
3. **Rules built.** Unique codes (`CONFIG.DUPLICATE_CODE`): item no, group code, warehouse code per company, location code per warehouse, one item company per company and item, one item warehouse, one conversion per item and unit, and one general conversion per pair of units, the inverse counting as the same pair. Units must exist and a general conversion joins units of one dimension. A service or non-stock item has tracking mode NONE, and only a lot has an expiry date. `quantity_scale` is 0 to 6. The base unit of an item converts with factor 1 and has no row. A default warehouse of an item company is an active warehouse of its company. Deactivation is `CONFIG.REFERENCED` while an active row refers to the row.
4. **Not built.** The locks of 10 (item type, unit, scale and tracking, valuation method, location type) wait for the first stock movement. `item_tracking`, `account_determination`, the stock ledger, valuation, reservations, landed costs and the stock reads are the next slices of 10. 11 is not started.
5. **Reads.** `{resource}:list` returns the active rows by default, `include_inactive` all of them (09, Q12), and takes a `filter` of equal-to on the columns the resource names (`READ.INVALID_FILTER` otherwise), `limit` and a cursor. `{resource}:get` finds a row whatever its active flag.

### 13.2r The second slice of the migration batch (F-IMPL-46, 2026-11-18)

PROPOSED, written down so that spec and code agree. It completes 13.2q's list of what 13 leaves open for the first slice (F-IMPL-44).

1. **Built (13).** `migration-batches:rollback` and `:approve` (permission `migration.commit`), the four-eyes columns of 3.1 (migration 0034), and the reads `migration-batches:get`, `:list` and `migration-records:list` (permission `read.audit`).
2. **Rollback.** Only in COMMITTING with a chunk DONE, or COMMITTED, and only while the company is DRAFT (`MIGRATION.ROLLBACK_NOT_ALLOWED`, `MIGRATION.COMPANY_NOT_DRAFT`). Every document of the batch that is still posted is reversed in reverse chain order: the mirror keeps the type, has the reason `CORRECTION`, the origin `MIGRATION` and the batch id, and the original is marked reversed. The open items of an original and of its mirror are cleared against each other by a clearing of method `REVERSAL` (03, 5.7), so no pair of open items stays behind. Each document is one transaction of the clearing role; a repeated call resumes, and the last transaction sets ROLLED_BACK, which frees the company. A document that cannot be reversed is `MIGRATION.ROLLBACK_FAILED` with the document and the failure code. The rows of `migration_commit_chunk` are kept.
3. **Four-eyes (Q13).** In a PRODUCTION tenant `commit` and `seal` by one identity only record the request (`commit_requested_by`, `seal_requested_by`) and return the batch with `pending_approval` = COMMIT or SEAL. A repeated request keeps the first requester. `approve` by another identity with `migration.commit` carries out the request: the commit from RECONCILED, the seal from COMMITTED. The same identity is `MIGRATION.APPROVER_NOT_DISTINCT`, no request is `MIGRATION.NO_PENDING_REQUEST`. A change of a record or a total takes the batch back to OPEN and clears the commit request. A commit that has begun resumes without a new approval. REHEARSAL and TEST tenants commit and seal with one identity. The database refuses an approver equal to the requester.
4. **Reads.** `migration-batches:get` returns the batch with its four-eyes marks, the latest declared total per kind and key, the reconciliation runs with their checks, the chunks and the counts. `migration-records:list` takes `batch_id`, `record_type`, `status` and `include_superseded`, in `record_no` order with a cursor.
5. **Not built from 13.** History (the HISTORY chunk, `fiscal-years:open-history`, the CLOSING documents, the history guards and the seal variant of year close), `legacy_id_map`, `legacy_tax_summary`, stock, orders and fulfilment, VALIDATE mode, and the lists of control totals, reconciliations and chunks as resources of their own.

### 13.2q The second slice of the read APIs (F-IMPL-45, 2026-11-18)

PROPOSED, written down so that spec and code agree. It completes 13.2i, point 6, for the reads of personal data. F-IMPL-40 to F-IMPL-44 are in `db/README.md` and have no paragraph here yet.

1. **Built (09).** `aging:query` (4.5), `documents:get-context` (4.7), `chains:status` (4.9), `audit-events:query` (4.8), `read-access-log:list` (5.2), `business-partners:get` and `:list` (3, 5), with migration 0033 (`read_access_log`, 5.2). Permissions as in 2.3: `read.ledger` for the first two, `read.audit` for the next three, `read.config` for the partner reads, `read.pii` and `read.legal_snapshot` for the personal data.
2. **The read log.** The read role inserts the rows in the transaction of the read, so no response is returned without its row, and a read writes no outbox event (A6). The table has no UPDATE, and DELETE only for `cmd_retention`. Rows: one per partner and field group; the groups returned by a partner read are `PII_IDENTITY` (legal name, trade name, registration id), `PII_ADDRESS` (address, country) and `PII_CONTACT` (email, phone, contact person, electronic address, written only when one of them is returned). 09, 5.2 names the groups and not their fields. A list writes its rows with `result_position`, a get with none. The legal snapshot of a document with a partner writes one `LEGAL_SNAPSHOT` row with `document_id`.
3. **Omission.** A caller without `read.pii` gets the partner without personal data and `pii_omitted`; without `read.legal_snapshot` the context leaves the snapshot out and names it in `omitted` (4.7). Neither writes a row.
4. **Restricted partners.** 09, 2.5 and 12, 5.3 reject a read of a RESTRICTED partner "without a statutory purpose" and 09 gives no list of purposes (Q5). The built rule: `get` with `include_pii` is `READ.PARTNER_RESTRICTED` unless `purpose_code` is `STATUTORY`; a list returns the restricted partner without personal data and logs nothing for it.
5. **Aging.** One company, the buckets are days past the basis date with the boundaries as the last day of a bucket (`[0, 30, 60, 90]` give `<=0`, `1-30`, `31-60`, `61-90`, `>90`), 1 to 12 boundaries in rising order (`SCHEMA.INVALID_VALUE`). An item without the date of the basis counts in the first bucket. Group keys `partner_id`, `account_id` and `currency`; `company_id` waits for the cross-company reads.
6. **The audit view.** The view is `outbox_event` where `is_audit`, in position order, with the cursor on the position. Q11 asks for a time range, actor or entity filter; the built rule is: at least one of `from`/`to`, `actor`, `entity_type` and `correlation_id`, else `READ.INVALID_FILTER`. `detail` is the `chain_ref` of the event, `include=detail` is not built. The view type of an event comes from `AuditViewTypes` (the table of 4.8); an audit event with no row there has none.
7. **The context.** `include` is a list of `lines`, `open_items`, `reversal`, `clearings`, `changes`, `origin`, `integrity`, `legal_snapshot`; none means all, another name is `READ.INVALID_FILTER`. `origin` finds the `command_log` row by the idempotency key of the document. `integrity` returns the first anchor at or after the `chain_seq` of the LEDGER chain of the document. Not built: `tax`, `dimensions`, `intercompany`, `revaluation`, `vat`.
8. **Not built from 09.** `business-partners:search` and the `contains` operator, extensions (2.4.2), company access beyond the tenant, several companies and groups, `read.cross_company`, the other lists of section 3, `vat-positions:get`, `ic-reconciliations:query`, the calendar helpers, the daily `access.summary` job, the setting `read_log_retention_days` and the purge of the log, the outbox jobs, export, anonymisation and tenant deletion.

### 13.2p The VAT content of the DK package (F-IMPL-39, 2026-11-12)

PROPOSED, written down so that spec and code agree. `CountryPackageApplier` and the platform command `package apply-vat` apply the VAT content of a package in the format of 18, 4 (a directory with `package.json` and `core/*.json`, here `country-packages/DK` 0.4.1) to one company, through the command handlers of 07 with the actor `platform-cli`. **Content applied:** the tax classes of `EU_VAT` (once per tenant), the return boxes (once per tenant and country), the accounts that the VAT content names (7680, 7700, 7720, 7740 and 7840 of the standard chart, created only when the company has no account of that number), the VAT registration, the four deduction keys and the initial rates that the inputs give, the tax codes of the chosen business type with their first version and box mapping, the determination rules whose default code is applied with the alternatives that are applied, the number series assignment of VAT_SETTLE (to the general ledger series GL-JRN that the company already has: without such a series the apply is refused with `PACKAGE.REFERENCE_UNRESOLVED`, a platform code) and the role VAT_SETTLEMENT of the registration. **Inputs (18, 4.3):** `vat_id`, `filing_frequency`, `ec_list_frequency`, `correction_method`, `vat_profile` 1 to 4 (the codes whose `profiles` hold it), `include_special_codes` (profile 5), the four optional rates, `first_fiscal_year_start` (the `valid_from` of the registration and the rates) and the local currency. **Create-only (18, 7):** a command that answers `CONFIG.DUPLICATE_CODE`, `CONFIG.OVERLAPPING_RULE` or `CONFIG.VALID_FROM_NOT_LATER` is an object that exists and is `SKIPPED_EXISTS`; a rule whose default code is not applied is `SKIPPED_NOT_SELECTED`; the role is skipped when the registration has a VAT_SETTLEMENT assignment, because a second one would be a new version. The idempotency keys are built from the company, the package version, a digest of the inputs and the item id, so the same apply again is a replay. **Gate (18, 6):** a package whose state is not RELEASED is `PACKAGE.NOT_RELEASED` for a PRODUCTION tenant (a platform code, not in 06). `PACKAGE.COUNTRY_MISMATCH`, `PACKAGE.NOT_FOUND` and `PACKAGE.INPUT_INVALID` refuse the others. **Found by the first apply:** the core requires an EN 16931 category for a reverse-charge code and 28 reverse-charge codes of the package had none (F-DK-25), so the package is 0.4.1 with the category AE on them. **The record (migration 0028, 18, 7.1):** every apply writes one row in `applied_config_package` (package, version, state, a digest of `package.json` and the core files, the digest of the inputs, the packages read besides it, the counts) and one row per item in `applied_config_package_item` with the action and the id of the object where the command returned one; both are insert-only. `package list-applied` shows them. A second apply writes its own record, with nothing created. **Not built:** the signed archive and the signature (ADR-217), VALIDATE mode, `config-packages:diff`, the policy file, `requires` resolution (only the tax classes of `EU_VAT` are read), and the rest of the DK core content (the standard chart as a whole, number series, retention, payment terms, company settings), which the in-code package `dk-minimal` still covers for the first slice.

### 13.2o EC list, OSS, tax evidence and preview (F-IMPL-38, 2026-11-12)

PROPOSED, written down so that spec and code agree. It completes 13.2n: `vat-returns:prepare` now builds EC_LIST, OSS and IOSS, `LIMIT.RETURN_TYPE_NOT_BUILT` is gone, `vat-returns:preview` and `vat-returns:list` exist. **EC list.** A registration of the scheme STANDARD with `ec_list_frequency` files it; the VAT periods of an EC list are built from `ec_list_frequency`, not from `filing_frequency` (08, 4.2). Without the frequency the request is `SCHEMA.INVALID_VALUE`. Selection as for a standard return (13.2n) with the tax lines whose version has an `ec_list_category`; a line is reported once per registration and return type, so one tax line can be in a standard return and in an EC list. One row per partner, country (the destination country of the tax line) and category, with the lines counted; amounts are the negated sums of the VAT amounts, so a sale is positive and a credit note nets it (the amounts are signed as posted and a supply is a credit). The partner of a tax line is the partner of the open item lines of its document (a tax line has no partner of its own): a document with none, or with more than one, is `VAT.PARTNER_MISSING` and no list is made. `partner_vat_id` is the VAT id of the partner registration in the country at the latest tax date of the row, null if there is none. An EC list is not settled. **OSS and IOSS.** One row per consumption country (destination country), rate and kind of supply, amounts as above. A line whose version has no `supply_kind` is `VAT.SUPPLY_KIND_MISSING`. Settlement is the one of 13.2n: the tax lines of the return per VAT account. **Tax evidence.** `journal_line_tax_evidence` (migration 0027) is added with `journal-documents:change-open-fields`: entity type TAX_EVIDENCE, `line_no` the tax line, `sub_key` the `evidence_no`, field `evidence_type`, `reference`, `evidence_date` or `note`, `expected_old_value` null, `new_value` given. A new row needs its type and its reference and has the next number of the line (`SCHEMA.INVALID_VALUE` otherwise, the numbers of one command are consecutive). A change of a row that exists is `LOCK.FIELD_LOCKED_L1`, the correction is the next row. A line that is not a tax line is `DOCUMENT.TAX_LINE_NOT_FOUND`. A command that has TAX_EVIDENCE changes only is not stopped by the period status, a command that mixes them with other changes follows the rules of the period for all. The `change_log` takes the period status HARD_CLOSED for TAX_EVIDENCE only. Each row has its `vat.evidence_added` audit event besides `ledger.line_changed`. **Evidence warning.** `vat-returns:prepare` and `:preview` return `VAT.EVIDENCE_MISSING` as a warning per selected tax line whose version has an `evidence_required_type` without an evidence row of that type. **Preview.** `vat-returns:preview` does everything of `:prepare` in a transaction that is rolled back: the idempotency key is not used, nothing is stored, no chain number or event is written, and the checks (period, previous return, correction method) are those of the real preparation. **List.** `vat-returns:list` (`vat.read`) returns the headers by optional registration, return type and fiscal year, in chain order, at most 500. **Not built:** `vat-positions:get`, the legacy tax summary of a migration, a reporting-currency conversion of an OSS return (the return currency is the local or the reporting currency, 13.2l).

### 13.2n VAT returns and settlement (F-IMPL-37, 2026-11-12)

PROPOSED, written down so that spec and code agree. **Commands.** `vat-returns:prepare` (`vat.prepare`), `:record-filing` (`vat.file`), `:settle` and `:reverse-settlement` (`vat.settle`) and `:get` (`vat.read`, a name of the implementation: 08, 7.4 names no permission). They run as the posting role. The codes `VAT.RETURN_NOT_FOUND`, `VAT.PERIOD_NOT_FOUND` and `VAT.NOTHING_TO_SETTLE` are added to the list of 08, 7 and `LIMIT.RETURN_TYPE_NOT_BUILT` stands for the types that are not built. **Built:** the return type STANDARD. `EC_LIST`, `OSS` and `IOSS` are `LIMIT.RETURN_TYPE_NOT_BUILT`, the legacy tax summary of a migration, the evidence warning, `vat-returns:preview`, `:list` and `vat-positions:get` are not built. **The VAT period.** The payload names the registration only, so the company is the one of the registration. A VAT period is a run of regular fiscal periods of the fiscal year in the number of the filing frequency, counted from period 1, so a short year gives a shorter last period. Special periods are not looked at: the lines are selected by `tax_date`, and the status check (every regular period is SOFT_CLOSED or HARD_CLOSED, `VAT.PERIOD_NOT_COMPLETE`) is made after the head is locked. The previous VAT period of P4 is the one before in the fiscal year, or the last one of the year before if that year exists; it is skipped when the registration was not valid in it. A fiscal year without regular periods or a VAT period number beyond the last is `VAT.PERIOD_NOT_FOUND`. **Selection and boxes.** The tax lines of the codes of the registration with `tax_date` up to the period end that no current snapshot of the registration and return type holds. A tax line is on the COUNTER side if its account is the `reverse_charge_account_id` of its version, else on the PRIMARY side. A box row sums sign times the VAT amount of the lines that the version maps to the box, base and tax by amount kind, and counts the lines (a line once, even if two mappings of it hit one box). A line whose version maps to no box is in the tax lines of the snapshot and in no row. **Corrections.** The first preparation of a period is an ORIGINAL. Under ADJUST_NEXT another one is `VAT.ALREADY_PREPARED`. Under SUPPLEMENTARY it is a new SUPPLEMENTARY with the lines not yet reported, as many times as needed, and nothing to report is `VAT.NOTHING_TO_REPORT`. Under REPLACEMENT it replaces the current snapshot of the period with the highest `return_seq` (the original or the last replacement), takes its lines and the lines not yet reported, makes the lines of the replaced one not current and sets `superseded_by_return_id`. **Hash.** `hash_version` 2, the body of 6.8 with the digest as a separate field. The digest is a SHA-256 over the count and the blocks of the result rows by `line_no`, then the count and the blocks of the tax lines in the order of `document_id` as the database sorts it and `line_no`. `chains:verify` verifies the VAT_RETURN chain (digest, row hash, links, gaps, head). The posting role moves the VAT_RETURN head besides the LEDGER head. **Settlement.** The new line type `VAT_SETTLEMENT` is the type of every line of a VAT_SETTLE document, and of no other document (trigger). The document has the transaction currency of the company, the rate 1 and the rate type DERIVED in every currency, `TC` equal to `LC`, the origin VAT, `detail_digest` of the snapshot, one line per VAT account with a non-zero difference in account id order and then the balancing line on the role VAT_SETTLEMENT of the registration. The amounts are the sums of the ledger amounts of the tax lines of the snapshot per account of the tax line. A replacement settles the difference to the nearest return along `replaces_return_id` with a settlement, or settles in full if there is none. Nothing to settle (a nil return, or a replacement that changes no account) is `VAT.NOTHING_TO_SETTLE` and posts nothing. A given posting date that is not postable is `VAT.SETTLEMENT_DATE_NOT_POSTABLE`, without a date the first postable date from the period end on (up to 400 days) is used. The series of VAT_SETTLE, its counter and the role must exist (`SERIES.NO_ASSIGNMENT`, `CONFIG.ROLE_NOT_ASSIGNED`). A superseded return that is not settled is `VAT.SUPERSEDED`. **Reversal.** `DocumentReverser` has a mode for the documents of another owner: the mirror keeps the type, is system generated and has the origin VAT. The reversal locks the return row, refuses a filed return (`VAT.ALREADY_FILED`), an unsettled one (`VAT.NOT_SETTLED`) and one with a settled successor (`VAT.SUPERSEDED`), clears `settled_document_id` and writes `vat.settlement_reversed`. A period error of the reversal date is `VAT.SETTLEMENT_DATE_NOT_POSTABLE`. **The role.** `VAT_SETTLEMENT` can now be assigned: it needs a registration of the company (`CONFIG.INVALID_REFERENCE`) and makes its account a `tax_account`, which accepts TAX and VAT_SETTLEMENT lines only. **Not built:** see the first paragraph, and the S column `is_current` is the only thing that changes in a tax line row of a snapshot.

### 13.2m Partial deduction (F-IMPL-36, 2026-11-12)

PROPOSED, written down so that spec and code agree. **Commands.** `vat-deduction-keys` (create, update, deactivate, reactivate) and `vat-deduction-rates:create-version`, all `write.config`. A key has a surrogate id besides the key of 8.6 and is addressed by it, so a rate version names the key by that id. A rate version is insert-only, starts after the latest one (`CONFIG.VALID_FROM_NOT_LATER`) and may have a rate of 0. `kind` of a key is fixed once a rate exists and a key cannot be deactivated while a version of an active code of its registration names it (`CONFIG.DEDUCTION_KEY_REFERENCED`). A tax code version that names a key needs an active key of the registration of its code (`CONFIG.DEDUCTION_KEY_UNKNOWN`), which replaces `LIMIT.DEDUCTION_KEY_NOT_BUILT`. **Posting.** The split of 19, 3.3 is built as written: share and cap per group of base lines (one tax line), the key rate read at the tax date (`TAX.DEDUCTION_RATE_NOT_FOUND`), `D` rounded and `N` the rest, the deductible amount of a line with a cap (`TAX.DEDUCTION_AMOUNT_REQUIRED`, `_NOT_ALLOWED`, `_EXCEEDS_LIMIT`: a supplied amount of another sign than the tax is above the limit). With a cap the supplied amounts of the lines of a group are summed. The stored share is 10 decimals, for a cap the ratio of `D` to `T`. **Lines.** The order is base lines, tax lines, the `TAX_NONDEDUCTIBLE` lines (per tax line, per base line that gets something), `TAX_ROUNDING`, `ROUNDING`. A `TAX_NONDEDUCTIBLE` line has the account, the typed and free dimensions and the text of its base line, no tax code, and is exempt from the tax code rule. `N` is allocated by the absolute base amounts, largest remainder at the scale of the transaction currency, ties to the first base line, and to the first one if all bases are 0. A tax line with `D` = 0 is posted (ADR-047). In a reverse-charge pair the output side is the full tax with share 100 and the split is on the input side. **Hash.** No new `hash_version`: the columns and the line type were part of `hash_version` 2 from the start. **Limit.** A base line on an account with open items that would get a non-deductible part is `LIMIT.PARTIAL_DEDUCTION_NOT_BUILT`, because the cost line would need an open item of its own. **Not built:** the year-end adjustment, capital goods, the order management rejection (`ORDER.PARTIAL_DEDUCTION_NOT_SUPPORTED`, there are no order commands yet), the readiness warning for a key without a rate, the reads of 19, 7.

### 13.2l VAT determination and tax lines (F-IMPL-35, 2026-11-11)

PROPOSED, written down so that spec and code agree. **Commands.** `partner-tax-registrations` (create, update, deactivate, reactivate) with `write.master`, because the registration is data of the partner: the row has a surrogate id besides the key of 9.4, a private person has no `vat_id` here (Q3), and the partner must not be anonymised. `tax-determination-rules:create` (a new rule, its first version) and `tax-determination-rules:create-version` with `write.config`: a version is insert-only, is written with its alternatives, and starts after the latest version of its rule (`CONFIG.VALID_FROM_NOT_LATER`). The version in force at a date is the latest one that started, unless its `valid_to` has passed. `CONFIG.OVERLAPPING_RULE`: step 3 of 8.4 is read as equal priority, **the same key values** (null equal to null) and an overlapping time, because two rules with different key values never match the same line. **Which lines are taxed.** A base line that names `tax_code_id`, or lies on an account with `tax_code_rule` MANDATORY. A line on an OPTIONAL account without a code is not taxed (if it were, every untaxed posting would need a rule). A code on a FORBIDDEN account is `TAX.CODE_NOT_PERMITTED`. The determination runs for a supplied code too: no matching rule is `TAX.NO_RULE_MATCHED`, and a supplied code that is not the determined one must be an alternative of the winning rule version, else `TAX.CODE_NOT_PERMITTED`. It posts with `is_override` and the warning `TAX.CODE_DIFFERS_FROM_DETERMINED`. **Dates.** The rules and the version of the code are those in force at the posting date, the EU membership, the status of the partner and the validity of the registration are read at the tax date (`valid_to` of a membership and of a registration counts as the last day). **Keys.** The transaction type is SALES for the AR types, PURCHASE for the AP types and none for the other types, so a rule with a transaction type never matches a JOURNAL. Origin and destination default by direction only for an AR or AP document with a partner (the partner country is the country of `business_partner_pii`), every other document names them (`TAX.ORIGIN_DESTINATION_REQUIRED`). `partner_vat_status` is stored only when the winning rule has that key. **Amounts.** The rounding mode and the tolerance are those of `company_setting_version` in force. Per document there is one tax line for the base lines with the same version, tax date, origin, destination, partner status, class, override and determined code, per line one for each base line. The tax is the base times the rate over 100, rounded half away from zero at the scale of the transaction currency. A supplied `tax_amount_tc` is given by every line of a group or by none, must be within the tolerance (`TAX.AMOUNT_OUT_OF_TOLERANCE`), and the difference (supplied minus computed) is a `TAX_ROUNDING` line on the account of the role of that name. The tax line holds the computed tax. A reverse-charge line takes no supplied tax. **Reverse charge.** The OUTPUT line on `vat_account_id` has the opposite sign of the base, the INPUT line on `reverse_charge_account_id` the sign of the base, both over the same base lines. **VAT amounts.** Only the rate type BOOKING: the VAT currency must be the local or the reporting currency of the company, `vat_rate` is the booking rate and `vat_rate_date` is null (`LIMIT.VAT_RATE_TYPE_NOT_BUILT`). **Partial deduction** is built in 13.2m. **Tax accounts.** A line on a `tax_account` that is not a TAX line is `ACCOUNT_RULE.TAX_ACCOUNT_DIRECT_POSTING` (checked at P4 and by a trigger). The document types of the settlement are added with the settlement. **Lines and reversal.** The lines are the base lines, the tax lines in the order of their groups (the OUTPUT side before the INPUT side), the `TAX_ROUNDING` line and the `ROUNDING` line. The mirror of a reversal copies the tax rows with the opposite amounts and keeps the tax date and the determination. The response shows the tax code of a line, not the whole tax row. **Not built:** the evidence rows (08, 5.3), the tax class of an item, the L2 change of tax data, the VAT checks of the readiness report, the return snapshots.

### 13.2k VAT configuration (F-IMPL-34, 2026-11-11)

PROPOSED, written down so that spec and code agree. The commands are `tax-classes`, `company-vat-registrations`, `tax-codes` and `tax-return-boxes` (create, update, deactivate, reactivate), and `tax-codes:create-version`, all under `write.config` (11.1). A return box is keyed by country, return type and code, so its commands name that key and not an id. (a) The status ACTIVE or INACTIVE of a registration (08, 4.1) is the flag `active`, like every other M table. (b) The country and the scheme of a registration are IAP once a tax code uses it (`CONFIG.IMMUTABLE_AFTER_POSTING`), and a registration cannot be deactivated while an active code uses it (`CONFIG.REFERENCED`). The type and the registration of a code are IAP **once the code has a version**, which is stricter than 8.3 (no posted line can refer to a code yet) and keeps a version consistent with the type it was checked against. A code needs an active registration of its own company. (c) A version is written with its boxes and is insert-only: it needs `valid_from` later than the latest one (`CONFIG.VALID_FROM_NOT_LATER`), and the end-version of 2.1 is a version with `valid_to`. `CONFIG.VALID_FROM_IN_CLOSED_PERIOD` is not checked, as for the role assignment (F-IMPL-16, e). The version has an own id, `tax_code_version_id`, because the tax line of 02, 7.1 stores one. (d) The rate of an exempt or zero-rated code is 0. `reverse_charge` is accepted for an INPUT code only, with its counter account (8.3 and 6.2 say the counter side belongs to such a code and do not say that an OUTPUT code cannot be reverse charge: this is a reading). An EN 16931 category is required for ZERO_RATED, EXEMPT and reverse-charge versions (8.3 also names intra-EU codes, which the core cannot tell apart). The VAT accounts are balance sheet accounts of the company. A box of a version must exist, active, for the country of the registration, and the counter side belongs to a reverse-charge version of an input code. A box that a version maps to is not deactivated (`CONFIG.REFERENCED`). (e) The first version that names an account makes it a `tax_account` (6.7 of 08): the database does it, with the rights of the migration role, because no command role may write that column. (f) `deductible_pct` and `deduction_cap` are stored. A share, a key or a cap on a code that is not INPUT is `CONFIG.DEDUCTION_ON_NON_INPUT_CODE`. A `deduction_key` answers `LIMIT.DEDUCTION_KEY_NOT_BUILT` until the keys of 8.6 exist. (g) `ref_country_eu_membership` exists and the dev seed has rows for its five countries, UNVERIFIED. (h) Not built: the determination rules and alternatives (8.4), the deduction keys and rates (8.6), the partner registrations (9.4, through the partner commands), the VAT checks of the readiness report (11.3), loading return boxes and codes from a package (11.4), and every use of a tax code by a posting.

### 13.2j Dimensions (F-IMPL-33, 2026-11-11)

PROPOSED, written down so that spec and code agree. The commands are `dimension-types:create`, `:update`, `:deactivate`, `:reactivate` and the same four for `dimension-values` (permission `write.master`), and `account-dimension-rules:create` and `:update` (permission `write.config`, 11.1). A rule has no `active` column in 6.2, so it has no deactivate. (a) The four standard types are created by a trigger on `platform.tenant`, so a tenant has them from its first row, and a type that a command creates is FREE. The kind, the standard role and, for a standard type, the code never change (`CONFIG.IMMUTABLE_AFTER_POSTING`). Deactivating a standard type answers `CONFIG.REFERENCED` with the reason `STANDARD_TYPE`: 07 says only that they cannot be deactivated. (b) A value is created for an active type only (`CONFIG.INVALID_REFERENCE`, reason `TYPE_INACTIVE`). Its parent must have the same type (`CONFIG.INVALID_REFERENCE`, reason `OTHER_TYPE`) and may not lead back to the value (`CONFIG.HIERARCHY_CYCLE`, a value as its own parent included). `dimension_type_id` is IAP: it cannot change once a line refers to the value. A `company_id` that restricts the value to a company is refused while lines of another company refer to it (`CONFIG.DIMENSION_COMPANY_MISMATCH`). Deactivating a value or a type changes no posted line: it stops new use (06, 5.2). (c) The row of `master_change_log` for a rule names the entity `account_id/dimension_type_id`: the company is the account's, and the key with it is longer than the 100 characters of the column. (d) `CONFIG.ROLE_ACCOUNT_RULE_VIOLATED` with the rule `MANDATORY_DIMENSION` is answered both ways for the roles that take no mandatory dimension (`RETAINED_EARNINGS`, `MIGRATION_CLEARING`, `HISTORY_RESULT`, 6.3): a MANDATORY rule on the account of such a role, and such a role for an account with a MANDATORY rule. The other side of 6.1, `revalue_flag` with mandatory rules (05, Q3), waits for the command that sets the flag. (e) Not built: the batch variants of 11.5, `dimension-values:upsert` by `legacy_ref`, and the dimension defaults of warehouses and item groups (10, ADR-102).

### 13.2i The partner master and the first master commands (F-IMPL-23, 2026-10-26)

Built: the tables `business_partner`, `business_partner_pii`, `partner_company_relation` and `payment_terms` (9.1 to 9.3, 9.6) and the commands `business-partners:create`, `:update`, `:deactivate`, `:reactivate` (permission `write.master`) and `payment-terms:create`, `:update`, `:deactivate`, `:reactivate` (`write.config`). Not built: `partner_tax_registration` (waits for tax), the bank accounts (9.5), the anonymisation and the writers of the S columns of the partner (12), batch variants, `legacy_ref` and `upsert`. Points that 11.1 leaves open and the first commands settle:
1. **One command for the partner and its dependents (11.1).** `create` takes the partner fields, the personal data (`legal_name` and `country_code` are required) and a list of relations. `update` takes the partner fields, optional personal data and a list of relation changes. All of it is one transaction with one `change_set_id`, and the `row_version` of the **partner** is the version of the whole command: it rises on every change of the partner, its personal data or a relation, and `expected_version` refers to it. The personal data row and each relation row also keep their own `row_version`. A relation change for a company without a row creates the row.
2. **Patch semantics.** A field that is present is set, null clears it where the field may be null (`SCHEMA.INVALID_VALUE` otherwise), an absent field stays. A field that does not change is not logged. A change that changes nothing is `SCHEMA.NO_EFFECTIVE_CHANGE`. A field that the registry does not know, among them every S column and `status`, is `SCHEMA.UNKNOWN_FIELD`.
3. **Deactivate and reactivate.** For the partner they set `status` to BLOCKED and back to ACTIVE, for payment terms `active` to false and true. They need `expected_version` and a `reason_code` (kept on the log row, there is no text column), and are `SCHEMA.NO_EFFECTIVE_CHANGE` when the status is already that. An anonymised partner changes no more (`MASTER.PARTNER_ANONYMISED`, also a trigger), and only the retention role may set ANONYMISED.
4. **The log (10.1).** A create writes one CREATE row per row of the command (partner, personal data, each relation), an update one UPDATE row per changed field. The entity types are BUSINESS_PARTNER, BUSINESS_PARTNER_PII (entity id the partner id), PARTNER_COMPANY_RELATION (entity id `partner_id/company_id`) and PAYMENT_TERMS. **Personal data:** every field of the personal data table is personal, and the credit limits and their currencies (of the partner and of the relations) are personal for a partner of kind PERSON (9.1). Their rows have `is_pii` true and no values. The events `master.created`, `master.changed`, `master.deactivated` and `master.reactivated` are audit events with the entity and the names of the changed fields.
5. **References and rules.** `ic_company_id`, the companies of the relations and `default_payment_terms_id` must exist (`CONFIG.INVALID_REFERENCE`), and payment terms must be active. A credit limit needs its currency, and a currency must be enabled for the tenant (`CONFIG.CURRENCY_NOT_ENABLED`). A duplicate `partner_code` or terms `code` is `CONFIG.DUPLICATE_CODE`. The `partner_kind` of a partner that open items refer to cannot change (`CONFIG.IMMUTABLE_AFTER_POSTING`, also a trigger), and a role (`is_customer`, `is_supplier`) is not removed while open items refer to the partner (`CONFIG.REFERENCED`). Open items are the only posted record that names a partner so far.
6. **Reads of personal data.** The table of personal data is readable by `cmd_read`, `cmd_config` and `cmd_retention`. The posting roles get it with the legal snapshot (02, 4). The filtering by `read.pii` is a rule of the read APIs (09).

### 13.2h Implementation findings (ADR-228 to ADR-230, 2026-10-26)

Applied in this spec: the table `ledger` (3.1, 5.4a, F-IMPL-1), the rounding and role-row rules of 6.3 (F-IMPL-16: currency of the `ROUNDING` row, resolution time, the writing command, `VAT_SETTLEMENT`, usable role accounts) and four changes in 11.3 (the meaning of "in use" for number series with `REVERSAL`, the ledger and group membership rows, the three currencies of the rounding and unrealised FX roles, usable role accounts: F-IMPL-12, F-IMPL-15, F-IMPL-16). Carried by other specs: 06 (error areas `LEDGER`, `DOCUMENT`, `COMPANY`, `FISCAL_YEAR`, new codes, 5.2, 5.3, 7.3), 02 (5.2: reporting amounts, rate rule of ROUNDING), 03 (5.2: ROUND), 04 (3.5, 7.3, 8). Correction of 2026-10-26: role versions write no `master_change_log` row, because V tables have none (10.1), and the audit event refers to the version row (6.3 item 3).

### 13.2g Package deltas (ADR-193 to ADR-198, ADR-217, 2026-10-19)

Applied in this spec: the overview rows for `company_policy_setting` and `applied_config_package_item` (3.2), the new columns of `applied_config_package` (10.2), the new table `applied_config_package_item` (10.3), the payload, order of checks, items, reads and permissions of `config-packages:apply` and `config-packages:diff` (11.4), Q10 closed. Carried by other specs: 06 (error area `PACKAGE`, the diff command), 09 (reads, permission), 12 (retention start values of ADR-198), 18 (deltas marked applied).

### 13.2f ADR-224, ADR-225, ADR-227 (2026-10-19, spec 23)

Applied in this spec: the overview row (3.2), `company_consolidation_setting_version` with its errors (5.6a), `translation_rate_basis` and the group rule of the mapping (6.4), the rate types AVERAGE and HISTORICAL and `exchange-rates:mark-used` (7.2, 7.3), `write.config` for the new table (11.1), the error codes (11.2) and three readiness warnings (11.3). Carried by other specs: 02 and 06 (the intercompany marker, ADR-226), 06 (command, codes), 09 (reads), 11 (6.7), 15 (event note).

### 13.2e ADR-200 and ADR-203 (2026-10-14)

Applied in this spec: `deductible_pct`, `deduction_key`, `deduction_cap` on `tax_code_version` (8.3), `origin_eu` and `destination_eu` as determination keys with the matching rule and the stored flags (8.4), the new section 8.6 with `vat_deduction_key` and `vat_deduction_rate`, the overview rows (3.2), `write.config` for the two resources (11.1), the error codes (11.2) and a readiness warning (11.3). Carried by other specs: 02 (flags and deduction columns on `journal_line_tax`, `hash_version` 2), 06 (field, pipeline, codes), 08, 09, 11, 13 (see 19, section 11).

### 13.2d Propagation pass v0.6 (17, section 5)

One row. Applied in this spec: role `GR_IR_WRITE_OFF` (open-item mode NONE, resolved by `account_determination` with the keys of the other roles, 6.3), `tenant_setting.anchor_pending_deadline` (hours, default 24, 5.2) and `extension_max_definitions` confirmed (5.2), `CONFIG.REVALUE_FLAG_ON_RETAINED_EARNINGS` (6.1, 6.3, 11.2), readiness warning for `GR_IR_WRITE_OFF` when `gr-ir:write-off` is used (11.3), `gr-ir:reverse-write-off` in the permission map (11.1). Confirmed present: `master_change_log` with `app_id`, action CLEAR and the correlation index (10.1), `business_partner.retention_floor` (9.1), the F1 tie-break (highest specificity, then lowest `priority`, then lowest `rule_id`) and NOT_REGISTERED for an absent or expired registration in 8.4 (the tax text is in 07, 8.4, and VAT use of it in 08), `item_partner` key with `company_key` 0 = tenant row (3.2). Carried by other specs: 11 (role `GR_IR_WRITE_OFF` instead of `PRICE_VARIANCE` in 7.5, Q26), 06 (`gr-ir:reverse-write-off`, new code), 10 (role list of 3.9).

### 13.2c Fix pass 4 v0.5 (17, section 4)

Applied in this spec: X3 (`sales_invoice_mode`, `auto_reserve`, `effective_from`), X4 (lock tuple), X6 (`migration_document_max_lines`, `item_partner` inside `write.master`, permissions for the new commands), F3 (overview rows for 04 tables, `period.admin` row of 11.1), F4 to F6 (key notes in 3.2), F7 (end-version, 2.1), F8 (role rules, 6.3), F1 (tie-break, NOT_REGISTERED, partnerless documents, 8.4), `tax_code_version_box` key with `return_type` and COUNTER derivation (8.3), A3 (`effective_from` DATE of series assignments, 2.2), D8 (mention in 5.2), E1 (export expiry note, 5.2), E2 (`retention_floor`, 9.1), E3 (`app_id`, CLEAR, 10.1), `journal_line_tax_evidence` removed from the configuration list (3.2). Carried by other specs: 04 (A3 DATE, `history_until_period`), 11 and ERD (names), 12 (`retention_floor`, export expiry), 15 (`app_id`), 16 (key notes F4 to F6).

### 13.2b Third re-baseline pass v0.4 (14, section 11)

Applied in this spec: 11.1 (`vat-settlements:reverse` renamed `vat-returns:reverse-settlement`, permission `vat.settle`), the `upsert` rule confirmed in 11.1, 11.5 and Q14 (existing row requires `expected_version`, no legacy match inserts, no `legacy_ref` rejects, only the batch variant is exempt). Carried by other specs: 13, 3.5 (same `upsert` wording), 08 (rename of the settlement reversal command and `VAT.NOT_SETTLED`).

### 13.2a Second re-baseline pass v0.3 (14, section 10)

Applied in this spec: 5.7 (`match_mode_default`, `allow_invoice_before_receipt`, `sales_invoice_mode` default CORE_BUILDS), 11.1 (permission map confirmed, reverse commands, `upsert` rule, proposed at v0.3 and decided at v0.4), 3.3 (one VAT_RETURN chain per company), 11.5 and Q12 to Q14. Carried by other specs: 08 `vat-returns:reverse-settlement` (named `vat-settlements:reverse` at v0.3) and the VAT_RETURN chain without scope, 10 `landed-costs:reverse` and `cost_source` per movement line, 11 the two credit note reverse commands, 13 the proposed `MIGRATION` codes and the `upsert` wording (3.5).

### 13.2 Re-baseline v0.2 (14, sections 8 and 9)

Changes made in this spec, and what the other specs must carry:

| Spec | Change |
|---|---|
| 07 (this spec) | Table overview completed (3.2, 3.3). Role table with required open-item mode (6.3, D5). `account_role_assignment` unique key with `vat_registration_key` (D5). `exchange_rate.first_used_at` without clearing (D9). `retention_until` by batch job (D3). S columns rule (2.3, D2). Write permissions (11.1, D10). `legacy_ref` and `upsert` on single create and update (11.1). Thinned `company_order_setting_version` with `sales_invoice_mode` and `auto_reserve` (5.7, S1 to S3). Readiness checks added (11.3). `tenant_setting` gains the outbox and extension settings (5.2). Item tax class applied (8.5). `COST_SCOPE_CONFLICT` code and membership rule (5.6, 11.2). 11.4 before 11.5. `master_change_log` correlation index (10.1) |
| 06 | Fixed permission table and the command-to-permission map (06, 8). Error areas of all specs (06, 2.4). `chain_head` (K1) |
| 08 | `vat_return_chain_head` becomes one `chain_head` row per company with empty `scope_key` (K1, 14 section 10, supersedes the return-type scope). Settlement reversal only before filing and only through the owning command (D1, D9). 08, 6.2 role per registration is covered by the new unique key |
| 10 | The role-to-mode check is `CONFIG.ROLE_ACCOUNT_RULE_VIOLATED` against the role table of 6.3 (10, 3.9 already refers to it) |
| 11 | `company_order_setting_version` thinned (5.7). `purchase_tolerance_override` and `purchase.match_override` removed. Reservation default off. `sales-invoices:create` honours `sales_invoice_mode`. IC permissions `ic.order`, `ic.deliver`, `ic.invoice` (06, Q14 decided). New `sales-credit-notes:reverse` and `purchase-credit-notes:reverse` (06, 5.3). `match_mode_default` and `allow_invoice_before_receipt` stay (5.7) |
| 12, 13 | 12 owns `retention_rule`. 13 uses `history.open` for `fiscal-years:open-history` (D10) and names its `MIGRATION` error codes (06, Q16). `migration_commit_max_documents` is replaced by `migration_commit_chunk_documents` (5.2) |
| 15, 16 | Tables listed in 3.3 and 3.2. Settings of 5.2. No readiness check |

## 14. Assumptions

| Ref | Item |
|---|---|
| A1 | Account structure in R1 is flat per company with a group code and a standard code. No account hierarchy tables. Financial statement structures are a reporting concern |
| A2 | Dimension rules are current-state. Re-validation of L2 changes and new postings use the rules in force at command time, not at the posting date |
| A3 | A tax code belongs to one company. A tenant with many companies duplicates codes through packages. Shared tax codes across companies are not modelled |
| A4 | Payment terms are informational: the core stores terms and checks references, but due dates always come from the caller |
| A5 | Exchange rates are tenant-level. Currency pairs are stored directionally. Inverse and cross rates are derived by the core in the lookup (7.2, Q9 decided), or loaded explicitly, in which case the direct row wins |
| A6 | The platform tenant table and the reference tables (`ref_currency`, `ref_country`, `ref_country_eu_membership`, `ref_unit`) are outside tenant isolation by design, as is `tenant_deletion_certificate` (12). All other tables are subject to row-level isolation (P7). The list of P7 exceptions in 00 and ADR-069 is to be completed with `ref_unit` and `tenant_deletion_certificate` |
| A7 | Extension values, app registrations and the outbox are platform tables of the tenant. They carry `tenant_id` and are isolated like all others |
| A8 | The permission split `write.config` and `write.master` is by resource and not by pattern (V or M) (11.1) |

## 15. Open questions

| # | Question |
|---|---|
| Q1 | **Decided (R1 shape):** origin and destination are ISO countries stated at line level with document-level defaults, and, if neither is given, defaults by direction (sales: company country to partner country, purchases the reverse). The resolved values and the partner VAT status used are stored on `journal_line_tax` (02). Jurisdiction below country is not in R1, it can be added later as another nullable rule key. **Remaining for the VAT domain:** how reverse charge, intra-EU supplies and OSS/IOSS (deferred in ADR-026) use these keys, and whether the key set needs more than the current six. |
| Q2 | **Decided:** deactivation only, no hard delete through the API. Physical deletion only by the retention job and tenant deletion. |
| Q3 | **Decided:** `business_partner_pii` and `partner_bank_account` are anonymised for every partner kind at retention end. `partner_tax_registration.vat_id` is anonymised only for partners of kind PERSON. Partner code, roles and `ic_company_id` are not personal data. |
| Q4 | **Decided:** unique partner code per tenant only. No merge. A duplicate is blocked and both ids keep their history. Detection and any display roll-up are app concerns. |
| Q5 | **Decided:** `account_no` is mutable only while the account has no postings. Renumbering later means a new account and a transfer posting. |
| Q6 | **Decided:** keep both validity dates and the `posting_blocked` and `active` flags. |
| Q7 | **Decided:** one group-chart mapping per company account, effective-dated. Local statutory reporting uses `standard_account_code`. |
| Q8 | **Decided:** dimension rules apply as of command time. No versioned rule table. |
| Q9 | **Decided:** direct rates are loaded, the core derives the inverse and, through the tenant pivot currency, cross rates (7.2). |
| Q10 | **Decided and closed:** a maintained, versioned set of packages per country, applied through `config-packages:apply`. The format, the apply semantics and the verification gate are specified in 18 (ADR-193 to ADR-197), signing and repository in 20, section 11 (ADR-217). |
| Q11 | **Decided:** a company is deactivated, never deleted, merged or moved between tenants. `INACTIVE` keeps all data and reads and rejects postings. Leaving the platform is covered by tenant-level export and deletion (compliance domain). |
| Q12 | **Decided (14 section 10, D10):** the split of 11.1 stands, including `exchange_rate` and `payment_terms` under `write.config`. |
| Q13 | **Decided (14 section 10, S1):** `match_mode_default` and `allow_invoice_before_receipt` stay in `company_order_setting_version` (5.7). |
| Q14 | **Decided (14 section 11):** on single create and update, `upsert` on an existing row requires `expected_version`, without a legacy match it inserts, `upsert` without `legacy_ref` is rejected, only the batch variant (11.5) is exempt. 13, 3.5 must carry the same wording. |
| Q15 | **Decided (14, D5):** the role table of 6.3 is authoritative for the required open-item mode of all roles, including the roles of `account_determination`. Unique key of `account_role_assignment` includes the nullable VAT registration. |
| Q16 | **Decided (14, D10, S1 to S3):** see 11.1 and 5.7. The extension and outbox settings of 5.2 are named by 15; `extension_max_definitions` is confirmed. |

## 16. ADRs raised by this spec (now in 01-adr-log, which is authoritative)

**ADR-065: Configuration versioned, master data current-state.** V tables are insert-only with validity, M tables are single rows with `row_version` and a generic `master_change_log`. Personal-data fields are logged without values. Refines P2.

**ADR-066: Account-role table.** A fixed role list maps to accounts per company, optionally per currency or counterpart, effective-dated. Companies cannot be activated without required roles. *Amended by ADR-149 (D5): the role table states the required open-item mode of every role, and the unique key includes the nullable VAT registration.*

**ADR-067: Tenant-wide dimension values with optional company restriction.** Refines ADR-010.

**ADR-068: Tenant-level business partner with roles and separate personal data.** `business_partner`, `business_partner_pii`, per-company relation. Refines ADR-008.

**ADR-069: Global reference tables.** Currencies, countries and EU membership are read-only and carry no `tenant_id`. The single, documented exception to ADR-002. *Amended: `ref_unit` (10) is also global, and `tenant_deletion_certificate` (12) is outside tenant keys (A6).*

**ADR-070: Configuration packages.** Versioned packages applied through the config API replace template tables. Refines ADR-011.

**ADR-071: `row_version` concurrency for config and master data.** Complements ADR-060 for human-edited objects.

**ADR-072: Tax class from account default with line override, extensible determination keys.** Tax rule keys are nullable columns (null = any), most specific rule wins, overlaps rejected on write. Refines ADR-026. *Amended by ADR-200: the derived keys `origin_eu` and `destination_eu` are added from `ref_country_eu_membership` (8.4).*

**ADR-073: No hard delete in configuration and master data.** "Delete" is deactivation. Physical deletion only by the retention job and tenant deletion.

## 17. ADRs of the re-baseline that shape this spec (in 01-adr-log, which is authoritative)

| ADR | Decision | Where used here |
|---|---|---|
| ADR-146 (D2) | S columns changed only by their owning system command, without log rows, each with its own event. `retention_until` is an S column | 2.3, 9.1 |
| ADR-147 (D3) | One lock order. `retention_until` maintained by a batch job | 9.1, 3.3 |
| ADR-149 (D5) | Role table with required open-item mode per role. Unique key of `account_role_assignment` with nullable `vat_registration_id` | 6.3 |
| ADR-153 (D9) | Clearing does not touch `first_used_at` | 7.2 |
| ADR-154 (D10) | Fixed permissions, `write.config`, `write.master`, `config.apply`, `company.activate`, `history.open` | 11.1 |
| ADR-155 (S1) | Matching thinned to line tolerance. `purchase_tolerance_override` removed | 3.2, 5.7 |
| ADR-156 (S2) | Versioned `sales_invoice_mode` per company (validity column `effective_from`, X3) | 5.7 |
| ADR-157 (S3) | `auto_reserve` per company, default off, BEST_EFFORT only | 5.7 |
| ADR-158 (K1) | One `chain_head` table | 3.3 |
| ADR-159 (K3) | The outbox is the single audit and feed stream. The detail logs stay the evidence | 2.3, 10.1 |
| ADR-137 to ADR-139 | Extension attributes, change feed, app registration | 3.3, 5.2 |
| ADR-142, ADR-144 | `item_partner`, business calendars | 3.2 |
