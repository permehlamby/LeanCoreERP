# SE country package: changelog

## 0.1.0 (DRAFT, 2026-12-09)

First version, with the scope of the DK package 0.5.0 (chart, VAT, roles, determination, series, retention, terms, settings, payment identifiers). 33 tax codes, 11 determination rules, 25 return boxes, 296 accounts, 9 number series with 43 assignments. **No item is VERIFIED, and no source document was read in this build**: everything below was authored from knowledge of the Swedish rules and of the BAS chart. The DK package differs on this point: its chart and VAT code list were extracted mechanically from the official file (sha256 recorded). SE has no such file here, so the reviewer carries more of the work (see "How well each part is sourced").

`package apply-core` applies the chart, terms, retention, roles, account determination and number series, and the e-invoice rule set of the company setting. `package apply-vat` applies the return boxes, the registration, the key, the tax codes and the determination rules.

### Contents

| File | Content |
|---|---|
| core/gl_account.json | 296 accounts: an authored subset of the BAS chart, and 15 suffixed system accounts (horizontal dimensions of BAS accounts, as in DK) |
| core/tax_return_box.json | 25 boxes SE_Rnn, one per ruta of the momsdeklaration that the codes use |
| core/tax_code.json | 33 codes: 11 sales, 11 domestic purchases (full, none, 50 per cent, capped, partial by key), 11 reverse charge and triangulation purchases (EU goods 25, 12 and 6, EU and non-EU services, domestic reverse charge for goods and services, import in the return 25, 12 and 6, triangulation) |
| core/tax_determination_rule.json | The scenario groups of DK: domestic sales and purchases (priority 20), EU and non-EU goods and services (50), journal documents (90) |
| core/vat_deduction_key.json, vat_deduction_rate.json | One key, PRO_RATA (fördelningsnyckel for mixed activities), and its initial rate as an input |
| core/number_series.json | The nine series and 43 assignments of DK, Swedish descriptions |
| core/retention_rule.json | 7 years, start event CALENDAR_YEAR_END_OF_FISCAL_YEAR (ADR-198, the first country package that uses it) |
| core/account_role_assignment.json, account_determination.json | 9 roles and 12 determination rules |
| core/company_setting_version.json, payment_terms.json, company_vat_registration.json | As DK. Return currency SEK by default |
| policy.json | NUMBERING_ORDER POSTING_ORDER, CLEARING_IN_LEGAL_SERIES NO, TAX_POINT_RULE DELIVERY_DATE |
| app/reporting/se-bas-chart-structure.json | BAS classes and two-digit groups with their names |
| app/filing/se-vat-return-layout.json | Rutor with Swedish labels, and the derived ruta 49 |
| app/payment/se-payment-schemes.json, se-reference-algorithms.json | Bankgiro, Plusgiro, OCR reference, Autogiro, SEPA, with Luhn and OCR length digit rules and vectors |

### How well each part is sourced

| Part | Basis | Strength |
|---|---|---|
| Accounts | The author's knowledge of BAS | **Weak.** Not extracted from a file, not complete. Doubtful numbers: 2617, 2647, 4415, 4425, 4515 to 4547, 4600, 4960, and the names of the groups |
| Return boxes and the tax codes | The author's knowledge of SKV 4700 and the VAT act (Mervärdesskattelag 2023:200) | **Weak.** Rutor 37 and 38 (triangulation), 41 and 42, 50 and 60 to 62 (import) are the ones to check first |
| Special deduction rules (IL50, IR12, IR25) | The author's knowledge | **Weak.** The 50 per cent of leasing a passenger car and the cap on representation are stated as rules of the codes, the conditions are not checked |
| Retention | A secondary source named in 18, T3, and the author's knowledge of the bookkeeping act | Medium. The paragraph is not confirmed |
| Number series, roles, determination | Package choices as in DK | No legal claim |
| Payment identifiers | The author's knowledge | **Weak.** Vectors are computed by the build from the rule as written (a test reproduces them in C#), which checks the arithmetic and not the rule. The IBAN example passes modulus 97 |

### Findings

| Ref | Finding | Effect |
|---|---|---|
| F-SE-1 | No official numbered VAT code list exists in Sweden (the Danish package takes 55 of 72 codes from one) | The codes are a package choice, one short code per scenario, mapped to the rutor. Codes U (utgående), I (ingående), with EU, NE (non-EU), OS (Sweden, reverse charge), MP (import) in the name. A client that has its own code scheme maps it at set-up |
| F-SE-2 | `apply-vat` accepted MONTHLY, QUARTERLY and HALF_YEARLY, though the core has YEARLY (08, 4.2) and Sweden has a yearly return (turnover limit not checked) | **Core change in this version:** YEARLY is accepted, and the apply refuses a frequency that `package.json` does not list (SE: MONTHLY, QUARTERLY, YEARLY. DK: MONTHLY, QUARTERLY, HALF_YEARLY). The CLI takes the return currency from the package default (SEK) when `--currency` is not given and the package is read from a directory |
| F-SE-3 | The cash method (kontantmetoden) is not supported: it needs the tax point at payment with a forced point at year end (18, T2, ADR-199) | Declared in the policy note and the manifest. A Swedish company on the cash method cannot use the package until ADR-199 is built |
| F-SE-4 | Retention in Sweden counts from the end of the calendar year of the fiscal year end (18, T3) | `CALENDAR_YEAR_END_OF_FISCAL_YEAR` exists since ADR-198 and is used for the first time here. DK keeps FISCAL_YEAR_END |
| F-SE-5 | BAS gives no convention for system accounts that a role needs and BAS does not name | Suffixed accounts as in DK (3740-1, 3740-2, 7960-1, 3960-2, 7960-2, 1930-C, 1680-M, 4010-V, 4010-W, 2440-G, 2440-L, 4960-G, 4960-T, 4960-N). Swedish practice often uses free numbers of the same group instead. The SIE export (app content, planned) maps a suffixed account to its BAS number, and a client that prefers its own numbers changes them before the first posting. Not decided with a Swedish client |
| F-SE-6 | The EC list (periodisk sammanställning) has one frequency per registration, goods monthly and services quarterly in one source (18, T6) | Input `ec_list_frequency`. A company that sells goods and services to the EU chooses MONTHLY |
| F-SE-7 | `deduction_cap` SUPPLIED_AMOUNT needs the caller to send the deductible tax amount per line | Used for representation (IR12, IR25), where the cap is per person and occasion: the amount comes from the line, as for leasing in DK |
| F-SE-8 | Import VAT can be accounted for in the return (rutor 50 and 60 to 62) only with a permission that was not checked, otherwise it is paid to customs and deducted with the customs invoice | Default rule P04 proposes the in-return code IMP25, the alternatives include I25, I12 and I06 for the customs invoice |

### Not in 0.1.0

The cash method, uttag (ruta 06), margin schemes (ruta 07), rent with voluntary liability (ruta 08), OSS and IOSS, the other reduced rates, the other deduction keys of DK (ESTIMATE, SECTOR, AREA), the sole proprietor's accounts beyond three inactive ones, K2 and K3 mapping of the chart, public holidays. As app content, planned and with no file: Peppol BIS Billing 3 profile and the Swedish Peppol payment rules, the pain.001 profile, SIE export, invoice texts, filing period advice. The creditor side of Autogiro was not described.

### Open

The country owner and the legal reviewer are to be named. The reviewer starts with the table "how well each part is sourced". The first Swedish client confirms the system accounts (F-SE-5), the code scheme (F-SE-1) and the roles. The DB tests of the apply (CountryPackageSeTests) were written but not run in this build (no database).
