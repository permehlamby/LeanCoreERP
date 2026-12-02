-- 0073 partner anonymisation, target B of the run (12, 4.3 B; F-IMPL-132): the retention role overwrites the personal master data of a partner and sets it ANONYMISED, recomputes the
-- partner maximum retention_until before it acts, writes the change log of the master data (action ANONYMISE, no values) and an audit event. The retention role gets what that needs and
-- nothing more: it changes no other column of the partner, and the guards of 0017 already keep every other role away from an anonymised partner.

grant select on core.journal_line_open_item, core.sales_order, core.sales_order_line, core.purchase_order, core.purchase_order_line, core.partner_company_relation to cmd_retention;
grant insert on core.command_log, core.command_log_result to cmd_retention;
grant insert on core.master_change_log to cmd_retention;

grant update (retention_until, status, anonymised_at, tenant_credit_limit, tenant_credit_limit_currency, row_version, updated_at, updated_by) on core.business_partner to cmd_retention;
grant update (legal_name, trade_name, address_line_1, address_line_2, postal_code, city, email, phone, contact_person, electronic_address, electronic_address_scheme, legal_registration_id,
              row_version, updated_at, updated_by) on core.business_partner_pii to cmd_retention;
grant update (credit_limit, credit_limit_currency, row_version, updated_at, updated_by) on core.partner_company_relation to cmd_retention;

-- the retention role anonymises a partner and corrects its maximum, and it cannot reopen an anonymised partner
create or replace function core.guard_business_partner() returns trigger language plpgsql as $$
begin
    if old.status = 'ANONYMISED' and not pg_has_role(current_user, 'cmd_retention', 'member') then
        raise exception 'MASTER.PARTNER_ANONYMISED: an anonymised partner cannot change' using errcode = '23000';
    end if;
    if old.status = 'ANONYMISED' and new.status <> 'ANONYMISED' then
        raise exception 'business_partner: an anonymised partner stays anonymised' using errcode = '23000';
    end if;
    if new.status = 'ANONYMISED' and old.status <> 'ANONYMISED' and not pg_has_role(current_user, 'cmd_retention', 'member') then
        raise exception 'business_partner: only the retention job anonymises a partner' using errcode = '23000';
    end if;
    if new.partner_kind <> old.partner_kind and exists (
        select 1 from core.journal_line_open_item o where o.tenant_id = old.tenant_id and o.partner_id = old.partner_id) then
        raise exception 'CONFIG.IMMUTABLE_AFTER_POSTING: partner_kind of a partner that open items refer to cannot change' using errcode = '23000';
    end if;
    return new;
end $$;

insert into platform.schema_migration (version, description)
values ('0073', 'partner anonymisation by the retention role')
on conflict (version) do nothing;
