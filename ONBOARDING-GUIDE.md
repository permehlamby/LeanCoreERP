# Onboarding-guide: finance-core til en ny kunde

Status: 2026-12-03, branch `implementation`. Guiden beskriver det, der er bygget i koden, og siger tydeligt, hvad der ikke er. Den er opdateret med sporene til og med F-IMPL-159 (IC, returvarer, e-fakturadatasæt og lager). Den er teknisk og henvender sig til kundens integrations- og økonomiansvarlige samt til den operatør, der sætter tenanten op.

Kildehenvisninger i parentes (`06`, `09`, ...) er specifikationsfilerne i repositoriet. Hvor guiden og en spec er uenige, er koden og `api/openapi.json` (se afsnit 11) afgørende.

---

## 1. Hvad finance-core er

Finance-core er en finanskerne med dobbelt bogholderi, moms, lager, ordrer og fakturering, der kun kan ændres gennem **kommandoer** over et HTTP-API.

| Princip | Betydning for kunden |
|---|---|
| Tenant og virksomhed | En **tenant** er kundens isolerede miljø. Under den ligger en eller flere **companies** (juridiske enheder) med egen valuta, kontoplan, perioder og nummerserier |
| Tenanten kommer fra tokenet | Aldrig fra body. En anmodning, der nævner en anden tenant end tokenets, afvises |
| Alt skriver gennem kommandoer | `POST /v1/{ressource}:{verb}`. Hver kommando er atomisk: alt eller intet |
| Idempotens | Hver kommando kræver en `Idempotency-Key`. Gentagelse med samme nøgle og samme indhold er sikker |
| Ingen kladder, ingen rettelser | Et bogført bilag ændres ikke. Det **tilbageføres**, og et nyt bogføres (`journal-documents:reverse`) |
| Fuldt resultat | Svaret indeholder alt, der blev oprettet, inkl. bilagsnummer, genererede moms- og afrundingslinjer. Ingen opfølgende læsning nødvendig |
| Hash-kæder | Bilag, momsangivelser, lager m.fl. er kædet med hash. `chains:verify` kontrollerer kæden |
| Ændringsfeed | Alle ændringer skrives til en outbox i samme transaktion. Apps læser dem med `events:list` |

Hvad der **ikke** er i API'et: oprettelse af tenant og company, anvendelse af landepakker, migrationer af databaseskemaet. Det er operatørens værktøj, `financecore-platform` (afsnit 3).

---

## 2. Det kræver en onboarding

| Rolle | Opgave | Værktøj |
|---|---|---|
| **Operatør** (Implement/TTC) | Database, skema, tenant, company, landepakke, kurser, aktivering, API-drift | `financecore-platform`, adgang med migrationsrollen |
| **Identitetsadministrator** (kunden) | Udsteder tokens med tenant og tilladelser | OpenID Connect-udbyder |
| **Integrationsudvikler** (kunden) | Kalder API'et fra ERP, webshop, bank m.m. | Dette dokument og OpenAPI |
| **Økonomiansvarlig** (kunden) | Kontoplan, perioder, moms, afstemning, årsafslutning | API-kommandoer |

Forløb, kort: **1** driftsmiljø → **2** tenant og company → **3** landepakke og moms → **4** tokens og tilladelser → **5** stamdata → **6** testbogføring i REHEARSAL → **7** migration → **8** aktivering og go-live.

---

## 3. Operatørens opsætning

### 3.1 Forudsætninger

| Hvad | Detaljer |
|---|---|
| Runtime | .NET 9 (SDK til bygning) |
| Database | PostgreSQL 15 eller nyere (Supabase er brugt i udviklingen) |
| Miljøvariabler | `FINANCECORE_ADMIN_DB` (migrationsrollen, til CLI) og `FINANCECORE_DB` (rollen `core_app`, til API). Begge som `postgresql://`-URI eller Npgsql-streng. Sæt begge eller ingen |
| Identitetsudbyder | Enhver OpenID Connect-udbyder (afsnit 4) |

### 3.2 Skema

```powershell
financecore-platform db status
financecore-platform db migrate --dry-run
financecore-platform db migrate
```

`db migrate` anvender de nummererede filer i `db/migrations` (nu 0001 til 0080; 0079 er IC-leverancer og 0080 sælgers adresse og kontohaver til e-fakturadatasættet), én gang hver og i rækkefølge. Filen `db/dist/finance-core-schema.sql` er kun til en tom database. Efter migrationen køres `db/tests/001_protection.sql` i databasen som kontrol.

### 3.3 Tenant, company, pakke, kurser, aktivering

```powershell
financecore-platform tenant create --code ACME --name "Acme" --purpose REHEARSAL --currencies DKK,EUR
financecore-platform company create --tenant ACME --code DK01 --name "Acme ApS" --country DK --currency DKK --reporting EUR
financecore-platform company setup --tenant ACME --company DK01 --package dk-minimal --year 2026
financecore-platform package apply-vat --tenant ACME --company DK01 --dir country-packages --package DK --vat-id DK12345678 --filing-frequency QUARTERLY --vat-profile 1 --first-fiscal-year-start 2026-01-01
financecore-platform rate add --tenant ACME --from DKK --to EUR --date 2026-03-15 --rate 0.134
financecore-platform company activate --tenant ACME --company DK01
```

