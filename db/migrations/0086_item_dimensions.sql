-- 0086 item length, width and height in centimetres (the packed size of one base unit), next to weight_kg and volume_m3. Optional, zero or more, informational like the weight and
-- volume (the basis for freight and warehouse planning outside the ledger). Added as nullable columns, so no data changes.
alter table core.item add column if not exists length_cm core.amt check (length_cm >= 0);
alter table core.item add column if not exists width_cm  core.amt check (width_cm >= 0);
alter table core.item add column if not exists height_cm core.amt check (height_cm >= 0);

grant update (length_cm, width_cm, height_cm) on core.item to cmd_config;

insert into platform.schema_migration (version, description)
values ('0086', 'item length_cm, width_cm and height_cm')
on conflict (version) do nothing;
