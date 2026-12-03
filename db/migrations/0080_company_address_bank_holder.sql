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
