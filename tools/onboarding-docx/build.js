// Builds ONBOARDING-GUIDE.docx, the customer edition of ONBOARDING-GUIDE.md: internal references are removed (F-IMPL ids, spec numbers, the section on
// differences between documentation and code, the file index). Usage: npm install, then: node build.js [output.docx]  (IM_LOGO=path	ologo_full_black.png for the cover)
const fs = require('fs');
const path = require('path');
const {
  Document, Packer, Paragraph, TextRun, Table, TableRow, TableCell, WidthType, ShadingType, BorderStyle, AlignmentType, HeadingLevel,
  LevelFormat, Header, Footer, PageNumber, ImageRun, TableOfContents, PageBreak, TabStopType
} = require('docx');

const SRC = path.join(__dirname, '..', '..', 'ONBOARDING-GUIDE.md');
const OUT = process.argv[2] || path.join(__dirname, '..', '..', 'ONBOARDING-GUIDE.docx');
// the Implement logo (logo_full_black.png of the implement-design skill): set IM_LOGO, the cover is built without it if the file is missing
const LOGO = process.env.IM_LOGO;

const C = { text: '1F2023', ash: '30373B', primary: '67817F', secondary: 'B9C7C2', grey: 'A8A5A1', warm: 'F8F5E7', tint: 'EEF2F0' };

// ---------------------------------------------------------------- customer edition of the markdown
let md = fs.readFileSync(SRC, 'utf8').replace(/\r\n/g, '\n');
function cut(from, to) { const a = md.indexOf(from); const b = to ? md.indexOf(to, a + 1) : md.length; if (a < 0 || b < 0) throw new Error('cut ' + from); md = md.slice(0, a) + md.slice(b); }
function rep(a, b) { if (!md.includes(a)) { console.warn('skip: ' + a.slice(0, 50)); return; } md = md.split(a).join(b); }