| Punkt | Forklaring |
|---|---|
| `--purpose` | `PRODUCTION`, `REHEARSAL` eller `TEST`. En PRODUCTION-tenant tager kun **signerede** pakkearkiver (`--archive-dir` og `--trust`), og kun pakker med tilstand RELEASED |
| `dk-minimal` | Kontoplan, nummerserier (bl.a. `GL-JRN`), grundroller, opbevaringsregler og det åbne regnskabsår. **Ingen moms** |
| `package apply-vat` | Installerer DK-pakkens momsindhold: koder, bokse, regler, fradragsnøgler, afregningsrolle og serie. Se `VEJLEDNING-MOMS.md` for profiler og inputs |
| Kurser | Tilføjes pr. dag. Fallback-vinduet `rate_fallback_days` gælder. Der er ingen API-kommando til at oprette kurser, kun `exchange-rates:mark-used` |
| Aktivering | Kræver roller og serier på plads. `companies:check-readiness` (API, `read.config`) viser, hvad der mangler |
| Anchors | `financecore-platform anchors run --tenant ACME --tsa-url https://...` kører dagligt fra en planlægger. Se afsnit 10 for begrænsninger |

CLI'ens exit-koder: 0 udført, 1 afvist med stabil kode, 2 brugsfejl.

### 3.4 Kør API'et

API-projektet er `src/FinanceCore.Api`. Konfiguration sættes som miljøvariabler (dobbelt understregning for niveauer).

| Variabel | Standard | Betydning |
|---|---|---|
| `Auth__Authority` | – | OIDC-udbyderens adresse. Nøglerne hentes fra dens discovery-dokument. **Påkrævet i Production** |
| `Auth__Audience` | `financecore-api` | Tokenets audience |
| `Auth__TenantClaim` | `tenant_id` | Claim med tenanten |
| `Auth__PermissionsClaim` | `permissions` | Claim med tilladelser (flerværdi). `scope` (mellemrumsadskilt) læses også |
| `Auth__DevSigningKey` | – | Delt hemmelighed (mindst 32 tegn) til lokal udvikling. **API'et nægter at starte med den i Production** |
| `Api__CursorKey` | – | Base64, mindst 32 bytes. Signerer cursors. **Påkrævet i Production** og skal være ens på alle instanser |
| `Transport__ClientCertificate` | `None` | `None`, `Allow` eller `Require` (mTLS). Brug ikke `Require` bag en gateway, der afslutter TLS |
| `RateLimit__Enabled`, `__PermitLimit`, `__WindowSeconds` | til, 600, 60 | Glidende vindue pr. tenant |

Sundhedstjek: `GET /healthz`. OpenAPI-dokumentet: `GET /v1/openapi.json`. Begge er åbne og uden rate limit.

---

## 4. Adgang og sikkerhed

### 4.1 Token

`Authorization: Bearer <JWT>`. Tokenet skal indeholde:

| Claim | Brug |
|---|---|
| `tenant_id` | Tenanten. Mangler den: `403 AUTH.TENANT_MISSING` |
| `sub` | Aktøren. Gemmes som `posted_by` og lignende |
| `permissions` (flerværdi) eller `scope` | Tilladelser, se bilag B. Kernen tjekker kun, at navnet findes |
| `app_code` | Kun for registrerede apps. Kræves af `extensions:*`, `extension-definitions:*` og `events:ack`, `:list`, `:head` |
| `azp` eller `client_id` | Bruges som kaldende system, hvis `X-Source-System` mangler |
| `cnf` → `x5t#S256` | Valgfri: binder tokenet til et klientcertifikat (RFC 8705) |

Tilladelser og virksomhedsadgang tjekkes to gange: først på tokenet alene (P0a, før body læses), derefter mod den virksomhed, body nævner (P0b). En kalder uden tilladelsen lærer intet om skemaet eller idempotensnøglen.

### 4.2 Netværk

| Emne | Opførsel |
|---|---|
| TLS | Minimum 1.2 på serverens egne HTTPS-endpoints |
| mTLS | Valgfri. Med et bundet token kræves et klientcertifikat med samme SHA-256-aftryk, ellers `401 AUTH.CLIENT_CERTIFICATE_*` |
| Rate limit | Standard 600 kald pr. 60 sekunder pr. tenant. Derefter `429 API.RATE_LIMITED` med `Retry-After` (sekunder) |
| Størrelse | Body højst 4 MiB |
| Sikkerhedsheadere | Sættes af API'et |

---

## 5. API-konventioner

### 5.1 Anmodning

```
POST /v1/journal-documents:post
Authorization: Bearer <token>
Idempotency-Key: <højst 100 tegn>
X-Correlation-Id: <valgfri, højst 100 tegn>
X-Source-System: <valgfri, højst 50 tegn>
X-Tenant-Id: <valgfri, skal være lig tokenets tenant>
Content-Type: application/json

{ ...kommandoens payload... }
```

- **Alle** kommandoer er `POST`, også læsninger (`balances:query`, `sales-orders:get`). Body er payloaden. Der er ingen separat envelope.
- Feltnavne er `snake_case`. Ukendte felter afvises (`SCHEMA.UNKNOWN_FIELD`).
- Beløb og mængder er **strenge** med cifre (`"1250.00"`). Et JSON-tal accepteres på input, men strenge anbefales. Datoer er `yyyy-MM-dd`, tidspunkter ISO 8601, id'er UUID, hash i hex med små bogstaver.
- Beløb er fortegnsbehæftede: debet positiv, kredit negativ.
- `X-Correlation-Id` returneres altid i svaret. Findes den ikke, genereres den.

### 5.2 Svar

Succes, HTTP 200:

```json
{
  "status": "OK",
  "idempotent_replay": false,
  "command_log_id": "…uuid…",
  "result": { },
  "warnings": [ { "code": "RATE.FALLBACK_USED", "severity": "WARNING", "phase": "P3", "path": "", "retryable": false } ]
}
```

Fejl, `application/problem+json`:

```json
{
  "type": "…",
  "title": "REJECTED",
  "status": 422,
  "correlation_id": "…",
  "errors": [ { "code": "BALANCE.UNBALANCED_TC", "path": "", "params": { }, "phase": "P6", "retryable": false, "severity": "ERROR" } ]
}
```

