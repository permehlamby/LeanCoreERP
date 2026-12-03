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
