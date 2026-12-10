# Country package DE

## 0.1.0 (DRAFT, 2026-12-10, F-IMPL-165)

First German package, with the scope of SE 0.1.0 and DK 0.5.0 (finance core and VAT). **Nothing is verified and no source document was read in this build: the whole content was authored from knowledge** and is UNVERIFIED (see verification.json). The state is DRAFT, so a PRODUCTION tenant refuses it.

### Content

- `core/gl_account.json`: 120 accounts, an authored subset of SKR03 (not the complete chart, not SKR04). 15 suffixed accounts are system accounts (horizontal dimensions of SKR03 accounts, `standard_account_code` = the base account). 1800 and 1890 are inactive.
- `core/tax_return_box.json`: 22 boxes, one per Kennzahl of the Umsatzsteuer-Voranmeldung that the codes use (`DE_KZnn`), plus `DE_T_*` for the 19 and 7 per cent tax amounts the form computes from a base.
- `core/tax_code.json`: 23 codes in business types 1 to 4: sales at 19 and 7 per cent, exempt, intra-EU supply (goods, services, triangulation), export, reverse charge (§ 13b, sales side), domestic purchases with full, 70 per cent (Bewirtung), partial (PRO_RATA) and no deduction, intra-EU acquisition at 19 and 7 per cent, § 13b purchases from abroad and domestic, import VAT, triangulation acquisition.
- `core/tax_determination_rule.json`: 11 rules, as in SE and DK (domestic 20, EU and third country 50, journal 90).
- Key PRO_RATA (no rate shipped), registration, company settings (e-invoice rule set), payment terms, role assignments, account determination (12 roles), number series (same structure as DK, German descriptions), retention.
- Retention: 10 years from the end of the calendar year of the record (`CALENDAR_YEAR_END_OF_RECORD`), invoices issued 8, orders and fulfilment 6.
- App content: SKR03 class and block structure, UStVA layout with the derived Kz 83, IBAN, ISO 11649 reference and SEPA creditor identifier with check algorithms and vectors computed by the build.

### How well each part is sourced

All of it is from knowledge. Weakest and to be reconciled first: account numbers and names (in particular 1572, 1574, 1577, 1772, 1774, 1787, 3120, 3125, 3420, 3425, 8336, 8337 and the 8xxx names), the Kennzahlen 21, 42, 46, 47, 60, 84, 85, 61, 67 and the form construction of the `DE_T_*` boxes, the 70 per cent Bewirtung rule, the 8 year invoice period, the assignment of core record classes to legal categories, and the Kz 83 formula.

### Not in 0.1.0

Ist-Versteuerung (cash method, needs ADR-199), SKR04 (the apply has no option to choose a chart template), DATEV export and Steuerschlüssel, XRechnung and ZUGFeRD profile and the e-invoice mandate dates, German SEPA and DTA file profiles, OSS and IOSS, margin schemes, Kleinunternehmer, average-rate schemes, other rates, invoice texts, the Kennzahlen not listed in `core/tax_return_box.json`. Frequencies: MONTHLY and QUARTERLY only (the annual return is a separate filing).

### Tests

`CountryPackageContentTests` (Core, theory over DK, SE and DE, plus two DE tests) pass. `CountryPackageDeTests` (Data, 4 tests) builds but has **not been run**: no database was available. The archive packs and verifies with a development key.