// title block and the internal reading note
cut('# Onboarding-guide', '## 1. Hvad finance-core er');
// section 9 (internal differences) and appendix D (internal file index)
cut('## 9. Kendte forskelle mellem dokumentation og kode', '## 10. Ikke bygget endnu');
cut('## Bilag D.');
rep('## 10. Ikke bygget endnu', '## 9. Ikke bygget endnu');
rep('Planen og rækkefølgen står i `PLAN-FREMADRETTET.md`.\n', '');
// internal ids and references
md = md.replace(/ ?\((?:F-IMPL-\d+(?:(?:, | og | til )\d+)*)(?:, migration \d+)?\)/g, '');
md = md.replace(/ ?\(F-IMPL-\d+[^)]*\)/g, '');
md = md.replace(/F-IMPL-\d+(?:(?:, | og | til )\d+)*/g, '');
md = md.replace(/ \(spec [0-9, ;]+(?:, afsnit \d+)?(?:, \d+\.\d+)?(?:; `VEJLEDNING-MOMS.md`)?\)/g, '');
md = md.replace(/ ?\(spec \d+, \d+\.\d+\)/g, '');
md = md.replace(/ ?\(migration \d{4}(?:, \d{4})*(?: og \d{4})?\)/g, '');
md = md.replace(/ ?\(Bygget\)/g, '');
rep('Se `VEJLEDNING-MOMS.md` for profiler og inputs', 'Se den separate momsvejledning for profiler og inputs');
rep('Listen er fast (spec 06, afsnit 8). Hver kommando', 'Listen er fast. Hver kommando');
rep('Specen beskriver den, men HTTP-laget', 'Kontrakten beskriver den, men HTTP-laget');
rep('står i specen `09` og i den kørende OpenAPI', 'står i OpenAPI-dokumentet');
rep('Bygget: `companies`', 'Bygget: `companies`');
md = md.replace(/ \(`VEJLEDNING-MOMS.md`\)/g, '');
md = md.replace(/`VEJLEDNING-MOMS.md`/g, 'momsvejledningen');
md = md.replace(/F-IMPL-\d+/g, '');
md = md.replace(/ +\)/g, ')').replace(/\( +/g, '(').replace(/  +/g, ' ');
md = md.replace(/, ,/g, ',');
// the repository paths that a customer does not have
rep('`api/openapi.json`, som dækker hele kataloget', 'OpenAPI-dokumentet (`GET /v1/openapi.json`), som dækker hele kataloget');
rep('genereret fra OpenAPI', 'genereret fra OpenAPI');

if (process.env.DUMP) fs.writeFileSync(process.env.DUMP, md);
// ---------------------------------------------------------------- inline
function runs(text, base = {}) {
  const out = [];
  const parts = text.split(/(`[^`]+`|\*\*[^*]+\*\*|<br>)/g).filter((p) => p !== '');
  for (const p of parts) {
    if (p === '<br>') out.push(new TextRun({ break: 1, ...base }));
    else if (p.startsWith('`')) out.push(new TextRun({ text: p.slice(1, -1), font: 'Courier New', size: (base.size || 21) - 2, color: C.ash, ...pick(base, ['bold']) }));
    else if (p.startsWith('**')) out.push(new TextRun({ text: p.slice(2, -2), bold: true, ...base }));
    else out.push(new TextRun({ text: p, ...base }));
  }
  return out;
}
const pick = (o, ks) => Object.fromEntries(ks.filter((k) => k in o).map((k) => [k, o[k]]));

// ---------------------------------------------------------------- blocks
const CONTENT_W = 9638; // A4, 2 cm margins
const lines = md.split('\n');
const body = [];
const numberingConfigs = [];
let numCounter = 0;

function paragraph(text) { return new Paragraph({ children: runs(text), spacing: { after: 120, line: 288 } }); }

function table(rows) {
  const cells = rows.map((r) => r.split('|').slice(1, -1).map((c) => c.trim()));
  const header = cells[0]; const data = cells.slice(2);
  const n = header.length;
  const weights = header.map((_, i) => {
    const max = Math.max(...[header[i], ...data.map((r) => r[i] || '')].map((t) => t.replace(/`/g, '').replace(/<br>/g, ' ').length));
    return Math.min(Math.max(max, 10), 70);
  });
  const total = weights.reduce((a, b) => a + b, 0);
  let widths = weights.map((w) => Math.floor((w / total) * CONTENT_W));
  widths[n - 1] += CONTENT_W - widths.reduce((a, b) => a + b, 0);
  const border = { style: BorderStyle.SINGLE, size: 4, color: C.secondary };
  const borders = { top: border, bottom: border, left: border, right: border };
  const mk = (t, i, head) => new TableCell({
    width: { size: widths[i], type: WidthType.DXA }, borders,
    shading: head ? { type: ShadingType.CLEAR, fill: C.secondary, color: 'auto' } : undefined,
    margins: { top: 60, bottom: 60, left: 100, right: 100 },
    children: [new Paragraph({ children: runs(t, { size: 18, bold: head || undefined }), spacing: { after: 0 } })]
  });
  return new Table({
    width: { size: CONTENT_W, type: WidthType.DXA }, columnWidths: widths,
    rows: [
      new TableRow({ tableHeader: true, cantSplit: true, children: header.map((t, i) => mk(t, i, true)) }),
      ...data.map((r) => new TableRow({ cantSplit: true, children: header.map((_, i) => mk(r[i] || '', i, false)) }))
    ]
  });
}

function codeBlock(codeLines) {
  const out = [];
  codeLines.forEach((l, i) => out.push(new Paragraph({
    children: [new TextRun({ text: l === '' ? ' ' : l, font: 'Courier New', size: 17, color: C.text })],
    shading: { type: ShadingType.CLEAR, fill: C.warm, color: 'auto' },
    indent: { left: 120, right: 120 },
    spacing: { before: i === 0 ? 80 : 0, after: i === codeLines.length - 1 ? 160 : 0 },
    keepLines: true
  })));
  return out;
}

for (let i = 0; i < lines.length; i++) {
  const l = lines[i];
  if (l.trim() === '' || l.trim() === '---') continue;
  if (l.startsWith('```')) {
    const code = []; i++;
    while (i < lines.length && !lines[i].startsWith('```')) code.push(lines[i++]);
    body.push(...codeBlock(code)); continue;
  }
  if (l.startsWith('|')) {
    const rows = []; while (i < lines.length && lines[i].startsWith('|')) rows.push(lines[i++]); i--;
    body.push(table(rows)); body.push(new Paragraph({ children: [], spacing: { after: 120 } })); continue;
  }
  let m;
  if ((m = l.match(/^(#{1,3}) (.*)$/))) {
    const level = m[1].length; const text = m[2];
    const heading = [HeadingLevel.HEADING_1, HeadingLevel.HEADING_2, HeadingLevel.HEADING_3][level - 1];
    body.push(new Paragraph({ heading, children: [new TextRun({ text })], pageBreakBefore: level === 1 && /^Bilag A/.test(text) }));
    continue;
  }
  if (/^- /.test(l)) {
    while (i < lines.length && /^- /.test(lines[i])) {
      body.push(new Paragraph({ numbering: { reference: 'bullets', level: 0 }, children: runs(lines[i].slice(2)), spacing: { after: 60, line: 288 } })); i++;
    }
    i--; continue;
  }
  if (/^\d+\. /.test(l)) {
    const ref = 'num' + (++numCounter);
    numberingConfigs.push({ reference: ref, levels: [{ level: 0, format: LevelFormat.DECIMAL, text: '%1.', alignment: AlignmentType.LEFT, style: { paragraph: { indent: { left: 540, hanging: 360 } } } }] });
    while (i < lines.length && /^\d+\. /.test(lines[i])) {
      body.push(new Paragraph({ numbering: { reference: ref, level: 0 }, children: runs(lines[i].replace(/^\d+\. /, '')), spacing: { after: 60, line: 288 } })); i++;
    }
    i--; continue;
  }
  body.push(paragraph(l));
}

// ---------------------------------------------------------------- cover
const logoData = LOGO && fs.existsSync(LOGO) ? fs.readFileSync(LOGO) : null;
const cover = [
  ...(logoData ? [new Paragraph({ children: [new ImageRun({ type: 'png', data: logoData, transformation: { width: 230, height: 28 }, altText: { title: 'Implement', description: 'Implement Consulting Group', name: 'logo' } })], spacing: { after: 2400 } })] : [new Paragraph({ children: [], spacing: { after: 2400 } })]),
  new Paragraph({ children: [new TextRun({ text: 'Onboarding til Finance Core', font: 'Palatino Linotype', size: 72, color: C.text })], spacing: { after: 240 } }),
  new Paragraph({ children: [new TextRun({ text: 'Teknisk guide til opsætning, adgang og brug af API\u2019et', font: 'Arial', size: 28, color: C.primary })], spacing: { after: 1800 } }),
  new Paragraph({ children: [new TextRun({ text: 'Version 1.0 \u00B7 3. december 2026', font: 'Arial', size: 20, color: C.ash })], spacing: { after: 80 } }),
  new Paragraph({ children: [new TextRun({ text: 'For integrations- og \u00F8konomiansvarlige samt den operat\u00F8r, der s\u00E6tter tenanten op. Guiden beskriver det, der er bygget, og siger tydeligt, hvad der ikke er.', font: 'Arial', size: 20, color: C.ash })], spacing: { after: 0 } }),
  new Paragraph({ children: [new PageBreak()] }),
  new Paragraph({ children: [new TextRun({ text: 'Indhold', font: 'Arial', size: 32, bold: true, color: C.text })], spacing: { after: 200 } }),
  new TableOfContents('Indhold', { hyperlink: true, headingStyleRange: '1-2' }),
  new Paragraph({ children: [new PageBreak()] })
];

const heading = (size, before, after, color = C.text) => ({ run: { font: 'Arial', size, bold: true, color }, paragraph: { spacing: { before, after }, keepNext: true } });
const doc = new Document({
  creator: 'Implement Consulting Group', title: 'Onboarding til Finance Core', description: 'Teknisk onboarding-guide',
  styles: {
    default: { document: { run: { font: 'Arial', size: 21, color: C.text } } },
    paragraphStyles: [
      { id: 'Heading1', name: 'Heading 1', basedOn: 'Normal', next: 'Normal', quickFormat: true, outlineLevel: 0, ...heading(34, 360, 160, C.primary) },
      { id: 'Heading2', name: 'Heading 2', basedOn: 'Normal', next: 'Normal', quickFormat: true, outlineLevel: 1, ...heading(26, 280, 120) },
      { id: 'Heading3', name: 'Heading 3', basedOn: 'Normal', next: 'Normal', quickFormat: true, outlineLevel: 2, ...heading(22, 200, 80, C.ash) }
    ]
  },
  numbering: { config: [{ reference: 'bullets', levels: [{ level: 0, format: LevelFormat.BULLET, text: '\u2022', alignment: AlignmentType.LEFT, style: { paragraph: { indent: { left: 540, hanging: 280 } } } }] }, ...numberingConfigs] },
  sections: [{
    properties: { page: { size: { width: 11906, height: 16838 }, margin: { top: 1247, bottom: 1247, left: 1134, right: 1134 } }, titlePage: true },
    headers: {
      default: new Header({ children: [new Paragraph({ children: [new TextRun({ text: 'Finance Core \u00B7 Onboarding', size: 16, color: C.grey })], border: { bottom: { style: BorderStyle.SINGLE, size: 4, color: C.secondary, space: 4 } } })] }),
      first: new Header({ children: [new Paragraph({ children: [] })] })
    },
    footers: {
      default: new Footer({ children: [new Paragraph({ tabStops: [{ type: TabStopType.RIGHT, position: CONTENT_W }], children: [new TextRun({ text: 'Implement Consulting Group', size: 16, color: C.grey }), new TextRun({ text: '\tSide ', size: 16, color: C.grey }), new TextRun({ children: [PageNumber.CURRENT], size: 16, color: C.grey })] })] }),
      first: new Footer({ children: [new Paragraph({ children: [] })] })
    },
    children: [...cover, ...body]
  }]
});

Packer.toBuffer(doc).then((buf) => { fs.writeFileSync(OUT, buf); console.log('written', OUT, buf.length, 'bytes; lists', numCounter); });
