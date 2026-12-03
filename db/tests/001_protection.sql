        -- Protection and integrity tests (spec 20, section 3; 02, 10; 04, 8). Run by db/tools/run-pglite.mjs after the
        -- migrations and the dev seed. They also run in any PostgreSQL where the script user may SET ROLE to the command
        -- roles (a superuser, or `postgres` in Supabase after `grant cmd_post, cmd_config, cmd_period, cmd_retention to postgres`).
        -- All changes are rolled back at the end, the seed data stays as it was.
        
        begin;
        
        create temp table test_result (seq serial, name text, ok boolean, detail text);
        
        -- Runs a statement and expects an error whose message matches the pattern. The role is reset afterwards.
        create function pg_temp.expect_error(p_name text, p_sql text, p_like text) returns void language plpgsql as $$
        begin
            begin
                execute p_sql;
                execute 'reset role';
                insert into test_result (name, ok, detail) values (p_name, false, 'no error was raised');
            exception when others then
                execute 'reset role';
                insert into test_result (name, ok, detail) values (p_name, sqlerrm like p_like, sqlerrm);
            end;
        end $$;
        
        -- Runs a statement and expects it to succeed.
        create function pg_temp.expect_ok(p_name text, p_sql text) returns void language plpgsql as $$
        begin
            begin
                execute p_sql;
                execute 'reset role';
                insert into test_result (name, ok, detail) values (p_name, true, 'ok');
            exception when others then
                execute 'reset role';
                insert into test_result (name, ok, detail) values (p_name, false, sqlerrm);
            end;
        end $$;
        
        create function pg_temp.expect_count(p_name text, p_sql text, p_expected bigint) returns void language plpgsql as $$
        declare n bigint;
        begin
            execute p_sql into n;
            insert into test_result (name, ok, detail) values (p_name, n = p_expected, 'got ' || coalesce(n::text, 'null') || ', expected ' || p_expected);
        end $$;
        
        -- The legal snapshot every document needs (0020)
        create function pg_temp.insert_snapshot(p_doc uuid) returns void language plpgsql as $$
        begin
            insert into core.document_legal_snapshot (tenant_id, company_id, document_id, retention_until)
            values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', p_doc, date '2036-12-31');
        end $$;
        
        -- A document of two lines with the genesis or a given predecessor hash (the row_hash is a fixed test value: the SQL
        -- layer checks links and balance, the hash itself is checked by the application and chains:verify).
        create function pg_temp.insert_doc(p_seq bigint, p_prev bytea, p_hash bytea, p_doc uuid, p_number text,
                                           p_amount numeric, p_key text, p_snapshot boolean default true) returns void language plpgsql as $$
        begin
            insert into core.journal_document (tenant_id, company_id, document_id, ledger_id, document_type, is_system_generated,
                number_series_id, fiscal_year, sequence_no, document_number, fiscal_period, document_date, posting_date, posted_at,
                transaction_currency, origin, source_system, idempotency_key, command_name, posted_by, correlation_id,
                chain_seq, prev_hash, row_hash, hash_version)
            values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', p_doc,
                '44444444-4444-4444-8444-444444444401', 'JOURNAL', false, '66666666-6666-4666-8666-666666666601', 2026, p_seq,
                p_number, 10, date '2026-10-21', date '2026-10-21', timestamptz '2026-10-21 08:00:00+00', 'DKK', 'EXTERNAL', 'TEST',
                p_key, 'journal-documents:post', 'tester', 'corr-' || p_key, p_seq, p_prev, p_hash, 2);
            insert into core.journal_line (tenant_id, company_id, document_id, line_no, ledger_id, line_type, account_id, posting_date,
                fiscal_year, fiscal_period, amount_tc, amount_lc, currency_lc, rate_lc, amount_gc, currency_gc, rate_gc, rate_type, rate_date)
            values
              ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', p_doc, 1,
               '44444444-4444-4444-8444-444444444401', 'BASE', '55555555-5555-4555-8555-555555555501', date '2026-10-21', 2026, 10,
               p_amount, p_amount, 'DKK', 1, round(p_amount * 0.134, 4), 'EUR', 0.134, 'SPOT', date '2026-10-21'),
              ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', p_doc, 2,
               '44444444-4444-4444-8444-444444444401', 'BASE', '55555555-5555-4555-8555-555555555502', date '2026-10-21', 2026, 10,
               -p_amount, -p_amount, 'DKK', 1, -round(p_amount * 0.134, 4), 'EUR', 0.134, 'SPOT', date '2026-10-21');
            if p_snapshot then perform pg_temp.insert_snapshot(p_doc); end if;
        end $$;
        
        -- ---------------------------------------------------------------------------------------------------------
        -- Setup (as the migration role, tenant A is the session tenant set by the seed)
        -- ---------------------------------------------------------------------------------------------------------
        select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);
        
        insert into core.fiscal_year (tenant_id, company_id, fiscal_year, calendar_id, start_date, end_date, opened_by)
        values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 2026,
                '33333333-3333-4333-8333-333333333301', date '2026-01-01', date '2026-12-31', 'test');
        insert into core.fiscal_period (tenant_id, company_id, fiscal_year, period_no, period_type, start_date, end_date)
        select '11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 2026, m, 'REGULAR',
               make_date(2026, m, 1), (make_date(2026, m, 1) + interval '1 month - 1 day')::date
        from generate_series(1, 12) m;
        insert into core.number_range_counter (tenant_id, company_id, series_id, fiscal_year, last_number)
        values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', '66666666-6666-4666-8666-666666666601', 2026, 0);
        
        -- ---------------------------------------------------------------------------------------------------------
        -- 1. Row-level security. A superuser or a role with BYPASSRLS (the migration role in Supabase) is never subject
        --    to it, so the checks run as the command roles, as the application does.
        -- ---------------------------------------------------------------------------------------------------------
        create function pg_temp.count_as(p_role text, p_sql text) returns bigint language plpgsql as $$
        declare n bigint;
        begin
            execute format('set local role %I', p_role);
            execute p_sql into n;
            execute 'reset role';
            return n;
        end $$;
        select pg_temp.expect_count('rls: tenant A sees its accounts', $t$select pg_temp.count_as('cmd_read', 'select count(*) from core.gl_account')$t$, 10);
        
        insert into platform.tenant (tenant_id, tenant_code, name, purpose)
        values ('99999999-9999-4999-8999-999999999999', 'OTHER', 'Other tenant', 'TEST');
        select pg_temp.expect_count('rls: reference data is readable by a command role',
            $t$select pg_temp.count_as('cmd_read', 'select count(*) from platform.ref_currency')$t$, 6);
        select pg_temp.expect_count('rls: a command role sees only the tenant of the transaction',
            $t$select pg_temp.count_as('cmd_read', 'select count(*) from platform.tenant')$t$, 1);
        select pg_temp.expect_count('rls: the migration log is closed to command roles',
            $t$select pg_temp.count_as('cmd_read', 'select count(*) from platform.schema_migration')$t$, 0);
        select set_config('app.tenant_id', '99999999-9999-4999-8999-999999999999', false);
        select pg_temp.expect_count('rls: tenant B sees none of A''s accounts', $t$select pg_temp.count_as('cmd_read', 'select count(*) from core.gl_account')$t$, 0);
        select pg_temp.expect_error('rls: tenant B cannot insert a row for tenant A',
            $t$set local role cmd_config; insert into core.tenant_currency (tenant_id, currency_code) values ('11111111-1111-4111-8111-111111111111', 'SEK')$t$,
            '%row-level security%');
        select set_config('app.tenant_id', '', false);
        select pg_temp.expect_count('rls: no tenant set means no rows', $t$select pg_temp.count_as('cmd_read', 'select count(*) from core.gl_account')$t$, 0);
        select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);
        
        -- ---------------------------------------------------------------------------------------------------------
        -- 2. Append-only tables and the period status rule
        -- ---------------------------------------------------------------------------------------------------------
        insert into core.period_event (tenant_id, event_id, company_id, event_seq, fiscal_year, period_no, event_type, from_status, to_status,
            event_at, event_by, correlation_id, idempotency_key, prev_hash, row_hash, hash_version)
        values ('11111111-1111-4111-8111-111111111111', 'aaaaaaaa-0000-4000-8000-000000000001', '22222222-2222-4222-8222-222222222201',
                1, 2026, 10, 'PERIOD_SOFT_CLOSE', 'OPEN', 'SOFT_CLOSED', now(), 'tester', 'c1', 'pe-1', sha256('a'), sha256('b'), 2);
        
        select pg_temp.expect_error('append-only: period_event cannot be updated',
            $t$update core.period_event set event_by = 'x' where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%append-only%');
        select pg_temp.expect_error('append-only: period_event cannot be deleted', $t$delete from core.period_event$t$, '%append-only%');
        select pg_temp.expect_error('append-only: outbox_event cannot be truncated', $t$truncate core.outbox_event$t$, '%append-only%');
        
        select pg_temp.expect_error('period status: change without an event is rejected',
            $t$update core.fiscal_period set status = 'SOFT_CLOSED' where tenant_id = '11111111-1111-4111-8111-111111111111' and period_no = 9$t$, '%without a period_event%');
        select pg_temp.expect_error('period status: an event for another period is rejected',
            $t$update core.fiscal_period set status = 'SOFT_CLOSED', last_event_id = 'aaaaaaaa-0000-4000-8000-000000000001' where tenant_id = '11111111-1111-4111-8111-111111111111' and period_no = 9$t$,
            '%does not match%');
        select pg_temp.expect_error('period status: the wrong target status is rejected',
            $t$update core.fiscal_period set status = 'HARD_CLOSED', last_event_id = 'aaaaaaaa-0000-4000-8000-000000000001' where tenant_id = '11111111-1111-4111-8111-111111111111' and period_no = 10$t$,
            '%does not match%');
        select pg_temp.expect_ok('period status: the matching latest event allows the change',
            $t$update core.fiscal_period set status = 'SOFT_CLOSED', last_event_id = 'aaaaaaaa-0000-4000-8000-000000000001' where tenant_id = '11111111-1111-4111-8111-111111111111' and period_no = 10$t$);
        select pg_temp.expect_error('period status: an L1 column cannot change',
            $t$update core.fiscal_period set start_date = date '2026-10-02' where tenant_id = '11111111-1111-4111-8111-111111111111' and period_no = 10$t$, '%L1 column%');
        
        -- ---------------------------------------------------------------------------------------------------------
        -- 3. Counters and chain heads move by exactly one
        -- ---------------------------------------------------------------------------------------------------------
        select pg_temp.expect_error('counter: a jump of 2 is rejected',
            $t$update core.number_range_counter set last_number = 2 where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%exactly 1%');
        select pg_temp.expect_error('counter: a step back is rejected',
            $t$update core.number_range_counter set last_number = 0 where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%exactly 1%');
        select pg_temp.expect_error('chain head: a jump of 2 is rejected',
            $t$update core.chain_head set last_seq = 2, last_hash = sha256('x') where tenant_id = '11111111-1111-4111-8111-111111111111' and chain_type = 'LEDGER'$t$, '%exactly 1%');
        select pg_temp.expect_error('chain head: a new head must start at 0',
            $t$insert into core.chain_head (tenant_id, company_id, chain_type, scope_key, last_seq, last_hash, hash_version)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'STOCK', '', 5, sha256('x'), 2)$t$,
            '%starts at last_seq 0%');
        
        -- ---------------------------------------------------------------------------------------------------------
        -- 4. Documents: balance, lines, chain linkage (deferred checks are forced with SET CONSTRAINTS ... IMMEDIATE)
        -- ---------------------------------------------------------------------------------------------------------
        -- Document 1 follows the genesis value and moves the counter and the head in the same transaction.
        create function pg_temp.post_doc1() returns void language plpgsql as $$
        declare genesis bytea := sha256(convert_to('genesis|11111111-1111-4111-8111-111111111111|22222222-2222-4222-8222-222222222201|LEDGER|44444444-4444-4444-8444-444444444401', 'UTF8'));
        begin
            perform pg_temp.insert_doc(1, genesis, sha256('doc1'), 'bbbbbbbb-0000-4000-8000-000000000001', 'GL-2026-000001', 100, 'k1');
            update core.number_range_counter set last_number = 1, updated_at = now() where tenant_id = '11111111-1111-4111-8111-111111111111';
            update core.chain_head set last_seq = 1, last_hash = sha256('doc1'), updated_at = now() where tenant_id = '11111111-1111-4111-8111-111111111111' and chain_type = 'LEDGER';
            set constraints all immediate;
            set constraints all deferred;
        end $$;
        select pg_temp.expect_ok('document: the first document, counter and head in step, commits', $t$select pg_temp.post_doc1()$t$);
        
        select pg_temp.expect_count('document: the head follows the document',
            $t$select last_seq from core.chain_head where tenant_id = '11111111-1111-4111-8111-111111111111' and chain_type = 'LEDGER'$t$, 1);
        
        -- An unbalanced document
        create function pg_temp.post_unbalanced() returns void language plpgsql as $$
        begin
            perform pg_temp.insert_doc(2, sha256('doc1'), sha256('doc2'), 'bbbbbbbb-0000-4000-8000-000000000002', 'GL-2026-000002', 50, 'k2');
            update core.journal_line set amount_lc = amount_lc + 1 where false;  -- lines are never updated, see below
            insert into core.journal_line (tenant_id, company_id, document_id, line_no, ledger_id, line_type, account_id, posting_date,
                fiscal_year, fiscal_period, amount_tc, amount_lc, currency_lc, rate_lc, amount_gc, currency_gc, rate_gc, rate_type, rate_date)
            values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'bbbbbbbb-0000-4000-8000-000000000002', 3,
                '44444444-4444-4444-8444-444444444401', 'BASE', '55555555-5555-4555-8555-555555555503', date '2026-10-21', 2026, 10,
                1, 1, 'DKK', 1, 0.134, 'EUR', 0.134, 'SPOT', date '2026-10-21');
            update core.number_range_counter set last_number = 2, updated_at = now() where tenant_id = '11111111-1111-4111-8111-111111111111';
            update core.chain_head set last_seq = 2, last_hash = sha256('doc2'), updated_at = now() where tenant_id = '11111111-1111-4111-8111-111111111111' and chain_type = 'LEDGER';
            set constraints all immediate;
        end $$;
        select pg_temp.expect_error('document: an unbalanced document is rejected at commit', $t$select pg_temp.post_unbalanced()$t$, '%does not balance%');
        
        create function pg_temp.post_no_lines() returns void language plpgsql as $$
        begin
            insert into core.journal_document (tenant_id, company_id, document_id, ledger_id, document_type, is_system_generated,
                number_series_id, fiscal_year, sequence_no, document_number, fiscal_period, document_date, posting_date, posted_at,
                transaction_currency, origin, source_system, idempotency_key, command_name, posted_by, correlation_id,
                chain_seq, prev_hash, row_hash, hash_version)
            values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'bbbbbbbb-0000-4000-8000-000000000003',
                '44444444-4444-4444-8444-444444444401', 'JOURNAL', false, '66666666-6666-4666-8666-666666666601', 2026, 3, 'GL-2026-000003', 10,
                date '2026-10-21', date '2026-10-21', now(), 'DKK', 'EXTERNAL', 'TEST', 'k3', 'journal-documents:post', 'tester', 'c', 2,
                sha256('doc1'), sha256('doc3'), 2);
            perform pg_temp.insert_snapshot('bbbbbbbb-0000-4000-8000-000000000003');
            update core.chain_head set last_seq = 2, last_hash = sha256('doc3'), updated_at = now() where tenant_id = '11111111-1111-4111-8111-111111111111' and chain_type = 'LEDGER';
            set constraints all immediate;
        end $$;
        select pg_temp.expect_error('document: a document without lines is rejected', $t$select pg_temp.post_no_lines()$t$, '%has no lines%');
        
        create function pg_temp.post_no_snapshot() returns void language plpgsql as $$
        begin
            perform pg_temp.insert_doc(2, sha256('doc1'), sha256('doc2'), 'bbbbbbbb-0000-4000-8000-000000000006', 'GL-2026-000002', 50, 'k6', false);
            update core.number_range_counter set last_number = 2, updated_at = now() where tenant_id = '11111111-1111-4111-8111-111111111111';
            update core.chain_head set last_seq = 2, last_hash = sha256('doc2'), updated_at = now() where tenant_id = '11111111-1111-4111-8111-111111111111' and chain_type = 'LEDGER';
            set constraints all immediate;
        end $$;
        select pg_temp.expect_error('snapshot: a document without a legal snapshot is rejected at commit', $t$select pg_temp.post_no_snapshot()$t$, '%has no legal snapshot%');
        select pg_temp.expect_error('snapshot: a snapshot cannot be updated', $t$update core.document_legal_snapshot set retention_until = date '2099-01-01' where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%only the personal columns%');
        select pg_temp.expect_error('snapshot: a snapshot cannot be deleted', $t$delete from core.document_legal_snapshot$t$, '%no hard delete%');
        select pg_temp.expect_error('retention rule: a version cannot be updated', $t$update core.retention_rule set retention_years = 99 where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%append-only%');
        select pg_temp.expect_error('retention rule: a version cannot be deleted', $t$delete from core.retention_rule$t$, '%append-only%');
        
        create function pg_temp.post_wrong_prev() returns void language plpgsql as $$
        begin
            perform pg_temp.insert_doc(2, sha256('not the predecessor'), sha256('doc2'), 'bbbbbbbb-0000-4000-8000-000000000004', 'GL-2026-000002', 50, 'k4');
            update core.number_range_counter set last_number = 2, updated_at = now() where tenant_id = '11111111-1111-4111-8111-111111111111';
            update core.chain_head set last_seq = 2, last_hash = sha256('doc2'), updated_at = now() where tenant_id = '11111111-1111-4111-8111-111111111111' and chain_type = 'LEDGER';
            set constraints all immediate;
        end $$;
        select pg_temp.expect_error('chain: a wrong prev_hash is rejected', $t$select pg_temp.post_wrong_prev()$t$, '%does not link%');
        
        create function pg_temp.post_head_not_moved() returns void language plpgsql as $$
        begin
            perform pg_temp.insert_doc(2, sha256('doc1'), sha256('doc2'), 'bbbbbbbb-0000-4000-8000-000000000005', 'GL-2026-000002', 50, 'k5');
            set constraints all immediate;
        end $$;
        select pg_temp.expect_error('chain: a document without moving the head is rejected', $t$select pg_temp.post_head_not_moved()$t$, '%does not match the newest%');
        
        create function pg_temp.post_doc2() returns void language plpgsql as $$
        begin
            perform pg_temp.insert_doc(2, sha256('doc1'), sha256('doc2'), 'bbbbbbbb-0000-4000-8000-000000000006', 'GL-2026-000002', 50, 'k6');
            update core.number_range_counter set last_number = 2, updated_at = now() where tenant_id = '11111111-1111-4111-8111-111111111111';
            update core.chain_head set last_seq = 2, last_hash = sha256('doc2'), updated_at = now() where tenant_id = '11111111-1111-4111-8111-111111111111' and chain_type = 'LEDGER';
            set constraints all immediate;
            set constraints all deferred;
        end $$;
        select pg_temp.expect_ok('chain: the second document links to the first', $t$select pg_temp.post_doc2()$t$);
        
        select pg_temp.expect_error('document: the same sequence number cannot be issued twice',
            $t$select pg_temp.insert_doc(2, sha256('doc2'), sha256('doc3'), 'bbbbbbbb-0000-4000-8000-000000000007', 'GL-2026-000099', 10, 'k7')$t$,
            '%duplicate key%');
        select pg_temp.expect_error('document: the idempotency key is unique per tenant',
            $t$select pg_temp.insert_doc(3, sha256('doc2'), sha256('doc3'), 'bbbbbbbb-0000-4000-8000-000000000008', 'GL-2026-000003', 10, 'k1')$t$,
            '%duplicate key%');
        
        -- ---------------------------------------------------------------------------------------------------------
        -- 5. Lock classes: L1 never changes, S columns change in the allowed way
        -- ---------------------------------------------------------------------------------------------------------
        select pg_temp.expect_error('lock class: an L1 column of a document cannot change',
            $t$update core.journal_document set document_type = 'AR_INVOICE' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001'$t$, '%cannot change%');
        select pg_temp.expect_error('lock class: an L2 column needs a change_log row of the same transaction',
            $t$update core.journal_document set header_text = 'x' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001'$t$, '%without a matching change_log row%');
        select pg_temp.expect_ok('lock class: status posted to reversed is allowed',
            $t$update core.journal_document set status = 'reversed' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001'$t$);
        select pg_temp.expect_error('lock class: status cannot go back',
            $t$update core.journal_document set status = 'posted' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001'$t$, '%only change from posted to reversed%');
        select pg_temp.expect_error('lock class: lines are never updated',
            $t$update core.journal_line set amount_tc = 1 where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%only line_text and the typed dimensions can change%');
        select pg_temp.expect_error('no delete: documents', $t$delete from core.journal_document$t$, '%no hard delete%');
        select pg_temp.expect_error('no delete: lines', $t$delete from core.journal_line$t$, '%no hard delete%');
        select pg_temp.expect_error('no delete: accounts', $t$delete from core.gl_account$t$, '%no hard delete%');
        
        select pg_temp.expect_error('account: type is fixed once the account has postings',
            $t$update core.gl_account set account_type = 'LIABILITY' where tenant_id = '11111111-1111-4111-8111-111111111111' and account_no = '1000'$t$, '%fixed once the account has postings%');
        select pg_temp.expect_ok('account: type may change before the first posting',
            $t$update core.gl_account set account_type = 'LIABILITY' where tenant_id = '11111111-1111-4111-8111-111111111111' and account_no = '8000'$t$);
        select pg_temp.expect_error('account: tax_account is never reset',
            $t$update core.gl_account set tax_account = true where tenant_id = '11111111-1111-4111-8111-111111111111' and account_no = '4000'; update core.gl_account set tax_account = false where tenant_id = '11111111-1111-4111-8111-111111111111' and account_no = '4000'$t$,
            '%never reset%');
        select pg_temp.expect_error('company: currency is fixed once the company has postings',
            $t$update core.company set local_currency = 'EUR' where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%fixed once the company has postings%');
        
        -- Account roles (07, 6.3): a role row is a version, never changed, and the account must satisfy the role table
        select pg_temp.expect_error('role: a role row is never updated',
            $t$update core.account_role_assignment set effective_from = now() where tenant_id = '11111111-1111-4111-8111-111111111111' and role_code = 'ROUNDING'$t$, '%append-only%');
        select pg_temp.expect_error('role: a role row is never deleted',
            $t$delete from core.account_role_assignment$t$, '%append-only%');
        select pg_temp.expect_error('role: ROUNDING needs a P&L account',
            $t$insert into core.account_role_assignment (tenant_id, company_id, role_code, account_id, effective_from)
               select tenant_id, company_id, 'ROUNDING', account_id, now() from core.gl_account where account_no = '1000'$t$, '%ACCOUNT_TYPE%');
        select pg_temp.expect_error('role: an account has one role only',
            $t$insert into core.account_role_assignment (tenant_id, company_id, role_code, account_id, effective_from)
               select tenant_id, company_id, 'FX_REALISED', account_id, now() from core.gl_account where account_no = '7900'$t$, '%ONE_ROLE_PER_ACCOUNT%');
        select pg_temp.expect_error('role: a currency row needs an account without another currency',
            $t$update core.gl_account set currency_code = 'EUR' where tenant_id = '11111111-1111-4111-8111-111111111111' and account_no = '7930';
               insert into core.account_role_assignment (tenant_id, company_id, role_code, account_id, effective_from)
               select tenant_id, company_id, 'FX_UNREALISED_GAIN', account_id, now() + interval '1 day' from core.gl_account where account_no = '7930'$t$, '%(CURRENCY)%');
        select pg_temp.expect_error('role: type and open item mode of a role account are fixed',
            $t$update core.gl_account set account_type = 'REVENUE' where tenant_id = '11111111-1111-4111-8111-111111111111' and account_no = '7900'$t$, '%CONFIG.REFERENCED%');
        select pg_temp.expect_error('role: no revalue flag on the retained earnings account',
            $t$update core.gl_account set revalue_flag = true where tenant_id = '11111111-1111-4111-8111-111111111111' and account_no = '8100'$t$, '%REVALUE_FLAG_ON_RETAINED_EARNINGS%');
        
        -- ---------------------------------------------------------------------------------------------------------
        -- 6. Exchange rates are usage-locked
        -- ---------------------------------------------------------------------------------------------------------
        insert into core.exchange_rate (tenant_id, rate_id, rate_type, from_currency, to_currency, valid_from, rate)
        values ('11111111-1111-4111-8111-111111111111', 'cccccccc-0000-4000-8000-000000000001', 'SPOT', 'DKK', 'EUR', date '2026-10-21', 0.1340000000);
        select pg_temp.expect_ok('rate: an unused rate can change',
            $t$update core.exchange_rate set rate = 0.1341 where tenant_id = '11111111-1111-4111-8111-111111111111' and rate_id = 'cccccccc-0000-4000-8000-000000000001'$t$);
        select pg_temp.expect_error('rate: the identity never changes',
            $t$update core.exchange_rate set valid_from = date '2026-10-22' where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%cannot change%');
        select pg_temp.expect_ok('rate: marking it used is allowed',
            $t$update core.exchange_rate set first_used_at = now() where tenant_id = '11111111-1111-4111-8111-111111111111' and rate_id = 'cccccccc-0000-4000-8000-000000000001'$t$);
        select pg_temp.expect_error('rate: a used rate cannot change',
            $t$update core.exchange_rate set rate = 0.2 where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%used rate cannot change%');
        
        -- ---------------------------------------------------------------------------------------------------------
        -- 7. Command roles (they only work with the roles in place: the application uses SET LOCAL ROLE)
        -- ---------------------------------------------------------------------------------------------------------
        select pg_temp.expect_error('role: cmd_post cannot create accounts',
            $t$set local role cmd_post; insert into core.gl_account (tenant_id, company_id, account_no, name, account_type) values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', '9999', 'x', 'ASSET')$t$,
            '%permission denied%');
        select pg_temp.expect_error('role: cmd_post cannot read the contact data of a partner',
            $t$set local role cmd_post; select email from core.business_partner_pii$t$, '%permission denied%');
        select pg_temp.expect_error('role: cmd_period cannot read the personal data of a partner',
            $t$set local role cmd_period; select legal_name from core.business_partner_pii$t$, '%permission denied%');
        select pg_temp.expect_error('role: cmd_clearing cannot read the personal data of a partner',
            $t$set local role cmd_clearing; select legal_name from core.business_partner_pii$t$, '%permission denied%');
        select pg_temp.expect_error('role: cmd_post cannot delete documents',
            $t$set local role cmd_post; delete from core.journal_document$t$, '%permission denied%');
        select pg_temp.expect_error('role: cmd_config cannot post documents',
            $t$set local role cmd_config; select pg_temp.insert_doc(3, sha256('doc2'), sha256('doc3'), 'bbbbbbbb-0000-4000-8000-000000000009', 'GL-2026-000003', 5, 'k9')$t$,
            '%permission denied%');
        select pg_temp.expect_error('role: cmd_post cannot update other columns of a counter',
            $t$set local role cmd_post; update core.number_range_counter set fiscal_year = 2027 where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%permission denied%');
        
        create function pg_temp.head_update_count(p_role text, p_chain text) returns bigint language plpgsql as $$
        declare n bigint;
        begin
            execute format('set local role %I', p_role);
            execute format('update core.chain_head set last_seq = last_seq + 1, last_hash = sha256(''x''), updated_at = now() where tenant_id = ''11111111-1111-4111-8111-111111111111'' and chain_type = %L', p_chain);
            get diagnostics n = row_count;
            reset role;
            return n;
        end $$;
        select pg_temp.expect_count('role: cmd_post can move the LEDGER chain head', $t$select pg_temp.head_update_count('cmd_post', 'LEDGER')$t$, 1);
        select pg_temp.expect_count('role: cmd_post cannot move the PERIOD_EVENT chain head (0 rows)',
            $t$select pg_temp.head_update_count('cmd_post', 'PERIOD_EVENT')$t$, 0);
        select pg_temp.expect_count('role: cmd_period can move the PERIOD_EVENT chain head', $t$select pg_temp.head_update_count('cmd_period', 'PERIOD_EVENT')$t$, 1);
        select pg_temp.expect_count('role: cmd_period cannot move the LEDGER chain head (0 rows)',
            $t$select pg_temp.head_update_count('cmd_period', 'LEDGER')$t$, 0);
        
        -- ---------------------------------------------------------------------------------------------------------
        -- 8. Outbox
        -- ---------------------------------------------------------------------------------------------------------
        create function pg_temp.post_event(p_position bigint, p_move_head boolean) returns void language plpgsql as $$
        begin
            if p_move_head then
                update core.outbox_head set last_position = p_position where tenant_id = '11111111-1111-4111-8111-111111111111';
            end if;
            insert into core.outbox_event (tenant_id, position, event_type, entity_type, entity_key, change, occurred_at, actor_ref, correlation_id)
            values ('11111111-1111-4111-8111-111111111111', p_position, 'ledger.document_posted', 'DOCUMENT', 'x', 'POSTED', now(), 'tester', 'c');
            set constraints all immediate;
            set constraints all deferred;
        end $$;
        select pg_temp.expect_error('outbox: an event beyond the head is rejected', $t$select pg_temp.post_event(1, false)$t$, '%beyond outbox_head%');
        select pg_temp.expect_ok('outbox: an event within the head is accepted', $t$select pg_temp.post_event(1, true)$t$);
        select pg_temp.expect_error('outbox: the head only moves forward',
            $t$update core.outbox_head set last_position = 1 where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%only moves forward%');
        select pg_temp.expect_error('outbox: events cannot be updated', $t$update core.outbox_event set summary = '{}'::jsonb where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%append-only%');
        select pg_temp.expect_error('outbox: the posting role cannot purge',
            $t$set local role cmd_post; delete from core.outbox_event$t$, '%permission denied%');
        select pg_temp.expect_ok('outbox: the retention role can purge', $t$set local role cmd_retention; delete from core.outbox_event$t$);
        
        -- ---------------------------------------------------------------------------------------------------------
        -- change_log (02, 8) and master_change_log (07, 10.1): append-only evidence, shape checks, grants, isolation.
        -- Uses the document bbbbbbbb-...0001 that the posting tests above left in this transaction.
        -- ---------------------------------------------------------------------------------------------------------
        create function pg_temp.cl(p_sql_values text) returns text language sql as $$
            select 'insert into core.change_log (tenant_id, change_set_id, company_id, entity_type, document_id, clearing_id, line_no, '
                || 'field_name, value_type, old_value, new_value, lock_class, period_status, reason_code, changed_by, changed_at, '
                || 'correlation_id, idempotency_key) values (' || p_sql_values || ')'
        $$;
        create function pg_temp.cl_row(p_entity text, p_doc text, p_clearing text, p_line text, p_old text, p_new text,
                                       p_class text, p_status text, p_reason text, p_field text default 'header_text') returns text language sql as $$
            select pg_temp.cl(format('%L, %L, %L, %L, %s, %s, %s, %L, %L, %s, %s, %L, %L, %L, %L, now(), %L, %L',
                '11111111-1111-4111-8111-111111111111', 'cccccccc-0000-4000-8000-000000000001', '22222222-2222-4222-8222-222222222201',
                p_entity, coalesce(quote_literal(p_doc) || '::uuid', 'null'), coalesce(quote_literal(p_clearing) || '::uuid', 'null'),
                coalesce(p_line, 'null'), p_field, 'TEXT', coalesce(quote_literal(p_old), 'null'), coalesce(quote_literal(p_new), 'null'),
                p_class, p_status, p_reason, 'tester', 'corr-cl', 'idem-cl'))
        $$;
        select pg_temp.expect_ok('change_log: the posting role can log an L2 change of a header',
            format($t$set local role cmd_post; %s$t$, pg_temp.cl_row('DOCUMENT', 'bbbbbbbb-0000-4000-8000-000000000001', null, null, null, 'Text', 'L2', 'OPEN', 'CORRECTION')));
        select pg_temp.expect_ok('change_log: a line change names its line',
            format($t$set local role cmd_post; %s$t$, pg_temp.cl_row('LINE', 'bbbbbbbb-0000-4000-8000-000000000001', null, '1', 'a', 'b', 'L2', 'SOFT_CLOSED', 'CORRECTION')));
        select pg_temp.expect_ok('change_log: the retention role can log the L1* overwrite of a legal snapshot',
            format($t$set local role cmd_retention; %s$t$, pg_temp.cl_row('LEGAL_SNAPSHOT', 'bbbbbbbb-0000-4000-8000-000000000001', null, null, 'x', 'y', 'L1*', 'NONE', 'SYSTEM')));
        select pg_temp.expect_error('change_log: the configuration role cannot write it',
            format($t$set local role cmd_config; %s$t$, pg_temp.cl_row('DOCUMENT', 'bbbbbbbb-0000-4000-8000-000000000001', null, null, null, 'Text', 'L2', 'OPEN', 'CORRECTION')),
            '%permission denied%');
        select pg_temp.expect_error('change_log: a line entity without a line number is rejected',
            format($t$set local role cmd_post; %s$t$, pg_temp.cl_row('LINE', 'bbbbbbbb-0000-4000-8000-000000000001', null, null, 'a', 'b', 'L2', 'OPEN', 'CORRECTION')),
            '%violates check constraint%');
        select pg_temp.expect_error('change_log: a header entity with a line number is rejected',
            format($t$set local role cmd_post; %s$t$, pg_temp.cl_row('DOCUMENT', 'bbbbbbbb-0000-4000-8000-000000000001', null, '1', 'a', 'b', 'L2', 'OPEN', 'CORRECTION')),
            '%violates check constraint%');
        select pg_temp.expect_error('change_log: a document and a clearing at once is rejected',
            format($t$set local role cmd_post; %s$t$, pg_temp.cl_row('DOCUMENT', 'bbbbbbbb-0000-4000-8000-000000000001', 'dddddddd-0000-4000-8000-000000000001', null, 'a', 'b', 'L2', 'OPEN', 'CORRECTION')),
            '%violates check constraint%');
        select pg_temp.expect_error('change_log: neither a document nor a clearing is rejected',
            format($t$set local role cmd_post; %s$t$, pg_temp.cl_row('DOCUMENT', null, null, null, 'a', 'b', 'L2', 'OPEN', 'CORRECTION')),
            '%violates check constraint%');
        select pg_temp.expect_error('change_log: an L2 change in a hard-closed period cannot be logged (L3)',
            format($t$set local role cmd_post; %s$t$, pg_temp.cl_row('DOCUMENT', 'bbbbbbbb-0000-4000-8000-000000000001', null, null, 'a', 'b', 'L2', 'HARD_CLOSED', 'CORRECTION')),
            '%violates check constraint%');
        select pg_temp.expect_error('change_log: reason SYSTEM belongs to the L1* overwrite only',
            format($t$set local role cmd_post; %s$t$, pg_temp.cl_row('DOCUMENT', 'bbbbbbbb-0000-4000-8000-000000000001', null, null, 'a', 'b', 'L2', 'OPEN', 'SYSTEM')),
            '%violates check constraint%');
        select pg_temp.expect_error('change_log: L1* is for the legal snapshot only',
            format($t$set local role cmd_retention; %s$t$, pg_temp.cl_row('DOCUMENT', 'bbbbbbbb-0000-4000-8000-000000000001', null, null, 'a', 'b', 'L1*', 'NONE', 'SYSTEM')),
            '%violates check constraint%');
        select pg_temp.expect_error('change_log: a change that changes nothing is rejected',
            format($t$set local role cmd_post; %s$t$, pg_temp.cl_row('DOCUMENT', 'bbbbbbbb-0000-4000-8000-000000000001', null, null, 'a', 'a', 'L2', 'OPEN', 'CORRECTION')),
            '%violates check constraint%');
        select pg_temp.expect_error('change_log: an unknown document is rejected',
            format($t$set local role cmd_post; %s$t$, pg_temp.cl_row('DOCUMENT', 'bbbbbbbb-0000-4000-8000-0000000000ff', null, null, 'a', 'b', 'L2', 'OPEN', 'CORRECTION')),
            '%foreign key%');
        select pg_temp.expect_error('change_log: rows cannot be updated', $t$update core.change_log set reason_text = 'x' where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%append-only%');
        select pg_temp.expect_error('change_log: rows cannot be deleted', $t$delete from core.change_log$t$, '%append-only%');
        select pg_temp.expect_error('change_log: the posting role has no delete', $t$set local role cmd_post; delete from core.change_log$t$, '%permission denied%');
        select pg_temp.expect_error('change_log: truncate is rejected', $t$truncate core.change_log$t$, '%append-only%');
        select pg_temp.expect_count('change_log: a command role reads the rows of its tenant',
            $t$select pg_temp.count_as('cmd_read', 'select count(*) from core.change_log')$t$, 3);
        select set_config('app.tenant_id', '99999999-9999-4999-8999-999999999999', false);
        select pg_temp.expect_count('change_log: tenant B sees none of A''s rows',
            $t$select pg_temp.count_as('cmd_read', 'select count(*) from core.change_log')$t$, 0);
        select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);
        
        -- The L2 guard (0013, F-IMPL-3): header_text, external_reference and line_text change only with a matching log row.
        -- The status of period 10 of 2026, where the document lies, is whatever the tests above left it as.
        create function pg_temp.real_status() returns text language sql as $$
            select status from core.fiscal_period where tenant_id = '11111111-1111-4111-8111-111111111111'
               and company_id = '22222222-2222-4222-8222-222222222201' and fiscal_year = 2026 and period_no = 10
        $$;
        create function pg_temp.l2log(p_entity text, p_line text, p_field text, p_old text, p_new text, p_status text default null) returns text language sql as $$
            select pg_temp.cl_row(p_entity, 'bbbbbbbb-0000-4000-8000-000000000001', null, p_line, p_old, p_new, 'L2',
                                  coalesce(p_status, pg_temp.real_status()), 'CORRECTION', p_field)
        $$;
        select pg_temp.expect_ok('l2 guard: header_text changes with its log row',
            format($t$set local role cmd_post; %s; update core.journal_document set header_text = 'New' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001'$t$,
                pg_temp.l2log('DOCUMENT', null, 'header_text', null, 'New')));
        select pg_temp.expect_ok('l2 guard: external_reference changes with its log row',
            format($t$set local role cmd_post; %s; update core.journal_document set external_reference = 'PO-1' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001'$t$,
                pg_temp.l2log('DOCUMENT', null, 'external_reference', null, 'PO-1')));
        select pg_temp.expect_ok('l2 guard: line_text changes with its log row',
            format($t$set local role cmd_post; %s; update core.journal_line set line_text = 'Line' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001' and line_no = 1$t$,
                pg_temp.l2log('LINE', '1', 'line_text', null, 'Line')));
        select pg_temp.expect_error('l2 guard: the log row must carry the new value',
            format($t$set local role cmd_post; %s; update core.journal_document set header_text = 'Other' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001'$t$,
                pg_temp.l2log('DOCUMENT', null, 'header_text', 'New', 'Wrong')), '%without a matching change_log row%');
        select pg_temp.expect_error('l2 guard: the log row must carry the old value',
            format($t$set local role cmd_post; %s; update core.journal_document set header_text = 'Third' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001'$t$,
                pg_temp.l2log('DOCUMENT', null, 'header_text', 'Not the old one', 'Third')), '%without a matching change_log row%');
        select pg_temp.expect_error('l2 guard: a log row of an earlier transaction does not count',
            format($t$set local role cmd_post; %s; update core.journal_document set header_text = 'Third' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001'$t$,
                replace(pg_temp.l2log('DOCUMENT', null, 'header_text', 'New', 'Third'), 'now()', $q$now() - interval '1 day'$q$)), '%without a matching change_log row%');
        select pg_temp.expect_error('l2 guard: the period status of the log row must be the real one',
            format($t$set local role cmd_post; %s; update core.journal_document set header_text = 'Third' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001'$t$,
                pg_temp.l2log('DOCUMENT', null, 'header_text', 'New', 'Third', case pg_temp.real_status() when 'OPEN' then 'SOFT_CLOSED' else 'OPEN' end)), '%without a matching change_log row%');
        select pg_temp.expect_error('l2 guard: a log row of another field does not count',
            format($t$set local role cmd_post; %s; update core.journal_document set header_text = 'Third' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001'$t$,
                pg_temp.l2log('DOCUMENT', null, 'external_reference', 'PO-1', 'Third')), '%without a matching change_log row%');
        select pg_temp.expect_error('l2 guard: a typed dimension must name a dimension value',
            format($t$set local role cmd_post; %s; update core.journal_line set cost_center_id = 'dd000000-0000-4000-8000-0000000000ee' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001' and line_no = 1$t$,
                pg_temp.l2log('LINE', '1', 'cost_center_id', null, 'dd000000-0000-4000-8000-0000000000ee')), '%DIMENSION_VALUE_INVALID%');
        select pg_temp.expect_error('l2 guard: the posting role has no grant on an L1 column of a line',
            $t$set local role cmd_post; update core.journal_line set account_id = gen_random_uuid() where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001' and line_no = 1$t$,
            '%permission denied%');
        select pg_temp.expect_error('l2 guard: the posting role has no grant on an L1 column of a document',
            format($t$set local role cmd_post; %s; update core.journal_document set header_text = 'Third', document_type = 'AR_INVOICE' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001'$t$,
                pg_temp.l2log('DOCUMENT', null, 'header_text', 'New', 'Third')), '%permission denied%');
        select pg_temp.expect_error('l2 guard: the configuration role cannot change an L2 column',
            $t$set local role cmd_config; update core.journal_document set header_text = 'x' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001'$t$,
            '%permission denied%');
        
        insert into core.command_log (tenant_id, command_log_id, company_id, idempotency_key, command_name, request_fingerprint, actor, correlation_id)
        values ('11111111-1111-4111-8111-111111111111', 'eeeeeeee-0000-4000-8000-000000000001', '22222222-2222-4222-8222-222222222201',
                'mcl-1', 'gl-accounts:update', sha256('x'), 'tester', 'corr-mcl');
        create function pg_temp.mcl(p_action text, p_field text, p_pii boolean, p_old text, p_new text, p_log text default 'eeeeeeee-0000-4000-8000-000000000001')
        returns text language sql as $$
            select format($f$insert into core.master_change_log (tenant_id, change_set_id, entity_type, entity_id, action, field_name, is_pii,
                old_value, new_value, reason_code, changed_by, changed_at, correlation_id, command_log_id)
                values ('11111111-1111-4111-8111-111111111111', 'ffffffff-0000-4000-8000-000000000001', 'GL_ACCOUNT', 'x', %L, %L, %L, %L, %L,
                null, 'tester', now(), 'corr-mcl', %L); set constraints all immediate; set constraints all deferred$f$,
                p_action, p_field, p_pii, p_old, p_new, p_log)
        $$;
        select pg_temp.expect_ok('master_change_log: the configuration role can log a field change',
            format($t$set local role cmd_config; %s$t$, pg_temp.mcl('UPDATE', 'name', false, 'Old', 'New')));
        select pg_temp.expect_ok('master_change_log: a create has no field and no values',
            format($t$set local role cmd_config; %s$t$, pg_temp.mcl('CREATE', null, false, null, null)));
        select pg_temp.expect_ok('master_change_log: a personal field is logged without values',
            format($t$set local role cmd_config; %s$t$, pg_temp.mcl('UPDATE', 'email', true, null, null)));
        select pg_temp.expect_ok('master_change_log: the retention role can log an anonymisation',
            format($t$set local role cmd_retention; %s$t$, pg_temp.mcl('ANONYMISE', 'email', true, null, null)));
        select pg_temp.expect_error('master_change_log: the posting role cannot write it',
            format($t$set local role cmd_post; %s$t$, pg_temp.mcl('UPDATE', 'name', false, 'Old', 'New')), '%permission denied%');
        select pg_temp.expect_error('master_change_log: a personal value is rejected',
            format($t$set local role cmd_config; %s$t$, pg_temp.mcl('UPDATE', 'email', true, 'a@b.dk', null)), '%violates check constraint%');
        select pg_temp.expect_error('master_change_log: an update names its field',
            format($t$set local role cmd_config; %s$t$, pg_temp.mcl('UPDATE', null, false, 'Old', 'New')), '%violates check constraint%');
        select pg_temp.expect_error('master_change_log: a create names no field',
            format($t$set local role cmd_config; %s$t$, pg_temp.mcl('CREATE', 'name', false, null, null)), '%violates check constraint%');
        select pg_temp.expect_error('master_change_log: a deactivation carries no values',
            format($t$set local role cmd_config; %s$t$, pg_temp.mcl('DEACTIVATE', null, false, 'a', 'b')), '%violates check constraint%');
        select pg_temp.expect_error('master_change_log: an update that changes nothing is rejected',
            format($t$set local role cmd_config; %s$t$, pg_temp.mcl('UPDATE', 'name', false, 'Same', 'Same')), '%violates check constraint%');
        select pg_temp.expect_error('master_change_log: an unknown action is rejected',
            format($t$set local role cmd_config; %s$t$, pg_temp.mcl('RENAME', 'name', false, 'a', 'b')), '%violates check constraint%');
        select pg_temp.expect_error('master_change_log: a row needs the command log row of its command at commit',
            format($t$set local role cmd_config; %s$t$, pg_temp.mcl('UPDATE', 'name', false, 'Old', 'New', 'eeeeeeee-0000-4000-8000-0000000000ff')),
            '%foreign key%');
        select pg_temp.expect_error('master_change_log: rows cannot be updated', $t$update core.master_change_log set reason_code = 'X' where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%append-only%');
        select pg_temp.expect_error('master_change_log: rows cannot be deleted', $t$delete from core.master_change_log$t$, '%append-only%');
        select pg_temp.expect_error('master_change_log: truncate is rejected', $t$truncate core.master_change_log$t$, '%append-only%');
        select pg_temp.expect_count('master_change_log: a command role reads the rows of its tenant',
            $t$select pg_temp.count_as('cmd_read', 'select count(*) from core.master_change_log')$t$, 4);
        select set_config('app.tenant_id', '99999999-9999-4999-8999-999999999999', false);
        select pg_temp.expect_count('master_change_log: tenant B sees none of A''s rows',
            $t$select pg_temp.count_as('cmd_read', 'select count(*) from core.master_change_log')$t$, 0);
        select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);
        
        
        -- ---------------------------------------------------------------------------------------------------------
        -- Dimensions (0022, 02, 5.3 and 6, 07, 6.5)
        -- ---------------------------------------------------------------------------------------------------------
        select pg_temp.expect_count('dimension_type: every tenant has the four standard types',
            $t$select count(*) from core.dimension_type where tenant_id = '11111111-1111-4111-8111-111111111111' and kind = 'STANDARD'$t$, 4);
        select pg_temp.expect_error('dimension_type: a standard type cannot be deactivated',
            $t$update core.dimension_type set active = false where tenant_id = '11111111-1111-4111-8111-111111111111' and standard_role = 'PROJECT'$t$, '%violates check constraint%');
        select pg_temp.expect_error('dimension_type: the kind never changes',
            $t$update core.dimension_type set kind = 'FREE', standard_role = null where tenant_id = '11111111-1111-4111-8111-111111111111' and standard_role = 'PROJECT'$t$, '%never change%');
        select pg_temp.expect_error('dimension_type: the code of a standard type never changes',
            $t$update core.dimension_type set type_code = 'PRJ' where tenant_id = '11111111-1111-4111-8111-111111111111' and standard_role = 'PROJECT'$t$, '%never changes%');
        
        insert into core.dimension_type (tenant_id, dimension_type_id, type_code, name, kind, created_by, updated_by)
        values ('11111111-1111-4111-8111-111111111111', 'dd000000-0000-4000-8000-0000000000f1', 'REGION', 'Region', 'FREE', 't', 't');
        insert into core.dimension_value (tenant_id, dimension_value_id, dimension_type_id, value_code, name, valid_from, created_by, updated_by)
        select '11111111-1111-4111-8111-111111111111', v.id::uuid, t.dimension_type_id, v.code, v.code, date '2026-01-01', 't', 't'
          from (values ('dd000000-0000-4000-8000-0000000000a1', 'CC1', 'COST_CENTER'), ('dd000000-0000-4000-8000-0000000000a2', 'PR1', 'PROJECT'),
                       ('dd000000-0000-4000-8000-0000000000a5', 'CC2', 'COST_CENTER')) v (id, code, role)
          join core.dimension_type t on t.tenant_id = '11111111-1111-4111-8111-111111111111' and t.standard_role = v.role;
        insert into core.dimension_value (tenant_id, dimension_value_id, dimension_type_id, value_code, name, valid_from, created_by, updated_by)
        select '11111111-1111-4111-8111-111111111111', v.id::uuid, 'dd000000-0000-4000-8000-0000000000f1', v.code, v.code, date '2026-01-01', 't', 't'
          from (values ('dd000000-0000-4000-8000-0000000000a3', 'NORTH'), ('dd000000-0000-4000-8000-0000000000a4', 'SOUTH')) v (id, code);
        
        select pg_temp.expect_error('dimension_value: a value is not its own parent',
            $t$update core.dimension_value set parent_value_id = dimension_value_id where tenant_id = '11111111-1111-4111-8111-111111111111' and value_code = 'CC1'$t$, '%HIERARCHY_CYCLE%');
        select pg_temp.expect_ok('dimension_value: a parent of the same type',
            $t$update core.dimension_value set parent_value_id = 'dd000000-0000-4000-8000-0000000000a1' where tenant_id = '11111111-1111-4111-8111-111111111111' and value_code = 'CC2'$t$);
        select pg_temp.expect_error('dimension_value: a cycle in the hierarchy is rejected',
            $t$update core.dimension_value set parent_value_id = 'dd000000-0000-4000-8000-0000000000a5' where tenant_id = '11111111-1111-4111-8111-111111111111' and value_code = 'CC1'$t$, '%HIERARCHY_CYCLE%');
        select pg_temp.expect_error('dimension_value: a parent of another type is rejected',
            $t$update core.dimension_value set parent_value_id = 'dd000000-0000-4000-8000-0000000000a2' where tenant_id = '11111111-1111-4111-8111-111111111111' and value_code = 'CC1'$t$, '%foreign key%');
        select pg_temp.expect_error('dimension_value: the end of validity is not before the start',
            $t$update core.dimension_value set valid_to = date '2025-12-31' where tenant_id = '11111111-1111-4111-8111-111111111111' and value_code = 'CC1'$t$, '%violates check constraint%');
        select pg_temp.expect_error('dimension_value: the configuration role has no right to the posting tables',
            $t$set local role cmd_config; insert into core.journal_line_dimension (tenant_id, company_id, document_id, line_no, dimension_type_id, dimension_value_id)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'bbbbbbbb-0000-4000-8000-000000000001', 1,
                       'dd000000-0000-4000-8000-0000000000f1', 'dd000000-0000-4000-8000-0000000000a3')$t$, '%permission denied%');
        select pg_temp.expect_error('dimension_value: the posting role cannot create a value',
            $t$set local role cmd_post; insert into core.dimension_value (tenant_id, dimension_type_id, value_code, name, valid_from, created_by, updated_by)
               values ('11111111-1111-4111-8111-111111111111', 'dd000000-0000-4000-8000-0000000000f1', 'X', 'X', date '2026-01-01', 't', 't')$t$, '%permission denied%');
        select pg_temp.expect_ok('dimension_value: the configuration role creates a value',
            $t$set local role cmd_config; insert into core.dimension_value (tenant_id, dimension_type_id, value_code, name, valid_from, created_by, updated_by)
               values ('11111111-1111-4111-8111-111111111111', 'dd000000-0000-4000-8000-0000000000f1', 'EAST', 'East', date '2026-01-01', 't', 't')$t$);
        
        -- the typed columns of a line (L2, a log row of LINE with the field name)
        select pg_temp.expect_error('typed dimension: a value changes only with its log row',
            $t$set local role cmd_post; update core.journal_line set cost_center_id = 'dd000000-0000-4000-8000-0000000000a1' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001' and line_no = 1$t$,
            '%without a matching change_log row%');
        select pg_temp.expect_ok('typed dimension: a cost center value in cost_center_id with its log row',
            format($t$set local role cmd_post; %s; update core.journal_line set cost_center_id = 'dd000000-0000-4000-8000-0000000000a1' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001' and line_no = 1$t$,
                pg_temp.l2log('LINE', '1', 'cost_center_id', null, 'dd000000-0000-4000-8000-0000000000a1')));
        select pg_temp.expect_error('typed dimension: a project value in cost_center_id is rejected',
            format($t$set local role cmd_post; %s; update core.journal_line set cost_center_id = 'dd000000-0000-4000-8000-0000000000a2' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001' and line_no = 1$t$,
                pg_temp.l2log('LINE', '1', 'cost_center_id', 'dd000000-0000-4000-8000-0000000000a1', 'dd000000-0000-4000-8000-0000000000a2')), '%DIMENSION_VALUE_INVALID%');
        select pg_temp.expect_error('typed dimension: a free value in a typed column is rejected',
            format($t$set local role cmd_post; %s; update core.journal_line set project_id = 'dd000000-0000-4000-8000-0000000000a3' where tenant_id = '11111111-1111-4111-8111-111111111111' and document_id = 'bbbbbbbb-0000-4000-8000-000000000001' and line_no = 1$t$,
                pg_temp.l2log('LINE', '1', 'project_id', null, 'dd000000-0000-4000-8000-0000000000a3')), '%DIMENSION_VALUE_INVALID%');
        select pg_temp.expect_error('typed dimension: a referenced value cannot change its type',
            $t$update core.dimension_value set dimension_type_id = 'dd000000-0000-4000-8000-0000000000f1' where tenant_id = '11111111-1111-4111-8111-111111111111' and value_code = 'CC1'$t$, '%IMMUTABLE_AFTER_POSTING%');
        select pg_temp.expect_ok('typed dimension: a value that is not referenced can change its name',
            $t$update core.dimension_value set name = 'Cost center two' where tenant_id = '11111111-1111-4111-8111-111111111111' and value_code = 'CC2'$t$);
        
        -- the free dimensions of a line
        create function pg_temp.dimlog(p_old text, p_new text) returns text language sql as $$
            select format($q$insert into core.change_log (tenant_id, change_set_id, company_id, entity_type, document_id, line_no, sub_key, field_name, value_type,
                    old_value, new_value, lock_class, period_status, reason_code, changed_by, changed_at, correlation_id, idempotency_key)
                values ('11111111-1111-4111-8111-111111111111', 'cccccccc-0000-4000-8000-000000000002', '22222222-2222-4222-8222-222222222201', 'LINE_DIMENSION',
                    'bbbbbbbb-0000-4000-8000-000000000001', 1, 'dd000000-0000-4000-8000-0000000000f1', 'dimension_value_id', 'ID', %L, %L, 'L2', %L, 'CORRECTION',
                    'tester', now(), 'corr-dim', 'idem-dim')$q$, p_old, p_new, pg_temp.real_status())
        $$;
        select pg_temp.expect_ok('free dimension: the posting role inserts a row for a FREE type',
            $t$set local role cmd_post; insert into core.journal_line_dimension (tenant_id, company_id, document_id, line_no, dimension_type_id, dimension_value_id)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'bbbbbbbb-0000-4000-8000-000000000001', 1,
                       'dd000000-0000-4000-8000-0000000000f1', 'dd000000-0000-4000-8000-0000000000a3')$t$);
        select pg_temp.expect_error('free dimension: one row per line and type',
            $t$set local role cmd_post; insert into core.journal_line_dimension (tenant_id, company_id, document_id, line_no, dimension_type_id, dimension_value_id)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'bbbbbbbb-0000-4000-8000-000000000001', 1,
                       'dd000000-0000-4000-8000-0000000000f1', 'dd000000-0000-4000-8000-0000000000a4')$t$, '%duplicate key%');
        select pg_temp.expect_error('free dimension: a value of another type is rejected',
            $t$set local role cmd_post; insert into core.journal_line_dimension (tenant_id, company_id, document_id, line_no, dimension_type_id, dimension_value_id)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'bbbbbbbb-0000-4000-8000-000000000001', 2,
                       'dd000000-0000-4000-8000-0000000000f1', 'dd000000-0000-4000-8000-0000000000a1')$t$, '%DIMENSION_VALUE_INVALID%');
        select pg_temp.expect_error('free dimension: a standard type is not a free dimension',
            $t$set local role cmd_post; insert into core.journal_line_dimension (tenant_id, company_id, document_id, line_no, dimension_type_id, dimension_value_id)
               select '11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'bbbbbbbb-0000-4000-8000-000000000001', 2, t.dimension_type_id, null
                 from core.dimension_type t where t.standard_role = 'PROJECT'$t$, '%must be of kind FREE%');
        select pg_temp.expect_error('free dimension: the value changes only with its log row',
            $t$set local role cmd_post; update core.journal_line_dimension set dimension_value_id = 'dd000000-0000-4000-8000-0000000000a4' where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%without a matching change_log row%');
        select pg_temp.expect_ok('free dimension: the value changes with its log row',
            format($t$set local role cmd_post; %s; update core.journal_line_dimension set dimension_value_id = 'dd000000-0000-4000-8000-0000000000a4' where tenant_id = '11111111-1111-4111-8111-111111111111' and line_no = 1$t$,
                pg_temp.dimlog('dd000000-0000-4000-8000-0000000000a3', 'dd000000-0000-4000-8000-0000000000a4')));
        select pg_temp.expect_ok('free dimension: a cleared value is a tombstone',
            format($t$set local role cmd_post; %s; update core.journal_line_dimension set dimension_value_id = null where tenant_id = '11111111-1111-4111-8111-111111111111' and line_no = 1$t$,
                pg_temp.dimlog('dd000000-0000-4000-8000-0000000000a4', null)));
        select pg_temp.expect_error('free dimension: the type of a row never changes',
            $t$update core.journal_line_dimension set dimension_type_id = (select dimension_type_id from core.dimension_type where standard_role = 'PROJECT' and tenant_id = '11111111-1111-4111-8111-111111111111')$t$, '%L1 column%');
        select pg_temp.expect_error('free dimension: no delete', $t$delete from core.journal_line_dimension$t$, '%no hard delete%');
        select pg_temp.expect_error('dimension_value: no delete', $t$delete from core.dimension_value$t$, '%no hard delete%');
        select pg_temp.expect_error('dimension_type: no delete', $t$delete from core.dimension_type$t$, '%no hard delete%');
        
        -- account rules and tenant isolation
        select pg_temp.expect_ok('account_dimension_rule: the configuration role sets a rule',
            $t$set local role cmd_config; insert into core.account_dimension_rule (tenant_id, company_id, account_id, dimension_type_id, rule, created_by, updated_by)
               select '11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', '55555555-5555-4555-8555-555555555503', t.dimension_type_id, 'MANDATORY', 't', 't'
                 from core.dimension_type t where t.standard_role = 'COST_CENTER'$t$);
        select pg_temp.expect_error('account_dimension_rule: a rule is MANDATORY, OPTIONAL or FORBIDDEN',
            $t$update core.account_dimension_rule set rule = 'SOMETIMES' where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%violates check constraint%');
        select pg_temp.expect_error('account_dimension_rule: the posting role cannot set a rule',
            $t$set local role cmd_post; update core.account_dimension_rule set rule = 'FORBIDDEN' where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%permission denied%');
        select pg_temp.expect_count('dimensions: a command role reads the rows of its tenant',
            $t$select pg_temp.count_as('cmd_post', 'select (select count(*) from core.dimension_value) + (select count(*) from core.journal_line_dimension) + (select count(*) from core.account_dimension_rule)')$t$, 8);
        select set_config('app.tenant_id', '99999999-9999-4999-8999-999999999999', false);
        select pg_temp.expect_count('dimensions: tenant B sees none of A''s rows',
            $t$select pg_temp.count_as('cmd_post', 'select (select count(*) from core.dimension_value) + (select count(*) from core.journal_line_dimension) + (select count(*) from core.account_dimension_rule)')$t$, 0);
        select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);
        
        
        -- ---------------------------------------------------------------------------------------------------------
        -- VAT configuration (0023, 07, 4, 8.1 to 8.3, 08, 4.1)
        -- ---------------------------------------------------------------------------------------------------------
        select pg_temp.expect_count('eu membership: a command role reads the reference rows',
            $t$select pg_temp.count_as('cmd_read', 'select count(*) from platform.ref_country_eu_membership where country_code = ''DK''')$t$, 1);
        select pg_temp.expect_error('eu membership: a command role cannot write it',
            $t$set local role cmd_config; insert into platform.ref_country_eu_membership (country_code, valid_from) values ('NO', date '2000-01-01')$t$, '%permission denied%');
        select pg_temp.expect_error('eu membership: the end is after the start',
            $t$insert into platform.ref_country_eu_membership (country_code, valid_from, valid_to) values ('NO', date '2000-01-01', date '2000-01-01')$t$, '%violates check constraint%');
        
        insert into core.tax_class (tenant_id, tax_class_id, code, name, created_by, updated_by)
        values ('11111111-1111-4111-8111-111111111111', 'ee000000-0000-4000-8000-0000000000c1', 'GOODS', 'Goods', 't', 't');
        insert into core.company_vat_registration (tenant_id, company_id, registration_id, country_code, vat_id, scheme, filing_frequency, correction_method,
            return_currency, valid_from, created_by, updated_by)
        values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000d1', 'DK', 'DK12345678',
                'STANDARD', 'QUARTERLY', 'ADJUST_NEXT', 'DKK', date '2026-01-01', 't', 't');
        insert into core.tax_return_box (tenant_id, country_code, return_type, box_code, name, created_by, updated_by)
        values ('11111111-1111-4111-8111-111111111111', 'DK', 'STANDARD', 'A', 'Box A', 't', 't'),
               ('11111111-1111-4111-8111-111111111111', 'DK', 'STANDARD', 'B', 'Box B', 't', 't');
        insert into core.tax_code (tenant_id, company_id, tax_code_id, code, description, tax_type, vat_registration_id, created_by, updated_by)
        values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e1', 'U25', 'Output 25', 'OUTPUT',
                'ee000000-0000-4000-8000-0000000000d1', 't', 't'),
               ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e2', 'I25', 'Input 25', 'INPUT',
                'ee000000-0000-4000-8000-0000000000d1', 't', 't'),
               ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e3', 'Z0', 'Zero rated', 'ZERO_RATED',
                'ee000000-0000-4000-8000-0000000000d1', 't', 't');
        
        select pg_temp.expect_error('vat registration: one row per country, scheme and start',
            $t$insert into core.company_vat_registration (tenant_id, company_id, country_code, vat_id, scheme, filing_frequency, correction_method, return_currency, valid_from, created_by, updated_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'DK', 'DK1', 'STANDARD', 'MONTHLY', 'ADJUST_NEXT', 'DKK', date '2026-01-01', 't', 't')$t$, '%duplicate key%');
        select pg_temp.expect_error('vat registration: the scheme is one of the four',
            $t$insert into core.company_vat_registration (tenant_id, company_id, country_code, vat_id, scheme, filing_frequency, correction_method, return_currency, valid_from, created_by, updated_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'SE', 'SE1', 'OSS', 'MONTHLY', 'ADJUST_NEXT', 'SEK', date '2026-01-01', 't', 't')$t$, '%violates check constraint%');
        select pg_temp.expect_error('vat registration: the country and the scheme are fixed once a tax code uses it',
            $t$update core.company_vat_registration set country_code = 'DE' where registration_id = 'ee000000-0000-4000-8000-0000000000d1'$t$, '%IMMUTABLE_AFTER_POSTING%');
        select pg_temp.expect_ok('vat registration: the filing frequency can change',
            $t$update core.company_vat_registration set filing_frequency = 'MONTHLY' where registration_id = 'ee000000-0000-4000-8000-0000000000d1'$t$);
        select pg_temp.expect_error('tax code: the type is one of four',
            $t$update core.tax_code set tax_type = 'SALES' where code = 'U25'$t$, '%violates check constraint%');
        
        -- the first versions: the VAT accounts become tax accounts, the system does it
        select pg_temp.expect_ok('tax code version: an output code with its account',
            $t$set local role cmd_config; insert into core.tax_code_version (tenant_id, company_id, tax_code_id, valid_from, rate, vat_account_id, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e1', date '2026-01-01', 25,
                       '55555555-5555-4555-8555-555555555501', 't')$t$);
        select pg_temp.expect_count('tax code version: the VAT account is marked as a tax account',
            $t$select count(*) from core.gl_account where account_id = '55555555-5555-4555-8555-555555555501' and tax_account$t$, 1);
        select pg_temp.expect_error('tax code version: a tax account is never reset',
            $t$update core.gl_account set tax_account = false where account_id = '55555555-5555-4555-8555-555555555501'$t$, '%never reset%');
        select pg_temp.expect_error('tax code version: a version starts after the latest one',
            $t$insert into core.tax_code_version (tenant_id, company_id, tax_code_id, valid_from, rate, vat_account_id, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e1', date '2026-01-01', 25,
                       '55555555-5555-4555-8555-555555555501', 't')$t$, '%VALID_FROM_NOT_LATER%');
        select pg_temp.expect_ok('tax code version: a later version, also an end-version',
            $t$insert into core.tax_code_version (tenant_id, company_id, tax_code_id, valid_from, valid_to, rate, vat_account_id, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e1', date '2026-07-01', date '2026-12-31', 24,
                       '55555555-5555-4555-8555-555555555501', 't')$t$);
        select pg_temp.expect_error('tax code version: a version cannot be updated',
            $t$update core.tax_code_version set rate = 20$t$, '%append-only%');
        select pg_temp.expect_error('tax code version: the rate of a zero-rated code is 0',
            $t$insert into core.tax_code_version (tenant_id, company_id, tax_code_id, valid_from, rate, vat_account_id, en16931_vat_category, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e3', date '2026-01-01', 5,
                       '55555555-5555-4555-8555-555555555501', 'Z', 't')$t$, '%rate of an exempt or zero-rated code is 0%');
        select pg_temp.expect_error('tax code version: a deductible share belongs to an input code',
            $t$insert into core.tax_code_version (tenant_id, company_id, tax_code_id, valid_from, rate, vat_account_id, deductible_pct, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e1', date '2027-01-01', 25,
                       '55555555-5555-4555-8555-555555555501', 50, 't')$t$, '%DEDUCTION_ON_NON_INPUT_CODE%');
        select pg_temp.expect_error('tax code version: the VAT account is a balance sheet account',
            $t$insert into core.tax_code_version (tenant_id, company_id, tax_code_id, valid_from, rate, vat_account_id, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e2', date '2026-01-01', 25,
                       '55555555-5555-4555-8555-555555555502', 't')$t$, '%balance sheet account%');
        select pg_temp.expect_error('tax code version: reverse charge needs its counter account',
            $t$insert into core.tax_code_version (tenant_id, company_id, tax_code_id, valid_from, rate, vat_account_id, reverse_charge, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e2', date '2026-01-01', 25,
                       '55555555-5555-4555-8555-555555555501', true, 't')$t$, '%violates check constraint%');
        select pg_temp.expect_error('tax code: the type is fixed once the code has a version',
            $t$update core.tax_code set tax_type = 'INPUT' where code = 'U25'$t$, '%IMMUTABLE_AFTER_POSTING%');
        select pg_temp.expect_ok('tax code: a code can be described again',
            $t$update core.tax_code set description = 'Output VAT 25' where code = 'U25'$t$);
        
        -- the boxes of a version
        select pg_temp.expect_ok('tax code version box: a box of the country of the registration',
            $t$set local role cmd_config; insert into core.tax_code_version_box (tenant_id, company_id, tax_code_id, valid_from, line_side, return_type, box_code, amount_kind, sign)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e1', date '2026-01-01', 'PRIMARY', 'STANDARD', 'A', 'BASE', 1)$t$);
        select pg_temp.expect_error('tax code version box: a box that does not exist for the country',
            $t$insert into core.tax_code_version_box (tenant_id, company_id, tax_code_id, valid_from, line_side, return_type, box_code, amount_kind, sign)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e1', date '2026-01-01', 'PRIMARY', 'STANDARD', 'ZZ', 'BASE', 1)$t$, '%does not exist for the country%');
        select pg_temp.expect_error('tax code version box: the counter side needs a reverse-charge version',
            $t$insert into core.tax_code_version_box (tenant_id, company_id, tax_code_id, valid_from, line_side, return_type, box_code, amount_kind, sign)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e1', date '2026-01-01', 'COUNTER', 'STANDARD', 'B', 'TAX', -1)$t$, '%counter side%');
        select pg_temp.expect_error('tax code version box: the sign is 1 or -1',
            $t$insert into core.tax_code_version_box (tenant_id, company_id, tax_code_id, valid_from, line_side, return_type, box_code, amount_kind, sign)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e1', date '2026-01-01', 'PRIMARY', 'STANDARD', 'B', 'TAX', 2)$t$, '%violates check constraint%');
        select pg_temp.expect_error('tax code version box: a box cannot be updated', $t$update core.tax_code_version_box set sign = -1$t$, '%append-only%');
        select pg_temp.expect_error('vat: no delete of a code', $t$delete from core.tax_code$t$, '%no hard delete%');
        select pg_temp.expect_error('vat: no delete of a registration', $t$delete from core.company_vat_registration$t$, '%no hard delete%');
        select pg_temp.expect_error('vat: the posting role cannot write a tax code',
            $t$set local role cmd_post; update core.tax_code set description = 'x' where code = 'U25'$t$, '%permission denied%');
        select pg_temp.expect_error('gl_account: the default tax class names a tax class of the tenant',
            $t$update core.gl_account set default_tax_class_id = gen_random_uuid() where account_no = '1000'$t$, '%foreign key%');
        select pg_temp.expect_ok('gl_account: the default tax class of the tenant',
            $t$update core.gl_account set default_tax_class_id = 'ee000000-0000-4000-8000-0000000000c1' where tenant_id = '11111111-1111-4111-8111-111111111111' and account_no = '1000'$t$);
        select pg_temp.expect_count('vat: a command role reads the rows of its tenant',
            $t$select pg_temp.count_as('cmd_post', 'select (select count(*) from core.tax_code) + (select count(*) from core.tax_code_version) + (select count(*) from core.tax_code_version_box) + (select count(*) from core.tax_class) + (select count(*) from core.tax_return_box) + (select count(*) from core.company_vat_registration)')$t$, 10);
        select set_config('app.tenant_id', '99999999-9999-4999-8999-999999999999', false);
        select pg_temp.expect_count('vat: tenant B sees none of A''s rows',
            $t$select pg_temp.count_as('cmd_post', 'select (select count(*) from core.tax_code) + (select count(*) from core.tax_code_version) + (select count(*) from core.tax_class) + (select count(*) from core.tax_return_box) + (select count(*) from core.company_vat_registration)')$t$, 0);
        select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);
        
        -- ---------------------------------------------------------------------------------------------------------
        -- VAT determination rules and tax lines (0024, 07, 8.4, 02, 7, 08, 6.7)
        -- ---------------------------------------------------------------------------------------------------------
        select pg_temp.expect_ok('rule: a version of a new rule',
            $t$set local role cmd_config; insert into core.tax_determination_rule (tenant_id, company_id, rule_id, valid_from, priority, tax_code_id, destination_country, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000f1', date '2026-01-01', 10, 'ee000000-0000-4000-8000-0000000000e1', 'DK', 't')$t$);
        select pg_temp.expect_ok('rule alternative: a code a caller may supply instead',
            $t$set local role cmd_config; insert into core.tax_determination_alternative (tenant_id, company_id, rule_id, valid_from, alt_tax_code_id)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000f1', date '2026-01-01', 'ee000000-0000-4000-8000-0000000000e3')$t$);
        select pg_temp.expect_error('rule: a version starts after the latest one',
            $t$insert into core.tax_determination_rule (tenant_id, company_id, rule_id, valid_from, priority, tax_code_id, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000f1', date '2026-01-01', 10, 'ee000000-0000-4000-8000-0000000000e1', 't')$t$, '%VALID_FROM_NOT_LATER%');
        select pg_temp.expect_error('rule: an earlier version cannot be added',
            $t$insert into core.tax_determination_rule (tenant_id, company_id, rule_id, valid_from, priority, tax_code_id, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000f1', date '2025-12-01', 10, 'ee000000-0000-4000-8000-0000000000e1', 't')$t$, '%VALID_FROM_NOT_LATER%');
        select pg_temp.expect_error('rule: the EU key is a flag, the status one of two',
            $t$insert into core.tax_determination_rule (tenant_id, company_id, rule_id, valid_from, priority, tax_code_id, partner_vat_status, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', gen_random_uuid(), date '2026-01-01', 10, 'ee000000-0000-4000-8000-0000000000e1', 'MAYBE', 't')$t$, '%violates check constraint%');
        select pg_temp.expect_error('rule: the code is a code of the company',
            $t$insert into core.tax_determination_rule (tenant_id, company_id, rule_id, valid_from, priority, tax_code_id, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', gen_random_uuid(), date '2026-01-01', 10, gen_random_uuid(), 't')$t$, '%foreign key%');
        select pg_temp.expect_error('rule: a version cannot be updated', $t$update core.tax_determination_rule set priority = 5$t$, '%append-only%');
        select pg_temp.expect_error('rule alternative: a row cannot be updated', $t$update core.tax_determination_alternative set alt_tax_code_id = alt_tax_code_id$t$, '%append-only%');
        select pg_temp.expect_error('rule: no delete', $t$delete from core.tax_determination_rule$t$, '%no hard delete%');
        select pg_temp.expect_error('rule: the posting role cannot write a rule',
            $t$set local role cmd_post; insert into core.tax_determination_rule (tenant_id, company_id, rule_id, valid_from, priority, tax_code_id, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', gen_random_uuid(), date '2026-01-01', 10, 'ee000000-0000-4000-8000-0000000000e1', 't')$t$, '%permission denied%');
        select pg_temp.expect_error('partner registration: the status is one of two',
            $t$insert into core.partner_tax_registration (tenant_id, partner_id, country_code, valid_from, vat_status, created_by, updated_by)
               values ('11111111-1111-4111-8111-111111111111', gen_random_uuid(), 'DE', date '2026-01-01', 'MAYBE', 't', 't')$t$, '%violates check constraint%');
        
        -- a tax account accepts only tax lines (08, 6.7), whoever writes the line
        select pg_temp.expect_error('tax account: a base line cannot post on it',
            $t$insert into core.journal_line (tenant_id, company_id, document_id, line_no, ledger_id, line_type, account_id, posting_date, fiscal_year, fiscal_period,
                   amount_tc, amount_lc, currency_lc, rate_lc, amount_gc, currency_gc, rate_gc, rate_type, rate_date)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'bbbbbbbb-0000-4000-8000-000000000001', 7, '44444444-4444-4444-8444-444444444401', 'BASE', '55555555-5555-4555-8555-555555555501',
                   date '2026-10-21', 2026, 10, 0, 0, 'DKK', 1, 0, 'EUR', 0.134, 'SPOT', date '2026-10-21')$t$, '%TAX_ACCOUNT_DIRECT_POSTING%');
        select pg_temp.expect_ok('tax account: a tax line can',
            $t$insert into core.journal_line (tenant_id, company_id, document_id, line_no, ledger_id, line_type, account_id, posting_date, fiscal_year, fiscal_period,
                   amount_tc, amount_lc, currency_lc, rate_lc, amount_gc, currency_gc, rate_gc, rate_type, rate_date)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'bbbbbbbb-0000-4000-8000-000000000001', 7, '44444444-4444-4444-8444-444444444401', 'TAX', '55555555-5555-4555-8555-555555555501',
                   date '2026-10-21', 2026, 10, 0, 0, 'DKK', 1, 0, 'EUR', 0.134, 'SPOT', date '2026-10-21')$t$);
        select pg_temp.expect_error('tax line: a TAX line without its detail is refused at commit',
            $t$set constraints all immediate$t$, '%has no tax detail%');
        select pg_temp.expect_error('tax detail: only a TAX line has it',
            $t$insert into core.journal_line_tax (tenant_id, company_id, document_id, line_no, tax_code_id, tax_code_version_id, tax_type, tax_rate, base_amount_tc, base_amount_lc,
                   base_amount_gc, determined_tax_code_id, origin_country, destination_country, tax_date, vat_currency, vat_base_amount, vat_tax_amount, vat_rate, is_override,
                   rounding_mode, origin_eu, destination_eu, deductible_pct, deduction_share, gross_tax_amount_tc)
               select '11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'bbbbbbbb-0000-4000-8000-000000000001', 1, tax_code_id, tax_code_version_id, 'OUTPUT', 25, 0, 0, 0, tax_code_id, 'DK', 'DK', date '2026-10-21', 'DKK',
                   0, 0, 1, false, 'PER_DOCUMENT', true, true, 100, 100, 0 from core.tax_code_version where tax_code_id = 'ee000000-0000-4000-8000-0000000000e1' limit 1$t$, '%is not a TAX line%');
        select pg_temp.expect_ok('tax detail: the detail of a TAX line, written by the posting role',
            $t$set local role cmd_post; insert into core.journal_line_tax (tenant_id, company_id, document_id, line_no, tax_code_id, tax_code_version_id, tax_type, tax_rate, base_amount_tc, base_amount_lc,
                   base_amount_gc, determined_tax_code_id, origin_country, destination_country, tax_date, vat_currency, vat_base_amount, vat_tax_amount, vat_rate, is_override,
                   rounding_mode, origin_eu, destination_eu, deductible_pct, deduction_share, gross_tax_amount_tc)
               select '11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'bbbbbbbb-0000-4000-8000-000000000001', 7, tax_code_id, tax_code_version_id, 'OUTPUT', 25, 0, 0, 0, tax_code_id, 'DK', 'DK', date '2026-10-21', 'DKK',
                   0, 0, 1, false, 'PER_DOCUMENT', true, true, 100, 100, 0 from core.tax_code_version where tax_code_id = 'ee000000-0000-4000-8000-0000000000e1' limit 1$t$);
        select pg_temp.expect_ok('tax line: the commit check finds the detail', $t$set constraints all immediate$t$);
        select pg_temp.expect_error('tax detail: it cannot be updated', $t$update core.journal_line_tax set tax_rate = 20$t$, '%append-only%');
        select pg_temp.expect_error('tax detail: no delete', $t$delete from core.journal_line_tax$t$, '%no hard delete%');
        select pg_temp.expect_error('tax detail: the configuration role cannot write it',
            $t$set local role cmd_config; delete from core.journal_line_tax_base$t$, '%permission denied%');
        select pg_temp.expect_count('tax detail: a command role reads the rows of its tenant',
            $t$select pg_temp.count_as('cmd_post', 'select (select count(*) from core.tax_determination_rule) + (select count(*) from core.tax_determination_alternative) + (select count(*) from core.journal_line_tax)')$t$, 3);
        select set_config('app.tenant_id', '99999999-9999-4999-8999-999999999999', false);
        select pg_temp.expect_count('tax detail: tenant B sees none of A''s rows',
            $t$select pg_temp.count_as('cmd_post', 'select (select count(*) from core.tax_determination_rule) + (select count(*) from core.tax_determination_alternative) + (select count(*) from core.journal_line_tax) + (select count(*) from core.partner_tax_registration)')$t$, 0);
        select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);
        
        -- ---------------------------------------------------------------------------------------------------------
        -- Deduction keys and rates (0025, 07, 8.6, 19, 3.2)
        -- ---------------------------------------------------------------------------------------------------------
        select pg_temp.expect_ok('deduction key: a key of a registration',
            $t$set local role cmd_config; insert into core.vat_deduction_key (tenant_id, company_id, registration_id, key_code, kind, created_by, updated_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000d1', 'PRORATA', 'PRO_RATA', 't', 't')$t$);
        select pg_temp.expect_error('deduction key: one key code per registration',
            $t$insert into core.vat_deduction_key (tenant_id, company_id, registration_id, key_code, kind, created_by, updated_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000d1', 'PRORATA', 'AREA', 't', 't')$t$, '%duplicate key%');
        select pg_temp.expect_error('deduction key: the kind is one of four',
            $t$insert into core.vat_deduction_key (tenant_id, company_id, registration_id, key_code, kind, created_by, updated_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000d1', 'X', 'OTHER', 't', 't')$t$, '%violates check constraint%');
        select pg_temp.expect_ok('deduction rate: a rate of the key',
            $t$set local role cmd_config; insert into core.vat_deduction_rate (tenant_id, company_id, registration_id, key_code, valid_from, rate_pct, rate_status, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000d1', 'PRORATA', date '2026-01-01', 80, 'PROVISIONAL', 't')$t$);
        select pg_temp.expect_error('deduction rate: a rate starts after the latest one',
            $t$insert into core.vat_deduction_rate (tenant_id, company_id, registration_id, key_code, valid_from, rate_pct, rate_status, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000d1', 'PRORATA', date '2025-01-01', 70, 'FINAL', 't')$t$, '%VALID_FROM_NOT_LATER%');
        select pg_temp.expect_error('deduction rate: the rate is 0 to 100',
            $t$insert into core.vat_deduction_rate (tenant_id, company_id, registration_id, key_code, valid_from, rate_pct, rate_status, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000d1', 'PRORATA', date '2026-02-01', 101, 'FINAL', 't')$t$, '%violates check constraint%');
        select pg_temp.expect_error('deduction rate: a rate cannot be updated', $t$update core.vat_deduction_rate set rate_pct = 10$t$, '%append-only%');
        select pg_temp.expect_error('deduction rate: no delete', $t$delete from core.vat_deduction_rate$t$, '%no hard delete%');
        select pg_temp.expect_error('deduction key: the kind is fixed once a rate exists',
            $t$update core.vat_deduction_key set kind = 'AREA' where key_code = 'PRORATA'$t$, '%DEDUCTION_KEY_REFERENCED%');
        select pg_temp.expect_error('deduction key: no delete', $t$delete from core.vat_deduction_key$t$, '%no hard delete%');
        select pg_temp.expect_error('deduction key: the posting role cannot write a key',
            $t$set local role cmd_post; insert into core.vat_deduction_key (tenant_id, company_id, registration_id, key_code, kind, created_by, updated_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000d1', 'Y', 'AREA', 't', 't')$t$, '%permission denied%');
        select pg_temp.expect_error('tax code version: a key of the registration is needed',
            $t$insert into core.tax_code_version (tenant_id, company_id, tax_code_id, valid_from, rate, vat_account_id, deduction_key, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e2', date '2026-01-01', 25, '55555555-5555-4555-8555-555555555501', 'NOPE', 't')$t$, '%DEDUCTION_KEY_UNKNOWN%');
        select pg_temp.expect_ok('tax code version: a version of an input code that names a key',
            $t$insert into core.tax_code_version (tenant_id, company_id, tax_code_id, valid_from, rate, vat_account_id, deduction_key, deductible_pct, created_by)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-0000000000e2', date '2026-01-01', 25, '55555555-5555-4555-8555-555555555501', 'PRORATA', 50, 't')$t$);
        select pg_temp.expect_count('deduction key: a command role reads the rows of its tenant',
            $t$select pg_temp.count_as('cmd_post', 'select (select count(*) from core.vat_deduction_key) + (select count(*) from core.vat_deduction_rate)')$t$, 2);
        select set_config('app.tenant_id', '99999999-9999-4999-8999-999999999999', false);
        select pg_temp.expect_count('deduction key: tenant B sees none of A''s rows',
            $t$select pg_temp.count_as('cmd_post', 'select (select count(*) from core.vat_deduction_key) + (select count(*) from core.vat_deduction_rate)')$t$, 0);
        select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);
        
        -- ---------------------------------------------------------------------------------------------------------
        -- VAT returns (0026, 08, 6.3 to 6.7)
        -- ---------------------------------------------------------------------------------------------------------
        select pg_temp.expect_ok('vat return: the posting role writes the snapshot of a return',
            $t$set local role cmd_post; set constraints all deferred;
               insert into core.chain_head (tenant_id, company_id, chain_type, scope_key, last_seq, last_hash, hash_version)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'VAT_RETURN', '', 0,
                       sha256(convert_to('genesis|11111111-1111-4111-8111-111111111111|22222222-2222-4222-8222-222222222201|VAT_RETURN|', 'UTF8')), 2);
               insert into core.vat_return (tenant_id, company_id, return_id, registration_id, return_type, fiscal_year, vat_period_no, period_start_date, period_end_date,
                   return_kind, return_seq, prepared_at, prepared_by, correlation_id, idempotency_key, tax_line_count, late_line_count, snapshot_digest, chain_seq, prev_hash, row_hash, hash_version)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ff000000-0000-4000-8000-000000000001', 'ee000000-0000-4000-8000-0000000000d1',
                       'STANDARD', 2026, 1, date '2026-01-01', date '2026-03-31', 'ORIGINAL', 1, now(), 't', 'c', 'vat-k1', 0, 0, decode(repeat('00', 32), 'hex'), 1,
                       sha256(convert_to('genesis|11111111-1111-4111-8111-111111111111|22222222-2222-4222-8222-222222222201|VAT_RETURN|', 'UTF8')), decode(repeat('11', 32), 'hex'), 2);
               update core.chain_head set last_seq = 1, last_hash = decode(repeat('11', 32), 'hex'), updated_at = now() where chain_type = 'VAT_RETURN';
               set constraints all immediate$t$);
        select pg_temp.expect_error('vat return: an original is the first return of its period',
            $t$insert into core.vat_return (tenant_id, company_id, return_id, registration_id, return_type, fiscal_year, vat_period_no, period_start_date, period_end_date,
                   return_kind, return_seq, prepared_at, prepared_by, correlation_id, idempotency_key, tax_line_count, late_line_count, snapshot_digest, chain_seq, prev_hash, row_hash, hash_version)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ff000000-0000-4000-8000-000000000002', 'ee000000-0000-4000-8000-0000000000d1',
                       'STANDARD', 2026, 1, date '2026-01-01', date '2026-03-31', 'ORIGINAL', 2, now(), 't', 'c', 'vat-k2', 0, 0, decode(repeat('00', 32), 'hex'), 2,
                       decode(repeat('11', 32), 'hex'), decode(repeat('22', 32), 'hex'), 2)$t$, '%violates check constraint%');
        select pg_temp.expect_error('vat return: a replacement names the return it replaces',
            $t$insert into core.vat_return (tenant_id, company_id, return_id, registration_id, return_type, fiscal_year, vat_period_no, period_start_date, period_end_date,
                   return_kind, return_seq, prepared_at, prepared_by, correlation_id, idempotency_key, tax_line_count, late_line_count, snapshot_digest, chain_seq, prev_hash, row_hash, hash_version)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ff000000-0000-4000-8000-000000000003', 'ee000000-0000-4000-8000-0000000000d1',
                       'STANDARD', 2026, 1, date '2026-01-01', date '2026-03-31', 'REPLACEMENT', 2, now(), 't', 'c', 'vat-k3', 0, 0, decode(repeat('00', 32), 'hex'), 2,
                       decode(repeat('11', 32), 'hex'), decode(repeat('22', 32), 'hex'), 2)$t$, '%violates check constraint%');
        select pg_temp.expect_error('vat return: the idempotency key is unique',
            $t$insert into core.vat_return (tenant_id, company_id, return_id, registration_id, return_type, fiscal_year, vat_period_no, period_start_date, period_end_date,
                   return_kind, return_seq, prepared_at, prepared_by, correlation_id, idempotency_key, tax_line_count, late_line_count, snapshot_digest, chain_seq, prev_hash, row_hash, hash_version)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ff000000-0000-4000-8000-000000000004', 'ee000000-0000-4000-8000-0000000000d1',
                       'STANDARD', 2026, 2, date '2026-04-01', date '2026-06-30', 'ORIGINAL', 1, now(), 't', 'c', 'vat-k1', 0, 0, decode(repeat('00', 32), 'hex'), 2,
                       decode(repeat('11', 32), 'hex'), decode(repeat('22', 32), 'hex'), 2)$t$, '%duplicate key%');
        select pg_temp.expect_error('vat return: the configuration role cannot write a return',
            $t$set local role cmd_config; update core.vat_return set filed_by = 'x'$t$, '%permission denied%');
        select pg_temp.expect_error('vat return: the posting role cannot change an L1 column',
            $t$set local role cmd_post; update core.vat_return set return_seq = 5$t$, '%permission denied%');
        select pg_temp.expect_error('vat return: an L1 column cannot change', $t$update core.vat_return set return_seq = 5$t$, '%L1 column%');
        select pg_temp.expect_error('vat return: a filing is set together or not at all',
            $t$set local role cmd_post; update core.vat_return set filing_reference = 'F1' where return_id = 'ff000000-0000-4000-8000-000000000001'$t$, '%violates check constraint%');
        select pg_temp.expect_ok('vat return: the filing is recorded',
            $t$set local role cmd_post; update core.vat_return set filing_reference = 'F1', filed_at = now(), filed_by = 't' where return_id = 'ff000000-0000-4000-8000-000000000001'$t$);
        select pg_temp.expect_error('vat return: a filing is recorded once',
            $t$set local role cmd_post; update core.vat_return set filing_reference = 'F2', filed_at = now(), filed_by = 't' where return_id = 'ff000000-0000-4000-8000-000000000001'$t$, '%VAT.ALREADY_FILED%');
        select pg_temp.expect_error('vat return: no delete', $t$delete from core.vat_return$t$, '%no hard delete%');
        select pg_temp.expect_ok('vat return line: a box row',
            $t$set local role cmd_post; insert into core.vat_return_line (tenant_id, company_id, return_id, line_no, row_type, box_code, currency_code, base_amount, tax_amount, line_count)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ff000000-0000-4000-8000-000000000001', 1, 'BOX', 'B1', 'DKK', 100, 25, 1)$t$);
        select pg_temp.expect_error('vat return line: a box row has no partner or country',
            $t$insert into core.vat_return_line (tenant_id, company_id, return_id, line_no, row_type, box_code, country_code, currency_code, base_amount, tax_amount, line_count)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ff000000-0000-4000-8000-000000000001', 2, 'BOX', 'B2', 'DK', 'DKK', 100, 25, 1)$t$, '%violates check constraint%');
        select pg_temp.expect_error('vat return line: a row is never changed', $t$update core.vat_return_line set tax_amount = 0$t$, '%append-only%');
        select pg_temp.expect_error('vat return line: no delete', $t$delete from core.vat_return_line$t$, '%no hard delete%');
        select pg_temp.expect_error('vat return: a settlement line belongs to a settlement document',
            $t$insert into core.journal_line (tenant_id, company_id, document_id, line_no, ledger_id, line_type, account_id, posting_date, fiscal_year, fiscal_period, amount_tc, amount_lc, currency_lc, rate_lc,
                   amount_gc, currency_gc, rate_gc, rate_type, rate_date)
               select tenant_id, company_id, document_id, 99, ledger_id, 'VAT_SETTLEMENT', account_id, posting_date, fiscal_year, fiscal_period, 0, 0, currency_lc, 1, 0, currency_gc, 1, 'DERIVED', posting_date
                 from core.journal_line where line_no = 1 limit 1$t$, '%VAT_SETTLEMENT%');
        select pg_temp.expect_error('vat settlement role: it is per VAT registration',
            $t$insert into core.account_role_assignment (tenant_id, company_id, assignment_id, role_code, account_id, effective_from)
               values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', gen_random_uuid(), 'VAT_SETTLEMENT', '55555555-5555-4555-8555-555555555501', now())$t$, '%ROLE_ACCOUNT_RULE_VIOLATED%');
        select pg_temp.expect_count('vat return: a command role reads the rows of its tenant',
            $t$select pg_temp.count_as('cmd_read', 'select (select count(*) from core.vat_return) + (select count(*) from core.vat_return_line)')$t$, 2);
        select set_config('app.tenant_id', '99999999-9999-4999-8999-999999999999', false);
        select pg_temp.expect_count('vat return: tenant B sees none of A''s rows',
            $t$select pg_temp.count_as('cmd_read', 'select (select count(*) from core.vat_return) + (select count(*) from core.vat_return_line)')$t$, 0);
        select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);
        
        -- ---------------------------------------------------------------------------------------------------------
-- ---------------------------------------------------------------------------------------------------------
-- Tax evidence (0027, 08, 5.3)
-- ---------------------------------------------------------------------------------------------------------
select pg_temp.expect_error('tax evidence: a row needs a change_log row of its transaction',
    $t$set local role cmd_post; insert into core.journal_line_tax_evidence (tenant_id, company_id, document_id, line_no, evidence_no, evidence_type, reference)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', gen_random_uuid(), 1, 1, 'OTHER', 'R1')$t$, '%change_log row%');
select pg_temp.expect_error('tax evidence: the first evidence number is 1',
    $t$insert into core.journal_line_tax_evidence (tenant_id, company_id, document_id, line_no, evidence_no, evidence_type, reference)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', gen_random_uuid(), 1, 3, 'OTHER', 'R1')$t$, '%next evidence_no%');
select pg_temp.expect_error('tax evidence: the configuration role cannot add a row',
    $t$set local role cmd_config; insert into core.journal_line_tax_evidence (tenant_id, company_id, document_id, line_no, evidence_no, evidence_type, reference)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', gen_random_uuid(), 1, 1, 'OTHER', 'R1')$t$, '%permission denied%');
select pg_temp.expect_count('tax evidence: changes and deletes are rejected by a trigger',
    $t$select count(*) from pg_trigger where tgrelid = 'core.journal_line_tax_evidence'::regclass and tgname in ('journal_line_tax_evidence_append_only', 'journal_line_tax_evidence_no_truncate')$t$, 2);
select pg_temp.expect_error('change_log: a hard-closed period is logged for evidence only',
    $t$insert into core.change_log (tenant_id, change_set_id, company_id, entity_type, document_id, field_name, value_type, old_value, new_value, lock_class, period_status, reason_code, changed_by, changed_at, correlation_id, idempotency_key)
       values ('11111111-1111-4111-8111-111111111111', gen_random_uuid(), '22222222-2222-4222-8222-222222222201', 'DOCUMENT', gen_random_uuid(), 'header_text', 'TEXT', null, 'x', 'L2', 'HARD_CLOSED', 'CORRECTION', 't', now(), 'c', 'k')$t$, '%violates check constraint%');

-- ---------------------------------------------------------------------------------------------------------
-- The record of a package apply (0028, 18, 7.1)
-- ---------------------------------------------------------------------------------------------------------
select pg_temp.expect_ok('applied package: a record and its item',
    $t$set constraints all deferred; insert into core.applied_config_package (tenant_id, applied_id, company_id, package_code, package_version, country_code, kind, state, manifest_digest, inputs_digest, item_count, created_count, applied_by)
       values ('11111111-1111-4111-8111-111111111111', 'dd000000-0000-4000-8000-000000000001', '22222222-2222-4222-8222-222222222201', 'DK', '0.4.1', 'DK', 'COUNTRY', 'DRAFT', repeat('a', 64), repeat('b', 8), 1, 1, 't');
       insert into core.applied_config_package_item (tenant_id, applied_id, item_no, item_id, entity_type, entity_id, action)
       values ('11111111-1111-4111-8111-111111111111', 'dd000000-0000-4000-8000-000000000001', 1, 'DK-TAX-S01', 'TAX_CODE', null, 'CREATED')$t$);
select pg_temp.expect_error('applied package: the action is one of five',
    $t$insert into core.applied_config_package_item (tenant_id, applied_id, item_no, item_id, entity_type, action)
       values ('11111111-1111-4111-8111-111111111111', 'dd000000-0000-4000-8000-000000000001', 2, 'X', 'TAX_CODE', 'GUESSED')$t$, '%violates check constraint%');
select pg_temp.expect_error('applied package: an item belongs to a record',
    $t$insert into core.applied_config_package_item (tenant_id, applied_id, item_no, item_id, entity_type, action)
       values ('11111111-1111-4111-8111-111111111111', gen_random_uuid(), 1, 'X', 'TAX_CODE', 'CREATED')$t$, '%foreign key%');
select pg_temp.expect_error('applied package: a record is never changed', $t$update core.applied_config_package set item_count = 0$t$, '%append-only%');
select pg_temp.expect_error('applied package: an item is never deleted', $t$delete from core.applied_config_package_item$t$, '%append-only%');
select pg_temp.expect_error('applied package: a command role cannot write a record',
    $t$set local role cmd_config; insert into core.applied_config_package (tenant_id, company_id, package_code, package_version, country_code, kind, state, manifest_digest, inputs_digest, item_count, created_count, applied_by)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'DK', '0.4.1', 'DK', 'COUNTRY', 'DRAFT', 'a', 'b', 0, 0, 't')$t$, '%permission denied%');
select pg_temp.expect_count('applied package: a command role reads the records of its tenant',
    $t$select pg_temp.count_as('cmd_read', 'select (select count(*) from core.applied_config_package) + (select count(*) from core.applied_config_package_item)')$t$, 2);
select set_config('app.tenant_id', '99999999-9999-4999-8999-999999999999', false);
select pg_temp.expect_count('applied package: tenant B sees none of A''s records',
    $t$select pg_temp.count_as('cmd_read', 'select count(*) from core.applied_config_package')$t$, 0);
select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);

-- ---------------------------------------------------------------------------------------------------------
-- Invoicing, consolidation and intercompany tables (0049 to 0054): row-level security, grants, append-only guards, shape checks
-- ---------------------------------------------------------------------------------------------------------
select pg_temp.expect_count('new tables: row level security is enabled and forced on all five',
    $t$select count(*) from pg_class where oid in ('core.invoice_issue_record'::regclass, 'core.company_consolidation_setting_version'::regclass, 'core.group_chart_account'::regclass,
        'core.account_group_mapping'::regclass, 'core.ic_order_link'::regclass) and relrowsecurity and relforcerowsecurity$t$, 5);

-- invoice_issue_record (0049, 12, 11): written by the posting role, insert-only, exactly one target
select pg_temp.expect_ok('issue record: the posting role inserts a record of a link record',
    $t$set local role cmd_post; insert into core.invoice_issue_record (tenant_id, company_id, issue_id, invoice_kind, invoice_id, format, document_reference, document_sha256, issued_at, delivery_channel, recorded_by, source_system, correlation_id, idempotency_key)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'ee000000-0000-4000-8000-000000000001', 'SALES', 'ee000000-0000-4000-8000-0000000000a1', 'XML', 'archive://a', decode(repeat('ab', 32), 'hex'), now(), 'PEPPOL', 't', 'TEST', 'c', 'issue-1')$t$);
select pg_temp.expect_error('issue record: a record names exactly one target (none)',
    $t$set local role cmd_post; insert into core.invoice_issue_record (tenant_id, company_id, invoice_kind, format, document_reference, document_sha256, issued_at, delivery_channel, recorded_by, source_system, correlation_id, idempotency_key)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'SALES', 'XML', 'archive://a', decode(repeat('ab', 32), 'hex'), now(), 'PEPPOL', 't', 'TEST', 'c', 'issue-2')$t$, '%violates check constraint%');
select pg_temp.expect_error('issue record: the channel is one of five',
    $t$set local role cmd_post; insert into core.invoice_issue_record (tenant_id, company_id, invoice_kind, invoice_id, format, document_reference, document_sha256, issued_at, delivery_channel, recorded_by, source_system, correlation_id, idempotency_key)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'SALES', gen_random_uuid(), 'XML', 'archive://a', decode(repeat('ab', 32), 'hex'), now(), 'FAX', 't', 'TEST', 'c', 'issue-3')$t$, '%violates check constraint%');
select pg_temp.expect_error('issue record: the hash is 32 bytes',
    $t$set local role cmd_post; insert into core.invoice_issue_record (tenant_id, company_id, invoice_kind, invoice_id, format, document_reference, document_sha256, issued_at, delivery_channel, recorded_by, source_system, correlation_id, idempotency_key)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'SALES', gen_random_uuid(), 'XML', 'archive://a', decode('abab', 'hex'), now(), 'EMAIL', 't', 'TEST', 'c', 'issue-4')$t$, '%violates check constraint%');
select pg_temp.expect_error('issue record: a record is never changed', $t$update core.invoice_issue_record set format = 'PDF'$t$, '%append-only%');
select pg_temp.expect_error('issue record: a record is never deleted', $t$delete from core.invoice_issue_record$t$, '%no hard delete%');
select pg_temp.expect_error('issue record: truncate is rejected', $t$truncate core.invoice_issue_record$t$, '%no hard delete%');
select pg_temp.expect_error('issue record: the configuration role cannot write a record',
    $t$set local role cmd_config; insert into core.invoice_issue_record (tenant_id, company_id, invoice_kind, invoice_id, format, document_reference, document_sha256, issued_at, delivery_channel, recorded_by, source_system, correlation_id, idempotency_key)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'SALES', gen_random_uuid(), 'XML', 'archive://a', decode(repeat('ab', 32), 'hex'), now(), 'EMAIL', 't', 'TEST', 'c', 'issue-5')$t$, '%permission denied%');
select pg_temp.expect_count('issue record: the read role sees the record of its tenant',
    $t$select pg_temp.count_as('cmd_read', 'select count(*) from core.invoice_issue_record')$t$, 1);

-- company_consolidation_setting_version (0050, 23, 3.1): written by the configuration role, insert-only, ownership checks
select pg_temp.expect_ok('consolidation setting: the configuration role inserts a version',
    $t$set local role cmd_config; insert into core.company_consolidation_setting_version (tenant_id, company_id, effective_from, consolidation_method, translation_method, created_by)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', date '2026-01-01', 'FULL', 'CURRENT_RATE', 't')$t$);
select pg_temp.expect_error('consolidation setting: the method is one of four',
    $t$insert into core.company_consolidation_setting_version (tenant_id, company_id, effective_from, consolidation_method, translation_method, created_by)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', date '2026-02-01', 'GUESSED', 'NONE', 't')$t$, '%violates check constraint%');
select pg_temp.expect_error('consolidation setting: a company is not its own parent',
    $t$insert into core.company_consolidation_setting_version (tenant_id, company_id, effective_from, parent_company_id, ownership_pct, consolidation_method, translation_method, created_by)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', date '2026-02-01', '22222222-2222-4222-8222-222222222201', 50, 'FULL', 'NONE', 't')$t$, '%violates check constraint%');
select pg_temp.expect_error('consolidation setting: a percentage needs a parent',
    $t$insert into core.company_consolidation_setting_version (tenant_id, company_id, effective_from, ownership_pct, consolidation_method, translation_method, created_by)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', date '2026-02-01', 50, 'FULL', 'NONE', 't')$t$, '%violates check constraint%');
select pg_temp.expect_error('consolidation setting: a version cannot be updated', $t$update core.company_consolidation_setting_version set consolidation_method = 'EQUITY'$t$, '%append-only%');
select pg_temp.expect_error('consolidation setting: a version cannot be deleted', $t$delete from core.company_consolidation_setting_version$t$, '%no hard delete%');
select pg_temp.expect_error('consolidation setting: truncate is rejected', $t$truncate core.company_consolidation_setting_version$t$, '%no hard delete%');
select pg_temp.expect_error('consolidation setting: the posting role cannot write a version',
    $t$set local role cmd_post; insert into core.company_consolidation_setting_version (tenant_id, company_id, effective_from, consolidation_method, translation_method, created_by)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', date '2026-03-01', 'FULL', 'NONE', 't')$t$, '%permission denied%');

-- group_chart_account (0052, 23, 4): pattern M, the configuration role changes name, code and basis only
select pg_temp.expect_ok('group chart: the configuration role inserts an account',
    $t$set local role cmd_config; insert into core.group_chart_account (tenant_id, group_account_id, group_id, code, name, account_type, created_by, updated_by)
       values ('11111111-1111-4111-8111-111111111111', 'ff000000-0000-4000-8000-000000000001', '33333333-3333-4333-8333-333333333302', 'G100', 'Cash', 'ASSET', 't', 't')$t$);
select pg_temp.expect_ok('group chart: the name and the basis can change',
    $t$set local role cmd_config; update core.group_chart_account set name = 'Cash and bank', translation_rate_basis = 'HISTORICAL', row_version = row_version + 1 where group_account_id = 'ff000000-0000-4000-8000-000000000001'$t$);
select pg_temp.expect_error('group chart: the group cannot change',
    $t$set local role cmd_config; update core.group_chart_account set group_id = gen_random_uuid() where group_account_id = 'ff000000-0000-4000-8000-000000000001'$t$, '%permission denied%');
select pg_temp.expect_error('group chart: the account type cannot change',
    $t$set local role cmd_config; update core.group_chart_account set account_type = 'EQUITY' where group_account_id = 'ff000000-0000-4000-8000-000000000001'$t$, '%permission denied%');
select pg_temp.expect_error('group chart: the code is unique in the group',
    $t$insert into core.group_chart_account (tenant_id, group_id, code, name, account_type, created_by, updated_by)
       values ('11111111-1111-4111-8111-111111111111', '33333333-3333-4333-8333-333333333302', 'G100', 'Again', 'ASSET', 't', 't')$t$, '%duplicate key%');
select pg_temp.expect_error('group chart: the rate basis is one of three',
    $t$insert into core.group_chart_account (tenant_id, group_id, code, name, account_type, translation_rate_basis, created_by, updated_by)
       values ('11111111-1111-4111-8111-111111111111', '33333333-3333-4333-8333-333333333302', 'G200', 'Bad', 'ASSET', 'SPOT', 't', 't')$t$, '%violates check constraint%');
select pg_temp.expect_error('group chart: the group must exist',
    $t$insert into core.group_chart_account (tenant_id, group_id, code, name, account_type, created_by, updated_by)
       values ('11111111-1111-4111-8111-111111111111', gen_random_uuid(), 'G300', 'Orphan', 'ASSET', 't', 't')$t$, '%foreign key%');
select pg_temp.expect_error('group chart: an account is never deleted', $t$delete from core.group_chart_account$t$, '%no hard delete%');
select pg_temp.expect_error('group chart: truncate is rejected', $t$truncate core.group_chart_account$t$, '%truncate a table referenced%');
select pg_temp.expect_error('group chart: the posting role cannot write an account',
    $t$set local role cmd_post; insert into core.group_chart_account (tenant_id, group_id, code, name, account_type, created_by, updated_by)
       values ('11111111-1111-4111-8111-111111111111', '33333333-3333-4333-8333-333333333302', 'G400', 'No', 'ASSET', 't', 't')$t$, '%permission denied%');

-- account_group_mapping (0053, 23, 4): pattern V, no overlap, only valid_to of an open row changes
select pg_temp.expect_ok('mapping: the configuration role inserts a mapping',
    $t$set local role cmd_config; insert into core.account_group_mapping (tenant_id, company_id, account_id, valid_from, group_account_id, created_by)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', '55555555-5555-4555-8555-555555555501', date '2026-01-01', 'ff000000-0000-4000-8000-000000000001', 't')$t$);
select pg_temp.expect_error('mapping: an account has one group account at a time',
    $t$insert into core.account_group_mapping (tenant_id, company_id, account_id, valid_from, group_account_id, created_by)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', '55555555-5555-4555-8555-555555555501', date '2026-06-01', 'ff000000-0000-4000-8000-000000000001', 't')$t$, '%exclusion constraint%');
select pg_temp.expect_error('mapping: the group account must exist',
    $t$insert into core.account_group_mapping (tenant_id, company_id, account_id, valid_from, group_account_id, created_by)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', '55555555-5555-4555-8555-555555555502', date '2026-01-01', gen_random_uuid(), 't')$t$, '%foreign key%');
select pg_temp.expect_error('mapping: the account must belong to the company',
    $t$insert into core.account_group_mapping (tenant_id, company_id, account_id, valid_from, group_account_id, created_by)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', gen_random_uuid(), date '2026-01-01', 'ff000000-0000-4000-8000-000000000001', 't')$t$, '%foreign key%');
select pg_temp.expect_error('mapping: the group account cannot be changed',
    $t$set local role cmd_config; update core.account_group_mapping set group_account_id = gen_random_uuid()$t$, '%permission denied%');
select pg_temp.expect_ok('mapping: the open row gets its valid_to',
    $t$set local role cmd_config; update core.account_group_mapping set valid_to = date '2026-07-01' where valid_from = date '2026-01-01'$t$);
select pg_temp.expect_error('mapping: a closed row cannot change again',
    $t$set local role cmd_config; update core.account_group_mapping set valid_to = date '2026-12-31' where valid_from = date '2026-01-01'$t$, '%only an open row%');
select pg_temp.expect_error('mapping: a mapping is never deleted', $t$delete from core.account_group_mapping$t$, '%no hard delete%');
select pg_temp.expect_error('mapping: truncate is rejected', $t$truncate core.account_group_mapping$t$, '%no hard delete%');
select pg_temp.expect_error('mapping: the posting role cannot write a mapping',
    $t$set local role cmd_post; insert into core.account_group_mapping (tenant_id, company_id, account_id, valid_from, group_account_id, created_by)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', '55555555-5555-4555-8555-555555555502', date '2026-01-01', 'ff000000-0000-4000-8000-000000000001', 't')$t$, '%permission denied%');

-- ic_order_link (0054, 11, 6.7): written by the order role, insert-only; the foreign keys to the orders are exercised by the application tests
select pg_temp.expect_error('ic link: the order role may insert (the check of the two companies answers, not the grant)',
    $t$set local role cmd_order; insert into core.ic_order_link (tenant_id, ic_transaction_id, sales_company_id, sales_order_id, purchase_company_id, purchase_order_id, created_by, correlation_id, idempotency_key)
       values ('11111111-1111-4111-8111-111111111111', gen_random_uuid(), '22222222-2222-4222-8222-222222222201', gen_random_uuid(), '22222222-2222-4222-8222-222222222201', gen_random_uuid(), 't', 'c', 'link-1')$t$, '%violates check constraint%');
select pg_temp.expect_error('ic link: the configuration role cannot write a link',
    $t$set local role cmd_config; insert into core.ic_order_link (tenant_id, ic_transaction_id, sales_company_id, sales_order_id, purchase_company_id, purchase_order_id, created_by, correlation_id, idempotency_key)
       values ('11111111-1111-4111-8111-111111111111', gen_random_uuid(), '22222222-2222-4222-8222-222222222201', gen_random_uuid(), '22222222-2222-4222-8222-222222222202', gen_random_uuid(), 't', 'c', 'link-2')$t$, '%permission denied%');
select pg_temp.expect_error('ic link: the orders of a link must exist',
    $t$set local role cmd_order; insert into core.ic_order_link (tenant_id, ic_transaction_id, sales_company_id, sales_order_id, purchase_company_id, purchase_order_id, created_by, correlation_id, idempotency_key)
       values ('11111111-1111-4111-8111-111111111111', gen_random_uuid(), '22222222-2222-4222-8222-222222222201', gen_random_uuid(), '22222222-2222-4222-8222-222222222202', gen_random_uuid(), 't', 'c', 'link-3')$t$, '%foreign key%');
select pg_temp.expect_error('ic link: truncate is rejected', $t$truncate core.ic_order_link cascade$t$, '%no hard delete%');
select pg_temp.expect_error('ic delivery link: truncate is rejected', $t$truncate core.ic_delivery_link$t$, '%no hard delete%');
select pg_temp.expect_count('ic link: the update and the delete guards exist',
    $t$select count(*) from pg_trigger where tgrelid = 'core.ic_order_link'::regclass and not tgisinternal and tgname in ('ic_order_link_append_only', 'ic_order_link_no_delete')$t$, 2);

-- search (0056): one normalisation for both sides, and a value that is never a pattern
select pg_temp.expect_count('search: NFKD, accents removed, case folded, white space collapsed',
    $t$select count(*) from (select 1 where core.search_norm('  CAFÉ   Zürich ') = 'cafe zurich') x$t$, 1);
select pg_temp.expect_count('search: the pattern escapes backslash, percent and underscore',
    $t$select count(*) from (select 1 where core.search_pattern('a_b%c') = '%a\_b\%c%') x$t$, 1);
select pg_temp.expect_count('search: the full-width percent sign is escaped after the normalisation',
    $t$select count(*) from (select 1 where core.search_pattern(U&'100\FF05') = '%100\%%') x$t$, 1);

-- the jobs of the read access log (0057): the state table is protected, the retention role may append events
select pg_temp.expect_count('read log jobs: the summary state has RLS and no delete or truncate',
    $t$select count(*) from pg_class c where c.oid = 'core.read_log_summary_state'::regclass and c.relrowsecurity and c.relforcerowsecurity$t$, 1);
select pg_temp.expect_count('read log jobs: the delete and truncate guards of the state exist',
    $t$select count(*) from pg_trigger where tgrelid = 'core.read_log_summary_state'::regclass and not tgisinternal and tgname in ('read_log_summary_state_no_delete', 'read_log_summary_state_no_truncate', 'read_log_summary_state_guard')$t$, 3);
select pg_temp.expect_count('read log jobs: the retention role appends events and moves the head, the read role does not',
    $t$select (has_table_privilege('cmd_retention', 'core.outbox_event', 'insert') and has_column_privilege('cmd_retention', 'core.outbox_head', 'last_position', 'update'))::int
       + (has_table_privilege('cmd_read', 'core.outbox_event', 'insert') or has_table_privilege('cmd_read', 'core.read_log_summary_state', 'insert'))::int * 10$t$, 1);
select pg_temp.expect_error('read log jobs: the summary state only moves forward',
    $t$set local role cmd_retention; insert into core.read_log_summary_state (tenant_id, summarised_through) values ('11111111-1111-4111-8111-111111111111', '2026-03-10');
       update core.read_log_summary_state set summarised_through = '2026-03-09' where tenant_id = '11111111-1111-4111-8111-111111111111'$t$, '%only moves forward%');

-- extension attributes (0058): the four tables are protected, the identity of a definition and the counter are guarded
select pg_temp.expect_count('extensions: RLS is forced on the four tables',
    $t$select count(*) from pg_class where oid in ('core.app_namespace'::regclass, 'core.extension_definition'::regclass, 'core.extension_value'::regclass, 'core.extension_counter'::regclass) and relrowsecurity and relforcerowsecurity$t$, 4);
select pg_temp.expect_count('extensions: namespaces, definitions and counters cannot be deleted, no table can be truncated',
    $t$select count(*) from pg_trigger where not tgisinternal and tgname in ('app_namespace_no_delete', 'extension_definition_no_delete', 'extension_counter_no_delete', 'app_namespace_no_truncate', 'extension_definition_no_truncate', 'extension_value_no_truncate', 'extension_counter_no_truncate')$t$, 7);
select pg_temp.expect_count('extensions: the read role cannot write them, the configuration role can',
    $t$select (has_table_privilege('cmd_read', 'core.extension_value', 'insert') or has_table_privilege('cmd_read', 'core.extension_definition', 'insert'))::int * 10
       + (has_table_privilege('cmd_config', 'core.extension_value', 'insert') and has_table_privilege('cmd_config', 'core.extension_value', 'delete') and has_table_privilege('cmd_config', 'core.extension_definition', 'insert'))::int$t$, 1);
select pg_temp.expect_count('extensions: the posting role cannot write a value',
    $t$select has_table_privilege('cmd_post', 'core.extension_value', 'insert')::int$t$, 0);
select pg_temp.expect_error('extensions: a value row holds exactly one value column',
    $t$set local role cmd_config; insert into core.extension_value (tenant_id, definition_id, entity_key, version_stamp, value_text, value_bool)
       values ('11111111-1111-4111-8111-111111111111', gen_random_uuid(), 'k', 1, 'a', true)$t$, '%check constraint%');
select pg_temp.expect_error('extensions: the namespace core is reserved',
    $t$insert into core.app_namespace (tenant_id, namespace, app_id, created_by) values ('11111111-1111-4111-8111-111111111111', 'core', gen_random_uuid(), 't')$t$, '%check constraint%');

-- tracking, FIFO layers, reservations and landed costs (0059, 0060): the eight tables are protected and only the stock role writes them
select pg_temp.expect_count('stock tables: RLS is forced on the eight tables',
    $t$select count(*) from pg_class where oid in ('core.item_tracking'::regclass, 'core.stock_cost_layer'::regclass, 'core.stock_layer_consumption'::regclass, 'core.stock_layer_adjustment'::regclass,
       'core.stock_reservation'::regclass, 'core.stock_reservation_event'::regclass, 'core.landed_cost_allocation'::regclass, 'core.landed_cost_allocation_line'::regclass) and relrowsecurity and relforcerowsecurity$t$, 8);
select pg_temp.expect_count('stock tables: no row of the eight tables can be deleted',
    $t$select count(*) from pg_trigger where not tgisinternal and tgname in ('item_tracking_no_delete', 'stock_cost_layer_no_delete', 'stock_layer_consumption_no_delete', 'stock_layer_adjustment_no_delete',
       'stock_reservation_no_delete', 'stock_reservation_event_no_delete', 'landed_cost_allocation_no_delete', 'landed_cost_allocation_line_no_delete')$t$, 8);
select pg_temp.expect_count('stock tables: consumption, adjustments, reservations, events and allocation lines are insert only',
    $t$select count(*) from pg_trigger where not tgisinternal and tgname in ('stock_layer_consumption_append_only', 'stock_layer_adjustment_append_only', 'stock_reservation_append_only', 'stock_reservation_event_append_only', 'landed_cost_allocation_line_append_only')$t$, 5);
select pg_temp.expect_count('stock tables: the stock role writes layers, reservations and allocations, the read role writes none of them',
    $t$select (has_table_privilege('cmd_stock', 'core.stock_cost_layer', 'insert') and has_table_privilege('cmd_stock', 'core.stock_reservation_event', 'insert') and has_table_privilege('cmd_stock', 'core.landed_cost_allocation', 'insert')
       and has_table_privilege('cmd_stock', 'core.item_tracking', 'insert'))::int
       + (has_table_privilege('cmd_read', 'core.stock_cost_layer', 'insert') or has_table_privilege('cmd_read', 'core.stock_reservation', 'insert') or has_table_privilege('cmd_read', 'core.item_tracking', 'insert'))::int * 10$t$, 1);
select pg_temp.expect_count('stock tables: the posting role cannot touch a layer or a reservation',
    $t$select (has_table_privilege('cmd_post', 'core.stock_cost_layer', 'insert') or has_table_privilege('cmd_post', 'core.stock_reservation_event', 'insert') or has_table_privilege('cmd_post', 'core.landed_cost_allocation', 'update'))::int$t$, 0);
select pg_temp.expect_count('stock tables: only the exhausted flag of a layer and the status of an allocation have an update grant of the stock role',
    $t$select (has_column_privilege('cmd_stock', 'core.stock_cost_layer', 'exhausted', 'update') and has_column_privilege('cmd_stock', 'core.landed_cost_allocation', 'status', 'update'))::int
       + (has_column_privilege('cmd_stock', 'core.stock_cost_layer', 'quantity_base', 'update') or has_column_privilege('cmd_stock', 'core.landed_cost_allocation', 'total_cost_lc', 'update'))::int * 10$t$, 1);
select pg_temp.expect_count('stock tables: the guards of a layer, an allocation and a lot exist',
    $t$select count(*) from pg_trigger where not tgisinternal and tgname in ('stock_cost_layer_guard', 'landed_cost_allocation_guard', 'item_tracking_guard')$t$, 3);

-- isolation: tenant B sees none of the rows of tenant A in the five tables
select set_config('app.tenant_id', '99999999-9999-4999-8999-999999999999', false);
select pg_temp.expect_count('new tables: tenant B sees none of A''s rows',
    $t$select pg_temp.count_as('cmd_read', 'select (select count(*) from core.invoice_issue_record) + (select count(*) from core.company_consolidation_setting_version) + (select count(*) from core.group_chart_account) + (select count(*) from core.account_group_mapping) + (select count(*) from core.ic_order_link)')$t$, 0);
select pg_temp.expect_error('new tables: tenant B cannot insert a group account for tenant A',
    $t$set local role cmd_config; insert into core.group_chart_account (tenant_id, group_id, code, name, account_type, created_by, updated_by)
       values ('11111111-1111-4111-8111-111111111111', '33333333-3333-4333-8333-333333333302', 'GX', 'Other', 'ASSET', 't', 't')$t$, '%row-level security%');
select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);

-- ---------------------------------------------------------------------------------------------------------
-- 0070 the anchor job role and the head lock function (F-IMPL-127, 02, 9.5)
-- ---------------------------------------------------------------------------------------------------------
select pg_temp.expect_count('anchors: the role cmd_anchor exists and the job login role is a member of it',
    $t$select count(*) from pg_auth_members m join pg_roles r on r.oid = m.roleid join pg_roles u on u.oid = m.member where r.rolname = 'cmd_anchor' and u.rolname = 'core_job'$t$, 1);
select pg_temp.expect_count('anchors: the job role updates the five S columns of chain_anchor and nothing else, inserts and deletes no anchor',
    $t$select (has_column_privilege('cmd_anchor', 'core.chain_anchor', 'anchor_state', 'update') and has_column_privilege('cmd_anchor', 'core.chain_anchor', 'timestamp_token', 'update')
       and has_column_privilege('cmd_anchor', 'core.chain_anchor', 'tsa_id', 'update') and has_column_privilege('cmd_anchor', 'core.chain_anchor', 'stamped_at', 'update')
       and has_column_privilege('cmd_anchor', 'core.chain_anchor', 'anchor_ref', 'update'))::int
       + (has_column_privilege('cmd_anchor', 'core.chain_anchor', 'row_hash', 'update') or has_column_privilege('cmd_anchor', 'core.chain_anchor', 'anchor_digest', 'update')
       or has_column_privilege('cmd_anchor', 'core.chain_anchor', 'chain_seq', 'update') or has_column_privilege('cmd_anchor', 'core.chain_anchor', 'anchored_at', 'update')
       or has_column_privilege('cmd_anchor', 'core.chain_anchor', 'chain_type', 'update') or has_table_privilege('cmd_anchor', 'core.chain_anchor', 'insert')
       or has_table_privilege('cmd_anchor', 'core.chain_anchor', 'delete'))::int$t$, 1);
select pg_temp.expect_count('anchors: no other command role can set a timestamp token',
    $t$select count(*) from pg_roles where rolname like 'cmd\_%' and rolname <> 'cmd_anchor' and has_column_privilege(rolname, 'core.chain_anchor', 'timestamp_token', 'update')$t$, 0);
select pg_temp.expect_count('anchors: the job role writes the outbox and moves no chain, no document and no number',
    $t$select (has_table_privilege('cmd_anchor', 'core.outbox_event', 'insert') and has_column_privilege('cmd_anchor', 'core.outbox_head', 'last_position', 'update'))::int
       + (has_table_privilege('cmd_anchor', 'core.journal_document', 'insert') or has_table_privilege('cmd_anchor', 'core.command_log', 'insert')
       or has_table_privilege('cmd_anchor', 'core.chain_head', 'insert') or has_column_privilege('cmd_anchor', 'core.chain_head', 'last_seq', 'update')
       or has_column_privilege('cmd_anchor', 'core.number_range_counter', 'last_number', 'update'))::int$t$, 1);
select pg_temp.expect_count('anchors: lock_all_heads_share is security definer with a fixed search path',
    $t$select count(*) from pg_proc p where p.proname = 'lock_all_heads_share' and p.pronamespace = 'core'::regnamespace and p.prosecdef
       and exists (select 1 from unnest(p.proconfig) c where c like 'search_path=%')$t$, 1);
select pg_temp.expect_count('anchors: only the closing role may call lock_all_heads_share',
    $t$select (has_function_privilege('cmd_closing', 'core.lock_all_heads_share(uuid)', 'execute'))::int
       + (select count(*) from pg_roles where rolname in ('cmd_read', 'cmd_config', 'cmd_post', 'cmd_period', 'cmd_clearing', 'cmd_anchor', 'cmd_retention')
          and has_function_privilege(rolname, 'core.lock_all_heads_share(uuid)', 'execute'))$t$, 1);
select pg_temp.expect_ok('anchors: the closing role share-locks all heads of a company',
    $t$set local role cmd_closing; select core.lock_all_heads_share('22222222-2222-4222-8222-222222222201')$t$);
select pg_temp.expect_error('anchors: the read role cannot call lock_all_heads_share',
    $t$set local role cmd_read; select core.lock_all_heads_share('22222222-2222-4222-8222-222222222201')$t$, 'permission denied%');
select pg_temp.expect_ok('anchors: the closing role writes an anchor request (PENDING)',
    $t$set local role cmd_closing; insert into core.chain_anchor (tenant_id, anchor_id, company_id, chain_type, scope_key, chain_seq, row_hash, anchored_at, anchor_digest)
       values ('11111111-1111-4111-8111-111111111111', 'a0000000-0000-4000-8000-000000000001', '22222222-2222-4222-8222-222222222201', 'CLEARING', '', 900001,
       decode(repeat('ab', 32), 'hex'), now(), decode(repeat('cd', 32), 'hex')),
       ('11111111-1111-4111-8111-111111111111', 'a0000000-0000-4000-8000-000000000002', '22222222-2222-4222-8222-222222222201', 'CLEARING', '', 900002,
       decode(repeat('ab', 32), 'hex'), now(), decode(repeat('cd', 32), 'hex'))$t$);
select pg_temp.expect_error('anchors: a STAMPED anchor needs token, authority and time',
    $t$set local role cmd_closing; insert into core.chain_anchor (tenant_id, company_id, chain_type, scope_key, chain_seq, row_hash, anchored_at, anchor_digest, anchor_state)
       values ('11111111-1111-4111-8111-111111111111', '22222222-2222-4222-8222-222222222201', 'CLEARING', '', 900003, decode(repeat('ab', 32), 'hex'), now(), decode(repeat('cd', 32), 'hex'), 'STAMPED')$t$,
    '%check constraint%');
select pg_temp.expect_error('anchors: the closing role cannot stamp an anchor',
    $t$set local role cmd_closing; update core.chain_anchor set anchor_state = 'STAMPED', timestamp_token = '\x01', tsa_id = 't', stamped_at = now() where anchor_id = 'a0000000-0000-4000-8000-000000000001'$t$,
    'permission denied%');
select pg_temp.expect_error('anchors: the job role cannot change the anchored hash',
    $t$set local role cmd_anchor; update core.chain_anchor set row_hash = decode(repeat('ee', 32), 'hex') where anchor_id = 'a0000000-0000-4000-8000-000000000001'$t$,
    'permission denied%');
select pg_temp.expect_ok('anchors: the job role stamps a PENDING anchor',
    $t$set local role cmd_anchor; update core.chain_anchor set anchor_state = 'STAMPED', timestamp_token = '\x01', tsa_id = 'test-tsa', stamped_at = now() where anchor_id = 'a0000000-0000-4000-8000-000000000001'$t$);
select pg_temp.expect_error('anchors: a stamped anchor cannot be stamped again',
    $t$set local role cmd_anchor; update core.chain_anchor set timestamp_token = '\x02' where anchor_id = 'a0000000-0000-4000-8000-000000000001'$t$,
    '%PENDING to STAMPED%');
select pg_temp.expect_error('anchors: an anchor cannot be deleted',
    $t$delete from core.chain_anchor where anchor_id = 'a0000000-0000-4000-8000-000000000002'$t$, '%no hard delete%');
select set_config('app.tenant_id', '99999999-9999-4999-8999-999999999999', false);
select pg_temp.expect_count('anchors: tenant B sees none of A''s anchors and the job role stamps none of them',
    $t$select pg_temp.count_as('cmd_read', 'select count(*) from core.chain_anchor')
       + pg_temp.count_as('cmd_anchor', $q$with u as (update core.chain_anchor set anchor_state = 'STAMPED', timestamp_token = '\x01', tsa_id = 'x', stamped_at = now()
         where anchor_id = 'a0000000-0000-4000-8000-000000000002' returning 1) select count(*) from u$q$)$t$, 0);
select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);
select pg_temp.expect_count('anchors: the anchor of tenant A is still PENDING after that',
    $t$select pg_temp.count_as('cmd_anchor', $q$select count(*) from core.chain_anchor where anchor_id = 'a0000000-0000-4000-8000-000000000002' and anchor_state = 'PENDING'$q$)$t$, 1);

-- legal holds (0071, F-IMPL-130)
select pg_temp.expect_ok('holds: the config role places a COMPANY hold',
    $t$set local role cmd_config; insert into core.legal_hold (tenant_id, hold_id, scope, company_id, reason, authority, case_reference, placed_by)
       values ('11111111-1111-4111-8111-111111111111', 'b0000000-0000-4000-8000-000000000001', 'COMPANY', '22222222-2222-4222-8222-222222222201', 'r', 'a', 'c', 'test')$t$);
select pg_temp.expect_error('holds: a TENANT hold with a company breaks the scope shape',
    $t$set local role cmd_config; insert into core.legal_hold (tenant_id, scope, company_id, reason, authority, case_reference, placed_by)
       values ('11111111-1111-4111-8111-111111111111', 'TENANT', '22222222-2222-4222-8222-222222222201', 'r', 'a', 'c', 'test')$t$, '%check constraint%');
select pg_temp.expect_error('holds: a hold that is not a known scope is refused',
    $t$set local role cmd_config; insert into core.legal_hold (tenant_id, scope, reason, authority, case_reference, placed_by)
       values ('11111111-1111-4111-8111-111111111111', 'WHOLE', 'r', 'a', 'c', 'test')$t$, '%check constraint%');
select pg_temp.expect_error('holds: the post role cannot place a hold',
    $t$set local role cmd_post; insert into core.legal_hold (tenant_id, scope, reason, authority, case_reference, placed_by)
       values ('11111111-1111-4111-8111-111111111111', 'TENANT', 'r', 'a', 'c', 'test')$t$, 'permission denied%');
select pg_temp.expect_error('holds: a document set hold takes no document of a company that is not its own, and a COMPANY hold takes no documents',
    $t$set local role cmd_config; insert into core.legal_hold_document (tenant_id, hold_id, company_id, document_id, added_by)
       values ('11111111-1111-4111-8111-111111111111', 'b0000000-0000-4000-8000-000000000001', '22222222-2222-4222-8222-222222222201', gen_random_uuid(), 'test')$t$, '%only a DOCUMENT_SET hold%');
select pg_temp.expect_error('holds: the reason of a hold cannot be changed',
    $t$set local role cmd_config; update core.legal_hold set reason = 'other' where hold_id = 'b0000000-0000-4000-8000-000000000001'$t$, 'permission denied%');
select pg_temp.expect_error('holds: a release needs its three columns',
    $t$set local role cmd_config; update core.legal_hold set status = 'RELEASED' where hold_id = 'b0000000-0000-4000-8000-000000000001'$t$, '%check constraint%');
select pg_temp.expect_ok('holds: the config role releases a hold',
    $t$set local role cmd_config; update core.legal_hold set status = 'RELEASED', released_by = 'test', released_at = now(), release_reason = 'done' where hold_id = 'b0000000-0000-4000-8000-000000000001'$t$);
select pg_temp.expect_error('holds: a released hold cannot be released again or reopened',
    $t$set local role cmd_config; update core.legal_hold set status = 'ACTIVE', released_by = null, released_at = null, release_reason = null where hold_id = 'b0000000-0000-4000-8000-000000000001'$t$, '%from ACTIVE to RELEASED%');
select pg_temp.expect_error('holds: a hold cannot be deleted',
    $t$delete from core.legal_hold where hold_id = 'b0000000-0000-4000-8000-000000000001'$t$, '%no hard delete%');
select set_config('app.tenant_id', '99999999-9999-4999-8999-999999999999', false);
select pg_temp.expect_count('holds: tenant B sees none of the holds of A',
    $t$select pg_temp.count_as('cmd_read', 'select count(*) from core.legal_hold')$t$, 0);
select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);

-- anonymisation runs (0072, F-IMPL-131)
select pg_temp.expect_ok('anonymisation: the retention role writes a run and its item',
    $t$set local role cmd_retention; insert into core.anonymisation_run (tenant_id, run_id, run_type, mode, idempotency_key, requested_by, correlation_id)
       values ('11111111-1111-4111-8111-111111111111', 'c0000000-0000-4000-8000-000000000001', 'REQUESTED', 'DRY_RUN', 'sql-run-1', 'test', 'corr');
       insert into core.anonymisation_run_item (tenant_id, run_id, item_no, entity_type, entity_id, outcome) values ('11111111-1111-4111-8111-111111111111', 'c0000000-0000-4000-8000-000000000001', 1, 'LEGAL_SNAPSHOT', 'x', 'SKIPPED_HOLD')$t$);
select pg_temp.expect_error('anonymisation: the config role cannot write a run',
    $t$set local role cmd_config; insert into core.anonymisation_run (tenant_id, run_type, mode, idempotency_key, requested_by, correlation_id)
       values ('11111111-1111-4111-8111-111111111111', 'REQUESTED', 'DRY_RUN', 'sql-run-2', 'test', 'corr')$t$, 'permission denied%');
select pg_temp.expect_error('anonymisation: a run key is unique per tenant',
    $t$set local role cmd_retention; insert into core.anonymisation_run (tenant_id, run_type, mode, idempotency_key, requested_by, correlation_id)
       values ('11111111-1111-4111-8111-111111111111', 'REQUESTED', 'DRY_RUN', 'sql-run-1', 'test', 'corr')$t$, '%duplicate key%');
select pg_temp.expect_error('anonymisation: a RUNNING run has no completion time and a finished one has',
    $t$set local role cmd_retention; update core.anonymisation_run set status = 'COMPLETE' where run_id = 'c0000000-0000-4000-8000-000000000001'$t$, '%check constraint%');
select pg_temp.expect_ok('anonymisation: the retention role completes the run',
    $t$set local role cmd_retention; update core.anonymisation_run set status = 'COMPLETE', completed_at = now(), skipped_hold = 1 where run_id = 'c0000000-0000-4000-8000-000000000001'$t$);
select pg_temp.expect_error('anonymisation: a finished run does not change',
    $t$set local role cmd_retention; update core.anonymisation_run set skipped_hold = 2 where run_id = 'c0000000-0000-4000-8000-000000000001'$t$, '%finished run%');
select pg_temp.expect_error('anonymisation: the requester of a run cannot be changed',
    $t$set local role cmd_retention; update core.anonymisation_run set requested_by = 'other' where run_id = 'c0000000-0000-4000-8000-000000000001'$t$, 'permission denied%');
select pg_temp.expect_error('anonymisation: an item is append-only',
    $t$update core.anonymisation_run_item set outcome = 'ANONYMISED' where run_id = 'c0000000-0000-4000-8000-000000000001'$t$, '%'||'%');
select pg_temp.expect_error('anonymisation: no role updates the legal snapshot but the retention role',
    $t$set local role cmd_post; update core.document_legal_snapshot set city = null$t$, 'permission denied%');
select pg_temp.expect_error('anonymisation: the retention role cannot change the country or the partner of a snapshot',
    $t$set local role cmd_retention; update core.document_legal_snapshot set country_code = 'SE'$t$, 'permission denied%');
select pg_temp.expect_error('anonymisation: the retention role cannot change the address of an order snapshot beyond the personal columns',
    $t$set local role cmd_retention; update core.order_address_snapshot set country_code = 'SE'$t$, 'permission denied%');
select set_config('app.tenant_id', '99999999-9999-4999-8999-999999999999', false);
select pg_temp.expect_count('anonymisation: tenant B sees none of the runs of A',
    $t$select pg_temp.count_as('cmd_read', 'select count(*) from core.anonymisation_run') + pg_temp.count_as('cmd_read', 'select count(*) from core.anonymisation_run_item')$t$, 0);
select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);

-- partner anonymisation (0073, F-IMPL-132)
select pg_temp.expect_error('partner anonymisation: the retention role cannot change the code or the kind of a partner',
    $t$set local role cmd_retention; update core.business_partner set partner_code = 'X'$t$, 'permission denied%');
select pg_temp.expect_error('partner anonymisation: the retention role cannot change the kind of a partner',
    $t$set local role cmd_retention; update core.business_partner set partner_kind = 'PERSON'$t$, 'permission denied%');
select pg_temp.expect_error('partner anonymisation: the retention role creates no partner',
    $t$set local role cmd_retention; insert into core.business_partner (tenant_id, partner_code, partner_kind, created_by, updated_by) values ('11111111-1111-4111-8111-111111111111', 'RX', 'PERSON', 'a', 'a')$t$, 'permission denied%');
select pg_temp.expect_error('partner anonymisation: the retention role cannot change the country of the partner data',
    $t$set local role cmd_retention; update core.business_partner_pii set country_code = 'SE'$t$, 'permission denied%');
select pg_temp.expect_error('partner anonymisation: the retention role writes no order and no open item',
    $t$set local role cmd_retention; update core.sales_order_line set line_status = 'CLOSED'$t$, 'permission denied%');
select pg_temp.expect_error('partner anonymisation: the post role cannot anonymise a partner',
    $t$set local role cmd_post; update core.business_partner set status = 'ANONYMISED'$t$, 'permission denied%');

-- data subject requests (0074, F-IMPL-133)
select pg_temp.expect_error('dsr: a request is about a person: a partner that is not a person is refused',
    $t$set local role cmd_config; insert into core.data_subject_request (tenant_id, partner_id, request_type, received_at, due_date, created_by, updated_by)
       values ('11111111-1111-4111-8111-111111111111', gen_random_uuid(), 'ACCESS', now(), current_date, 'a', 'a')$t$, '%NOT_A_PERSON%');
select pg_temp.expect_ok('dsr: the config role writes a person and a request about it',
    $t$set local role cmd_config; insert into core.business_partner (tenant_id, partner_id, partner_code, partner_kind, created_by, updated_by)
       values ('11111111-1111-4111-8111-111111111111', 'd0000000-0000-4000-8000-000000000001', 'DSRP1', 'PERSON', 'a', 'a');
       insert into core.data_subject_request (tenant_id, request_id, partner_id, request_type, received_at, due_date, created_by, updated_by)
       values ('11111111-1111-4111-8111-111111111111', 'd0000000-0000-4000-8000-000000000002', 'd0000000-0000-4000-8000-000000000001', 'ACCESS', now(), current_date, 'a', 'a')$t$);
select pg_temp.expect_error('dsr: a request has a known type',
    $t$set local role cmd_config; insert into core.data_subject_request (tenant_id, partner_id, request_type, received_at, due_date, created_by, updated_by)
       values ('11111111-1111-4111-8111-111111111111', 'd0000000-0000-4000-8000-000000000001', 'DELETE', now(), current_date, 'a', 'a')$t$, '%check constraint%');
select pg_temp.expect_error('dsr: a request is never deleted',
    $t$delete from core.data_subject_request where request_id = 'd0000000-0000-4000-8000-000000000002'$t$, '%no hard delete%');
select pg_temp.expect_error('dsr: a closed request does not change',
    $t$set local role cmd_config; update core.data_subject_request set status = 'IN_PROGRESS', due_date = current_date + 1 where request_id = 'd0000000-0000-4000-8000-000000000002'; update core.data_subject_request set status = 'COMPLETED' where request_id = 'd0000000-0000-4000-8000-000000000002'; update core.data_subject_request set status = 'IN_PROGRESS' where request_id = 'd0000000-0000-4000-8000-000000000002'$t$, '%closed request%');
select pg_temp.expect_error('dsr: the post role cannot write a request',
    $t$set local role cmd_post; insert into core.data_subject_request (tenant_id, partner_id, request_type, received_at, due_date, created_by, updated_by)
       values ('11111111-1111-4111-8111-111111111111', gen_random_uuid(), 'ACCESS', now(), current_date, 'a', 'a')$t$, 'permission denied%');
select pg_temp.expect_error('dsr: the retention role cannot change a request',
    $t$set local role cmd_retention; update core.data_subject_request set status = 'WITHDRAWN'$t$, 'permission denied%');
select pg_temp.expect_error('dsr: the type of a request cannot change, as the column has no grant',
    $t$set local role cmd_config; update core.data_subject_request set request_type = 'ACCESS'$t$, 'permission denied%');
select pg_temp.expect_error('dsr: only the config role writes the restriction of a partner',
    $t$set local role cmd_post; update core.business_partner set restriction_status = 'RESTRICTED'$t$, 'permission denied%');
select pg_temp.expect_error('dsr: the retention role does not write the restriction of a partner',
    $t$set local role cmd_retention; update core.business_partner set restriction_status = 'NONE'$t$, 'permission denied%');
select set_config('app.tenant_id', '99999999-9999-4999-8999-999999999999', false);
select pg_temp.expect_count('dsr: tenant B sees none of the requests of A',
    $t$select pg_temp.count_as('cmd_read', 'select count(*) from core.data_subject_request')$t$, 0);
select set_config('app.tenant_id', '11111111-1111-4111-8111-111111111111', false);

        -- Result
        -- ---------------------------------------------------------------------------------------------------------
        select name, case when ok then 'PASS' else 'FAIL' end as result, detail from test_result order by seq;
        rollback;
