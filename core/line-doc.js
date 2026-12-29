// Generic LINE Flex "document" card (invoice / receipt / reminder) that any module can use with core.line.push.
// LINE rejects empty text components, so every optional piece is only added when it has content.
const clip = (s, n) => { s = String(s ?? ''); return s.length > n ? s.slice(0, n - 1) + '…' : s; };
const baht = n => Number(n || 0).toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 });

const row = ([label, value, color]) => ({
  type: 'box', layout: 'horizontal', spacing: 'md', contents: [
    { type: 'text', text: clip(label, 30) || '-', size: 'sm', color: '#888888', flex: 3, wrap: true },
    { type: 'text', text: clip(value, 80) || '-', size: 'sm', color: color || '#111111', flex: 5, wrap: true, align: 'end' },
  ],
});

/**
 * @param o.company   small header text
 * @param o.title     e.g. ใบแจ้งหนี้
 * @param o.color     accent colour
 * @param o.rows      [[label, value, color?], ...]
 * @param o.amountLabel / o.amount
 * @param o.account   optional { bank, no, name } shown as "pay to" box
 * @param o.footnote  optional small text
 * @param o.button    { label, url } (url must be https)
 * @param o.alt       notification text
 */
function docMessage(o) {
  const body = [
    ...(o.company ? [{ type: 'text', text: clip(o.company, 60), size: 'xs', color: '#888888', wrap: true }] : []),
    { type: 'text', text: clip(o.title, 40) || '-', size: 'xl', weight: 'bold', color: o.color },
    { type: 'separator', margin: 'md' },
    { type: 'box', layout: 'vertical', margin: 'md', spacing: 'sm', contents: o.rows.filter(Boolean).map(row) },
    { type: 'separator', margin: 'md' },
    { type: 'box', layout: 'horizontal', margin: 'md', contents: [
      { type: 'text', text: o.amountLabel || 'ยอดรวม', size: 'md', weight: 'bold', flex: 4 },
      { type: 'text', text: `${baht(o.amount)} บาท`, size: 'md', weight: 'bold', color: o.color, align: 'end', flex: 5 },
    ] },
  ];
  const acc = o.account;
  if (acc && (acc.bank || acc.no)) {
    body.push({ type: 'box', layout: 'vertical', margin: 'lg', backgroundColor: '#F4F6F9', paddingAll: '10px', cornerRadius: '6px', contents: [
      { type: 'text', text: 'ชำระโดยโอนเข้าบัญชี', size: 'xs', color: '#888888' },
      { type: 'text', text: [acc.bank, acc.no].filter(Boolean).join(' '), size: 'sm', weight: 'bold', wrap: true },
      ...(acc.name ? [{ type: 'text', text: `ชื่อบัญชี ${acc.name}`, size: 'xs', wrap: true }] : []),
    ] });
  }
  if (o.footnote) body.push({ type: 'text', text: clip(o.footnote, 200), size: 'xs', color: '#888888', margin: 'md', wrap: true });
  return {
    type: 'flex', altText: clip(o.alt || o.title, 400),
    contents: {
      type: 'bubble',
      body: { type: 'box', layout: 'vertical', contents: body },
      ...(o.button?.url ? { footer: { type: 'box', layout: 'vertical', contents: [
        { type: 'button', style: 'primary', color: o.color, action: { type: 'uri', label: clip(o.button.label, 40), uri: o.button.url } },
      ] } } : {}),
    },
  };
}

module.exports = { docMessage, baht };
