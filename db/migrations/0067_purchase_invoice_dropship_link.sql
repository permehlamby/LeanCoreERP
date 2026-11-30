-- 0067 supplier invoice matching of a dropship confirmation (11, 5.3, 6.6, 7.2; F-IMPL-110): a link row of a purchase invoice names the confirmation it matches, as a receipt line is named
-- by receipt_id, or a direct receipt by stock_document_id. The match clears the DROPSHIP_CLEARING credit of the confirmation and posts the whole price difference to COGS (dropship_part_lc).
alter table core.purchase_invoice_line add column if not exists dropship_confirmation_id uuid;

do $$
begin
    if not exists (select 1 from pg_constraint where conname = 'purchase_invoice_line_dropship_fk') then
        alter table core.purchase_invoice_line add constraint purchase_invoice_line_dropship_fk foreign key (tenant_id, company_id, dropship_confirmation_id)
            references core.dropship_confirmation (tenant_id, company_id, dropship_confirmation_id);
    end if;
end $$;
create index if not exists purchase_invoice_line_dropship on core.purchase_invoice_line (tenant_id, company_id, dropship_confirmation_id) where dropship_confirmation_id is not null;

insert into platform.schema_migration (version, description)
values ('0067', 'purchase invoice lines name the dropship confirmation they match')
on conflict (version) do nothing;
