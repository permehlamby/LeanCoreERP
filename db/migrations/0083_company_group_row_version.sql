-- 0083 company_group gets a row version, so that the commands company-groups:update, :deactivate and :reactivate check expected_version like every other
-- master command (11.1). Existing groups start at 1.
alter table core.company_group add column if not exists row_version bigint not null default 1;

-- company-groups:update checks, as cmd_config, whether a member company has stock documents (the cost scope is then fixed).
grant select on core.stock_document, core.group_membership to cmd_config;

insert into platform.schema_migration (version, description)
values ('0083', 'company_group: row_version for the company-groups commands')
on conflict (version) do nothing;
