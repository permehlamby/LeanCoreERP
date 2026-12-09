-- 0084 gl_account.name to 200 characters (F-IMPL-162): 32 names of the official Danish standard chart are longer than 100 characters (up to 164), so the apply of the chart of a country
-- package (apply-core, F-IMPL-39) was refused at the first of them. The name is widened, never shortened: the official name is the content of the package. Widening a varchar is a no-op for data.
alter table core.gl_account alter column name type varchar(200);

insert into platform.schema_migration (version, description)
values ('0084', 'gl_account.name widened to 200 characters')
on conflict (version) do nothing;
