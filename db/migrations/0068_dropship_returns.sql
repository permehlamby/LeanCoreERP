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