| HTTP | `title` | Betydning |
|---|---|---|
| 400 | `REJECTED` | Kuvert eller payload passer ikke til kontrakten (P0, P1) |
| 401 | `UNAUTHENTICATED` | Intet gyldigt token, eller certifikatbinding fejler |
| 403 | `FORBIDDEN` | Tilladelse eller tenant mangler (`AUTH.*`) |
| 404 | `NOT_FOUND` | Kommandoen findes ikke (`API.COMMAND_NOT_FOUND`), eller noget, den nævner |
| 409 | `REJECTED`/`FAILED` | Idempotensnøgle brugt til en anden anmodning, eller et gentageligt konfliktsvar |
| 422 | `REJECTED` | Forretningsregler afviste anmodningen (P2 til P6) |
| 429 | – | Rate limit |
| 500, 503 | `FAILED` | Systemfejl (`SYSTEM.*`). Gentag med samme nøgle |

Fejl er **koder og parametre, aldrig tekst**. Oversættelse til brugerens sprog er klientens opgave. Op til 100 fejl returneres pr. svar. Uafhængige fejl i P2 til P6 kommer samlet, sorteret efter fase og position. `retryable: true` betyder, at den samme anmodning kan lykkes uden ændring.

### 5.3 Idempotens

| Situation | Resultat |
|---|---|
| Samme nøgle, samme indhold | Kommandoen kører ikke igen. Svaret genopbygges med `idempotent_replay: true` og viser nuværende tilstand |
| Samme nøgle, andet indhold | `IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST`. Intet køres |
| Afvist kommando | Efterlader intet. Ret og send igen med **samme** nøgle er tilladt |
| Systemfejl eller timeout | Send igen med samme nøgle. Det er altid sikkert |
| Samtidige kald med samme nøgle | Det andet venter og får derefter et replay |

Nøglen gælder pr. tenant. Brug en deterministisk nøgle fra kildedokumentet (for eksempel `shop-order-4711-invoice`), ikke en tilfældig pr. forsøg. Kommandoer, der opretter flere poster, afleder nøgler `<nøgle>#<n>`, så basisnøglen må højst være **90 tegn**.

### 5.4 Samtidighed

Stamdata og ordrer bruger optimistisk låsning: send `expected_version` fra seneste læsning. Er den forældet, kommer `CONFLICT.*` eller `CONFIG.ROW_VERSION_MISMATCH`. Læs igen og forsøg på ny.

### 5.5 Læsning, filtre og sider

- Lister returnerer `page.next_cursor` (null på sidste side). Standard `limit` er 100, maksimum 500. Mere giver `READ.LIMIT_EXCEEDED`.
- Cursors er **signerede** og bundet til forespørgslen. Gem dem som uigennemsigtige strenge. Skift af nøgle gør gamle cursors ugyldige (`READ.CURSOR_INVALID`).
- `contains` (fritekst) på ledger-ressourcer kræver et selskab og en afgrænsning (datointerval, konto eller partner) (`READ.CONTAINS_REQUIRES_SCOPE`). Resultater over grænsen afvises med `READ.RESULT_TOO_LARGE`. Store udtræk hører til de asynkrone eksportjob, som ikke er bygget endnu.
- `min_ledger_seq` på ledger-læsninger sikrer læs-egne-skrivninger (spec 09, 2.2): er den betjenende database bagud, afvises læsningen med `READ.STALE_SNAPSHOT` (gentagelig) i stedet for at returnere ufuldstændige data. Læsninger af ordrer bruger `min_outbox_position`.
- Persondata i partnerlæsninger kræver `include_pii: true`, tilladelsen `read.pii` og et `purpose_code`. Hver sådan læsning logges (`read-access-log:list`).

### 5.6 Hvad API'et ikke har

- **Ingen batchkommando.** Hvert bilag er ét kald. Planlæg parallelisme under rate limit.
- **Ingen VALIDATE-tilstand over HTTP.** Specen beskriver den, men HTTP-laget sætter ikke en tilstand. Forhåndsvisning findes kun, hvor en kommando har en egen `:preview` (`revaluation:preview`, `vat-returns:preview`).
- **Ingen webhooks.** Ændringer hentes med `events:list`.

---

## 6. Første kald

Sundhed og kontrakt:

```powershell
curl https://<vært>/healthz
curl https://<vært>/v1/openapi.json -o openapi.json
```

Find id'erne først. Virksomheden, kontoplanen, perioderne og nummerserierne læses med `:list` (tilladelse `read.config`), filtreret på felter i tabellen:

```powershell
curl -X POST https://<vært>/v1/gl-accounts:list `
  -H "Authorization: Bearer $env:TOKEN" -H "Idempotency-Key: ids-1" -H "Content-Type: application/json" `
  -d '{ "filter": { "company_id": "<uuid>", "account_no": "1000" } }'
```

Svaret har `result.items[]` med `account_id` og `page.next_cursor`. `companies:list` giver virksomhedens id.

Et bilag (kassekladde med to linjer), med konto-id'erne fra kontoplanen:

```powershell
curl -X POST https://<vært>/v1/journal-documents:post `
  -H "Authorization: Bearer $env:TOKEN" `
  -H "Idempotency-Key: demo-2026-0001" `
  -H "Content-Type: application/json" `
  -d '{
    "company_id": "<uuid>",
    "document_type": "JOURNAL",
    "document_date": "2026-03-15",
    "posting_date": "2026-03-15",
    "transaction_currency": "DKK",
    "header_text": "Testbilag",
    "lines": [
      { "line_ref": "1", "account_id": "<uuid>", "amount_tc": "1000.00" },
      { "line_ref": "2", "account_id": "<uuid>", "amount_tc": "-1000.00" }
    ]
  }'
```

