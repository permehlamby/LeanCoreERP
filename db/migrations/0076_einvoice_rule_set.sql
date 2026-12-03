-- 0076 the e-invoice rule set of a company (07, 5.5; 12, 10; ADR-221; F-IMPL-142): `company_setting_version.einvoice_rule_set`, null or a code of the closed list that the core release defines. The first value is
-- EN16931_2017_A1. A new edition of the standard is a new code in the check below and a new version row of the company from the date it moves. Null: the data set reports completeness NOT_CHECKED.
alter table core.company_setting_version add column if not exists einvoice_rule_set core.code;
alter table core.company_setting_version drop constraint if exists company_setting_version_einvoice_rule_set_check;
alter table core.company_setting_version add constraint company_setting_version_einvoice_rule_set_check check (einvoice_rule_set is null or einvoice_rule_set in ('EN16931_2017_A1'));

insert into platform.schema_migration (version, description)
values ('0076', 'einvoice_rule_set on company_setting_version')
on conflict (version) do nothing;
