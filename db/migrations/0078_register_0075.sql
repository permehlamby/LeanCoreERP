-- 0078 registers 0075 (F-IMPL-143): 0075 did not record its own row in platform.schema_migration, as every migration does. Where the runner applied it the row exists and this is a no-op; where the files were
-- applied directly (the PGlite bootstrap) the row is missing and the runner would report 0075 as pending below 0077. 0075 itself stays as it was applied (a changed applied migration is refused).
insert into platform.schema_migration (version, description)
values ('0075', 'invoice price differences: layer adjustment grants')
on conflict (version) do nothing;

insert into platform.schema_migration (version, description)
values ('0078', 'register 0075')
on conflict (version) do nothing;