Gentag kaldet uændret: svaret er det samme med `idempotent_replay: true`. Skift beløbet og behold nøglen: `409 IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST`.

Læs saldi bagefter (`min_ledger_seq` kan tilføjes, se afsnit 5.5):

```powershell
curl -X POST https://<vært>/v1/balances:query -H "Authorization: Bearer $env:TOKEN" -H "Idempotency-Key: read-1" -H "Content-Type: application/json" `
  -d '{ "company_id": "<uuid>", "mode": "<se OpenAPI>", "as_of_date": "2026-03-31" }'
```

(Også læsninger kræver headeren `Idempotency-Key`. Gyldige værdier for `mode` står i specen `09` og i den kørende OpenAPI.)

---

## 7. Funktionsområder

Hvert område nedenfor har sit kommandosæt i bilag A og sin spec. Tilstanden er den, koden har i dag.

### 7.1 Stamdata og konfiguration (spec 07)
Partnere (`business-partners:*`, `partner-tax-registrations:*`), virksomhedens bankkonti (`company-bank-accounts:*`), dimensioner, betalingsbetingelser, skatteklasser og -koder, momsregistreringer, varer, varegrupper, enheder, lagre, lagerlokationer, kontobestemmelse, kontoroller og gruppekontoplan. Alle skrivende kommandoer har `create`, `update`, `deactivate`, `reactivate` og bruger `expected_version`. Konfiguration med gyldighed bruger `create-version`.

### 7.2 Bogføring (spec 02, 06)
`journal-documents:post` med dokumenttyperne `JOURNAL`, `AP_INVOICE`, `AP_CREDIT`, `AR_INVOICE`, `AR_CREDIT`, `PAYMENT`. Kalderen sender kun basislinjer. Kernen tilføjer moms-, afrundings- og kursdifferencelinjer, beregner lokal, gruppe- og reportingbeløb, tildeler bilagsnummer og afviser ubalance i alle fire valutaer. Rettelser sker med `:reverse`. `:change-open-fields` ændrer kun de felter, der er åbne efter bogføring.

### 7.3 Åbne poster og clearing (spec 03)
`clearings:post` afstemmer åbne poster på samme konto og partner. `clearings:reset` fortryder. Læs åbne poster med `open-items:query`, aldring med `aging:query`, partnersaldi med `partner-balances:query`.

### 7.4 Perioder, revaluering, årsafslutning (spec 04, 05)
`fiscal-years:open`, `periods:soft-close`, `:hard-close`, `:reopen`, `revaluation:preview`/`:run`, `year-end:close`/`:reopen`. Hård lukning af en periode kræver en aktuel revaluering. Hård lukning og årsafslutning anmoder om anchors.

### 7.5 Moms (spec 08, 19; `VEJLEDNING-MOMS.md`)
Momskoden bestemmes af regler ud fra transaktionstype, lande, partnerens registrering, skatteklasse og konto. Flow: bogfør → luk periode (mindst SOFT_CLOSED) → `vat-returns:preview` → `:prepare` → `:record-filing` (selve indberetningen sker uden for kernen) → `:settle`. Løbende position: `vat-positions:get`. Understøttet: standardangivelse, EC-liste, OSS/IOSS, delvist fradrag, korrektionsmetoderne ADJUST_NEXT, SUPPLEMENTARY og REPLACEMENT.

### 7.6 Lager (spec 10, 16)
`stock-documents:post` (modtagelse, udlevering, regulering), glidende gennemsnit og FIFO, lot og serienumre, overførsler, reservationer, negativ beholdning, landed costs. Omkostningsdimensioner (cost center, profit center, business unit) på lagerjournaler tages fra lageret, ellers varegruppen (F-IMPL-139). Leveringer, modtagelser og returvarer af sporede linjer bærer lot eller serienummer (F-IMPL-136, 140). Prisdifferencer, kreditnotaer og tilbageførsel af leverandørfakturaer virker også for FIFO-, lot- og lagerlokale omkostningsnøgler (F-IMPL-137, 143, migration 0075).

Læsninger: `stock-balances:query`, `availability:query`, `stock-documents:get/list`, `stock-ledgers:query` (varens bevægelser med åbningssaldo og løbende kvantum og værdi), `stock-valuations:query` (lagerværdi pr. vare, varegruppe eller lager med afstemning til lagerkontiene) og `lot-traces:query` (et lots eller serienummers bevægelser).

### 7.7 Ordre-til-kontant og indkøb (spec 11, 22)
Salgs- og indkøbsordrer, levering og modtagelse, returvarer, salgs- og leverandørfakturaer (tre-vejs matchning mod modtagelser med GR/IR), kreditnotaer, dropship, fremmed valuta på lagerlinjer for modtagelse og leverandørfaktura. En salgsreturnering kan sætte varen tilbage med status QUARANTINE eller BLOCKED (F-IMPL-154). Reservationer oprettes automatisk også for sporede varer, tilføjede linjer og voksende mængder, og en tilbageført levering giver reservationen tilbage (F-IMPL-155, 156). En leverandørfaktura kan komme efter returnering af en modtagelseslinje (F-IMPL-157).

**Fakturaudstedelse.** `invoices:record-issue` registrerer udstedelsesbevis (format, reference, SHA-256), og `invoice-issue-records:list` læser dem (filtre på fakturatype, faktura, kanal, periode og hash). `einvoice-datasets:get` (`read.orders`) returnerer EN 16931-datasættet for en salgsfaktura med sælgers adresse, kontohaver og betalingsoplysninger, afrunding og forfaldent beløb samt en **fuldstændighedskontrol**, der viser, hvilke obligatoriske felter der mangler. Bankkonti oprettes med `company-bank-accounts:*`, og regelsættet vælges i virksomhedens indstillinger (migration 0076, 0077 og 0080). Selve udstedelsen (PDF, e-faktura, Peppol) sker uden for kernen. Åbne ordrer og ufakturerede linjer: `open-orders:query`, `uninvoiced:query`, `gr-ir:query`.

### 7.8 Koncern og intercompany (spec 23)
Konsolideringsindstillinger pr. selskab, gruppekontoplan med mapping, afstemning med `ic-reconciliations:query`. `group_id` og flere selskaber kan angives i `balances:query` og `aging:query`.

Intercompany-forløbet er bygget hele vejen: `ic-orders:create` og ændringerne `:change`, `:add-line`, `:change-line-dates`, `:close-line` og `:cancel` (de enkeltselskabs-kommandoer afviser en ordre i et par), `ic-deliveries:post` og `:reverse` (migration 0079), `ic-invoices:create` med servicelinjer, lagerlinjer, fremmed valuta og moms mellem selskaberne (`buyer_tax_code_id` og `buyer_tax_amount`, ens moms på begge sider, ellers `ORDER.IC_INVOICE_TAX_MISMATCH`) og `ic-invoices:reverse`. Lister af ordrer, leverancer, modtagelser og fakturaer kan filtreres på `ic_transaction_id`, og et `:get` kan tage `include=ic_pair` for modpartens selskab og bilag. `intercompany-documents:post` og `:reverse` bogfører rene IC-bilag.

### 7.9 Migration (spec 13)
Migrationsbatch: `open` → `stage` → `validate` → `declare-totals` → `reconcile` → `commit` → `seal`, med `approve` (four-eyes) og `rollback`. Understøttet: åbningsbalancer, åbne poster og `legacy_tax_summary`. Historik er ikke bygget (afsnit 10).

### 7.10 Compliance (spec 12)
Opbevaringsregler (`retention-rules:create-version`), legal holds, `anonymisation:run` for snapshots og partnere. Data subject requests (`data-subject-requests:*`) er bygget (F-IMPL-133, migration 0074).

### 7.11 Apps, udvidelser og ændringsfeed (spec 15)
Apps registreres med `apps:register` og får navnerum og abonnementer. Egne felter på stamdata og dokumenter defineres med `extension-definitions:create` og skrives med `extensions:set`. Ændringsfeedet:

| Kommando | Brug |
|---|---|
| `events:list` | `since_position` (eksklusiv), `limit` (standard 500, højst 5.000), filtre på type, selskab og enhed. Returnerer `next_position` og `head_position` |
| `events:ack` | Sætter forbrugerens offset, kun fremad |
| `events:head` | Seneste position |
| `events:rewind` | Sætter offset tilbage til genafspilning (`apps.manage`) |

Levering er **mindst én gang** og i total rækkefølge pr. tenant. En forbruger skal være idempotent (hændelser bærer `correlation_id` og `entity_version`). En forbruger inaktiv længere end 90 dage får `EVENT.POSITION_EXPIRED` og skal resynkronisere fra læse-API'erne.

### 7.12 Kontrol og revision
`chains:status` og `chains:verify` genberegner hash og tjekker kæden (kør dem efter afregning og årsafslutning). `audit-events:query` og `documents:get-context` giver revisionsspor. `read-access-log:list` viser, hvem der har læst persondata.

---

## 8. Anbefalet forløb for en ny kunde

| # | Trin | Hvem | Færdig når |
|---|---|---|---|
| 1 | Database, skema, `db migrate`, SQL-kontrol | Operatør | `db status` viser alle migrationer, 001_protection.sql bestået |
| 2 | API deployet med `Auth__Authority`, `Api__CursorKey`, rate limit | Operatør | `/healthz` svarer, `/v1/openapi.json` hentes |
| 3 | Tenant (REHEARSAL), company, `dk-minimal`, `apply-vat`, kurser | Operatør | `companies:check-readiness` uden mangler |
| 4 | Tokens med `tenant_id` og tilladelser pr. system. Én identitet pr. integration, mindst mulige tilladelser | Kundens IdP-ansvarlige | Et testkald lykkes, et uden tilladelse giver `AUTH.PERMISSION_MISSING` |
| 5 | Stamdata: partnere og momsregistreringer, varer, lagre, betalingsbetingelser | Integration | Partnere og varer kan læses tilbage |
| 6 | Testbogføring og en hel momsperiode i REHEARSAL: bogfør, luk, `preview`, `prepare`, `settle`, `chains:verify` | Økonomi og integration | Tallene stemmer med kundens forventning |
| 7 | Migration af åbningsbalancer og åbne poster i REHEARSAL, afstemning mod kundens trial balance | Operatør og økonomi | `seal` uden fejl |
| 8 | Fejlhåndtering: 409, 422, 429, 5xx, replay | Integration | Klienten genforsøger kun `retryable` og systemfejl, med samme nøgle |
| 9 | PRODUCTION-tenant: signeret og RELEASED landepakke, verificeret EU-medlemsliste | Operatør | Pakken accepteres uden `PACKAGE.NOT_RELEASED` |
| 10 | Aktivering og go-live, daglig `anchors run` | Operatør | Første rigtige bilag bogført, kæde verificeret |

---

## 9. Kendte forskelle mellem dokumentation og kode

1. **`api/openapi.json` dækker nu hele kataloget** (F-IMPL-138). Tidligere havde filen kun posting- og config-modulerne. Hosten og testen bruger nu samme modulliste (`CommandModules`), og en test fejler, hvis et modul mangler. `GET /v1/openapi.json` og filen er ens.
2. `VEJLEDNING-MOMS.md` er delvist forældet: den nævner 28 migrationer og skriver, at signering ikke er bygget, men signeret pakkearkiv og `package verify` findes nu.
3. Specerne skriver om kommandoer, der ikke findes i kataloget (`journal-documents:post-batch`, `number-series-assignments:create`, `config-packages:apply`, `fiscal-years:open-history`).

---

## 10. Ikke bygget endnu

Det, kunden ikke kan regne med i dag:

| Område | Mangler |
|---|---|
| **Læsning af opsætning** | Bygget (F-IMPL-138): `companies`, `gl-accounts`, `fiscal-years`, `fiscal-periods`, `number-series`, `account-role-assignments`, `exchange-rates`, momskoder m.fl. som `:list` og `:get`, kun med `read.config`. Mangler: `as_of`, sortering, includes, `vat-deduction-rates` og `tenant-currencies` |
| **Valutakurser** | Kan læses (`exchange-rates:list`), men oprettes kun via CLI (`rate add`) |
| **Migration** | Historik (historieår, HISTORY-chunk, CLOSING), `legacy_id_map`, lager, ordrer, dropship og reservationer som migrationsrecords, VALIDATE-tilstand, kontroltotaler som egne ressourcer |
| **Landepakker** | `config-packages:diff`, VALIDATE-tilstand. DK-pakken er **DRAFT**, der er ingen navngiven juridisk reviewer, og EU-medlemsliste (`ref_country_eu_membership`) er UNVERIFIED. En PRODUCTION-tenant kan derfor ikke tage DK-pakken i brug endnu |
| **GDPR og drift** | Planlagt anonymisering med dry-run, anonymisering af `is_pii`-udvidelsesværdier, `retention:extend`, eksportjob, tenant-sletning, outbox-purge. En planlægger til læselog-jobbene |
| **Anchors** | Tjek af certifikatkæden til en betroet rod, valg af og test mod en rigtig tidsstempelmyndighed, en jobvært i API'et |
| **API** | Batchkommando, delt rate limit mellem instanser, rotation af cursor-nøglen, gateway |
| **Moms** | Årsregulering af foreløbig fradragssats, investeringsgoder, kontantmoms, `VAT_PERIOD_COMPLETE`, tilføjelse af OSS-koder (skal oprettes manuelt) |
| **Lager og ordrer** | Returvarer med disposition SCRAP og alle dispositioner på indkøbs- og dropship-returvarer (`LIMIT.RETURN_DISPOSITION_NOT_BUILT`), lagerværdi i fremmed valuta for andet end modtagelser (`LIMIT.STOCK_FOREIGN_CURRENCY_NOT_BUILT`), leverandørfaktura i fremmed valuta, når modtagelsen ikke er værdisat i samme valuta, og kreditnota af en linje, der venter på sin modtagelse (`LIMIT.INVOICE_FOREIGN_CURRENCY_NOT_BUILT`, `LIMIT.CREDIT_UNRECEIVED_NOT_BUILT`), `receipt_legacy_ref` |
| **Fakturering** | Selve udstedelsen og afsendelsen. E-fakturadatasættet er bygget, men dækker salgsfakturaer, og dets fuldstændighed afhænger af, at virksomhedens adresse og bankkonti er lagt ind. Betalingsfiler og bankafstemning er ikke bygget |
| **Udenfor kernen** | Udstedelse og afsendelse af fakturaer, bankfiler, selve momsindberetningen til SKAT, UI, webhooks |

Planen og rækkefølgen står i `PLAN-FREMADRETTET.md`.

---

## Bilag A. Kommandokatalog

317 kommandoer i 101 ressourcer, genereret fra `api/openapi.json`, som dækker hele kataloget. Alle er `POST /v1/{ressource}{kommando}`. Felter pr. kommando står i OpenAPI-dokumentet.

| Ressource | Kommandoer | Tilladelse |
|---|---|---|
| `account-determinations` | `:create` `:create-version` (`write.config`)<br>`:list` (`read.config`) | pr. kommando |
| `account-dimension-rules` | `:create` `:update` | `write.config` |
| `account-group-mappings` | `:create` (`write.config`)<br>`:list` (`read.config`) | pr. kommando |
| `account-ledgers` | `:query` | `read.ledger` |
| `account-role-assignments` | `:create` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `aging` | `:query` | `read.ledger` |
| `anchors` | `:create` | `anchor.create` |
| `anonymisation` | `:run` | `retention.manage` |
| `app-namespaces` | `:create` | `apps.manage` |
| `app-subscriptions` | `:set` | `apps.manage` |
| `apps` | `:deactivate` `:reactivate` `:register` `:update` | `apps.manage` |
| `audit-events` | `:query` | `read.audit` |
| `availability` | `:query` | `read.inventory` |
| `balances` | `:query` | `read.ledger` |
| `business-partners` | `:create` `:deactivate` `:reactivate` `:update` (`write.master`)<br>`:get` `:list` `:search` (`read.config`) | pr. kommando |
| `chains` | `:status` (`read.audit`)<br>`:verify` (`chain.verify`) | pr. kommando |
| `clearings` | `:post` (`clearing.post`)<br>`:reset` (`clearing.reset`) | pr. kommando |
| `companies` | `:activate` (`company.activate`)<br>`:check-readiness` `:get` `:list` (`read.config`) | pr. kommando |
| `company-bank-accounts` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `company-consolidation-settings` | `:create-version` (`write.config`)<br>`:list` (`read.config`) | pr. kommando |
| `company-order-settings` | `:create-version` | `write.config` |
| `company-vat-registrations` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `data-subject-requests` | `:complete` `:create` `:decide` `:update-status` `:withdraw` | `dsr.manage` |
| `dimension-types` | `:create` `:deactivate` `:reactivate` `:update` (`write.master`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `dimension-values` | `:create` `:deactivate` `:reactivate` `:update` (`write.master`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `documents` | `:get-context` | `read.ledger` |
| `dropship-confirmations` | `:post` `:reverse` | `dropship.confirm` |
| `einvoice-datasets` | `:get` | `read.orders` |
| `events` | `:ack` (`events.consume`)<br>`:head` `:list` (`read.events`)<br>`:rewind` (`apps.manage`) | pr. kommando |
| `exchange-rates` | `:get` `:list` (`read.config`)<br>`:mark-used` (`write.config`) | pr. kommando |
| `extension-definitions` | `:create` `:deactivate` `:update` (`ext.define`)<br>`:list` (`read.config`) | pr. kommando |
| `extensions` | `:clear` `:set` | `ext.write` |
| `fiscal-calendars` | `:get` `:list` | `read.config` |
| `fiscal-periods` | `:list` | `read.config` |
| `fiscal-years` | `:list` (`read.config`)<br>`:open` (`period.admin`) | pr. kommando |
| `gl-accounts` | `:get` `:list` | `read.config` |
| `gr-ir` | `:query` (`read.orders`)<br>`:reverse-write-off` `:write-off` (`purchase.invoice`) | pr. kommando |
| `group-chart-accounts` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `ic-deliveries` | `:post` `:reverse` | `ic.deliver` |
| `ic-invoices` | `:create` `:reverse` | `ic.invoice` |
| `ic-orders` | `:add-line` `:cancel` `:change` `:change-line-dates` `:close-line` `:create` | `ic.order` |
| `ic-reconciliations` | `:query` | `read.ledger` |
| `intercompany-documents` | `:post` `:reverse` | `intercompany.post` |
| `invoice-issue-records` | `:list` | `read.ledger` |
| `invoices` | `:record-issue` | `sales.invoice` |
| `item-companies` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `item-groups` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `item-trackings` | `:get` `:list` (`read.config`)<br>`:set-status` (`write.config`) | pr. kommando |
| `item-unit-conversions` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `item-warehouses` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `items` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `journal-documents` | `:change-open-fields` (`journal.change`)<br>`:get` `:list` (`read.ledger`)<br>`:post` (`journal.post`)<br>`:reverse` (`journal.reverse`) | pr. kommando |
| `landed-costs` | `:allocate` `:reverse` | `landed_cost.allocate` |
| `ledgers` | `:get` `:list` | `read.config` |
| `legal-holds` | `:add-documents` `:place` `:release` | `hold.manage` |
| `lot-traces` | `:query` | `read.inventory` |
| `migration-batches` | `:abort` `:declare-totals` `:open` `:reconcile` `:validate` (`migration.manage`)<br>`:approve` `:commit` `:rollback` `:seal` (`migration.commit`)<br>`:get` `:list` (`read.audit`) | pr. kommando |
| `migration-records` | `:list` (`read.audit`)<br>`:stage` (`migration.stage`) | pr. kommando |
| `number-series` | `:get` `:list` | `read.config` |
| `number-series-assignments` | `:get` `:list` | `read.config` |
| `open-items` | `:query` | `read.ledger` |
| `open-orders` | `:query` | `read.orders` |
| `partner-balances` | `:query` | `read.ledger` |
| `partner-tax-registrations` | `:create` `:deactivate` `:reactivate` `:update` | `write.master` |
| `payment-terms` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `periods` | `:hard-close` (`period.hard_close`)<br>`:reopen` (`period.reopen`)<br>`:soft-close` (`period.admin`) | pr. kommando |
| `posting-windows` | `:get` `:list` | `read.config` |
| `purchase-credit-notes` | `:post` `:reverse` | `purchase.invoice` |
| `purchase-invoices` | `:get` `:list` (`read.orders`)<br>`:post` `:reverse` (`purchase.invoice`) | pr. kommando |
| `purchase-orders` | `:add-line` `:cancel` `:change` `:change-line-dates` `:close-line` `:create` (`purchase.order`)<br>`:get` `:list` (`read.orders`) | pr. kommando |
| `purchase-receipts` | `:get` `:list` (`read.orders`)<br>`:post` `:reverse` (`purchase.receive`) | pr. kommando |
| `purchase-returns` | `:get` `:list` (`read.orders`)<br>`:post` `:reverse` (`purchase.return`) | pr. kommando |
| `read-access-log` | `:list` | `read.audit` |
| `reservations` | `:adjust` `:create` `:release` | `stock.reserve` |
| `retention-rules` | `:create-version` | `retention.manage` |
| `revaluation` | `:preview` (`revaluation.preview`)<br>`:run` (`revaluation.run`) | pr. kommando |
| `sales-credit-notes` | `:create` `:reverse` | `sales.invoice` |
| `sales-deliveries` | `:get` `:list` (`read.orders`)<br>`:post` `:reverse` (`sales.deliver`) | pr. kommando |
| `sales-invoices` | `:create` `:reverse` (`sales.invoice`)<br>`:get` `:list` (`read.orders`) | pr. kommando |
| `sales-orders` | `:add-line` `:cancel` `:change` `:change-line-dates` `:close-line` `:create` (`sales.order`)<br>`:get` `:list` (`read.orders`) | pr. kommando |
| `sales-returns` | `:get` `:list` (`read.orders`)<br>`:post` `:reverse` (`sales.return`) | pr. kommando |
| `stock-balances` | `:query` | `read.inventory` |
| `stock-documents` | `:get` `:list` (`read.inventory`)<br>`:post` (`stock.post`)<br>`:reverse` (`stock.reverse`) | pr. kommando |
| `stock-ledgers` | `:query` | `read.inventory` |
| `stock-valuations` | `:query` | `read.inventory` |
| `tax-classes` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `tax-code-versions` | `:get` `:list` | `read.config` |
| `tax-codes` | `:create` `:create-version` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `tax-determination-rules` | `:create` `:create-version` | `write.config` |
| `tax-return-boxes` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:list` (`read.config`) | pr. kommando |
| `trial-balances` | `:query` | `read.ledger` |
| `uninvoiced` | `:query` | `read.orders` |
| `unit-conversions` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `units` | `:list` | `read.config` |
| `vat-deduction-keys` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `vat-deduction-rates` | `:create-version` | `write.config` |
| `vat-positions` | `:get` | `read.ledger` |
| `vat-returns` | `:get` `:list` (`vat.read`)<br>`:prepare` `:preview` (`vat.prepare`)<br>`:record-filing` (`vat.file`)<br>`:reverse-settlement` `:settle` (`vat.settle`) | pr. kommando |
| `warehouse-locations` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `warehouses` | `:create` `:deactivate` `:reactivate` `:update` (`write.config`)<br>`:get` `:list` (`read.config`) | pr. kommando |
| `year-end` | `:close` (`year_end.close`)<br>`:reopen` (`year_end.reopen`) | pr. kommando |

