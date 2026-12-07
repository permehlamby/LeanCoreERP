-- 0082 The record of an apply names which content was applied (18, 7.1): the VAT content (apply-vat) or the other core content of the package, the
-- chart of accounts, payment terms, retention rules, account roles and determination, number series and their assignments (apply-core, F-IMPL-39).
alter table core.applied_config_package drop constraint if exists applied_config_package_scope_check;
alter table core.applied_config_package add constraint applied_config_package_scope_check check (scope in ('VAT', 'CORE'));

insert into platform.schema_migration (version, description)
values ('0082', 'applied_config_package: scope CORE for the apply of the chart and the other core content of a package')
on conflict (version) do nothing;