## Bilag B. Tilladelser

Listen er fast (spec 06, afsnit 8). Hver kommando kræver præcis én.

| Område | Tilladelser |
|---|---|
| Journal | `journal.post`, `journal.reverse`, `journal.change`, `post.soft_closed`, `change.soft_closed`, `intercompany.post` |
| Clearing | `clearing.post`, `clearing.reset` |
| Perioder og år | `period.admin`, `period.hard_close`, `period.reopen`, `revaluation.run`, `revaluation.preview`, `year_end.close`, `year_end.reopen` |
| Kæder | `anchor.create`, `chain.verify` |
| Konfiguration | `write.config`, `write.master`, `config.apply`, `company.activate`, `history.open` |
| Migration | `migration.manage`, `migration.stage`, `migration.commit` |
| Moms | `vat.prepare`, `vat.file`, `vat.settle`, `vat.read` |
| Lager | `stock.post`, `stock.reverse`, `stock.reserve`, `landed_cost.allocate` |
| Ordrer | `sales.order`, `sales.deliver`, `sales.return`, `sales.invoice`, `purchase.order`, `purchase.receive`, `purchase.return`, `purchase.invoice`, `dropship.confirm`, `ic.order`, `ic.deliver`, `ic.invoice`, `order.promise` |
| Compliance | `retention.manage`, `hold.manage`, `dsr.manage`, `export.*`, `tenant.delete.request`, `tenant.delete.approve` |
| Udvidelser og feed | `ext.define`, `ext.write`, `events.consume`, `apps.manage` |
| Læsning | `read.ledger`, `read.config`, `read.pii`, `read.legal_snapshot`, `read.audit`, `read.cross_company`, `read.inventory`, `read.orders`, `read.events` |

Tenant-oprettelse, suspendering og tenant-sletning udføres af platformoperatøren og er ikke tenant-tilladelser.

## Bilag C. Fejlområder

Koder er `OMRÅDE.NAVN`. Den fulde enumeration står i OpenAPI-skemaet `Error.code`.

| Område | Typisk betydning |
|---|---|
| `SCHEMA` | Manglende eller forkert felt, ukendt felt, dublet `line_ref` |
| `AUTH`, `API` | Token, tilladelse, tenant, certifikat, rate limit |
| `IDEMPOTENCY` | Nøgle genbrugt til anden anmodning |
| `MASTER`, `ACCOUNT`, `ACCOUNT_RULE`, `CURRENCY`, `RATE` | Reference ukendt, inaktiv eller spærret. Kontoregel brudt. Kurs mangler |
| `PERIOD`, `POSTING`, `FISCAL_YEAR`, `CLOSE`, `REVAL` | Periode eller år lukket, uden for bogføringsvindue, årsafslutning |
| `BALANCE`, `TAX`, `VAT` | Ubalance, momsbestemmelse og -afregning |
| `REVERSAL`, `CLEARING`, `CONFLICT`, `LOCK` | Tilbageførsel og clearing. Version forældet |
| `INVENTORY`, `ORDER`, `MATCH`, `STOCK`, `FULFILMENT` | Lager, ordrer, matchning |
| `MIGRATION`, `PACKAGE`, `CONFIG`, `COMPANY`, `TENANT` | Migration, landepakker, opsætning |
| `EXT`, `APP`, `EVENT`, `READ` | Udvidelser, apps, feed, læsninger |
| `RETENTION`, `HOLD`, `DSR`, `SNAPSHOT` | Compliance |
| `SYSTEM` | Deadlock, timeout, utilgængelig. Gentag med samme nøgle |
| `LIMIT` | Pladsholder for noget, der ikke er bygget, aldrig en forretningsregel |

## Bilag D. Hvor står hvad

| Emne | Fil |
|---|---|
| Designprincipper og beslutninger | `00-design-principles.md.txt`, `01-adr-log.md.txt` |
| Bilag, clearing, perioder, revaluering | `02` til `05` |
| Kommandokontrakter, fejl, tilladelser | `06-command-contracts.md` |
| Stamdata og konfiguration | `07-configuration-and-master-data.md` |
| Moms | `08-vat.md`, `19-partial-input-vat-deduction.md`, `VEJLEDNING-MOMS.md` |
| Læse-API'er | `09-read-apis.md` |
| Lager, ordrer, fakturering | `10`, `11`, `16`, `21`, `22` |
| Compliance og GDPR | `12-compliance.md` |
| Migration | `13-migration.md` |
| Apps, udvidelser, feed | `15-platform-extensions.md` |
| Landepakker | `18-country-packages.md`, `country-packages/` |
| Konsolidering | `23-consolidation-data.md` |
| Database, CLI, API-opsætning | `db/README.md` |
| Plan og åbne beslutninger | `PLAN-FREMADRETTET.md` |
