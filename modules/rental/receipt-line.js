// LINE Flex Message for a receipt / invoice / overdue reminder.
// https://developers.line.biz/en/docs/messaging-api/flex-message-elements/
const ABBR = ['ม.ค.', 'ก.พ.', 'มี.ค.', 'เม.ย.', 'พ.ค.', 'มิ.ย.', 'ก.ค.', 'ส.ค.', 'ก.ย.', 'ต.ค.', 'พ.ย.', 'ธ.ค.'];
const thai = s => { const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(s || ''); return m ? `${Number(m[3])} ${ABBR[Number(m[2]) - 1]} ${Number(m[1]) + 543}` : ''; };
const baht = n => Number(n || 0).toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
const clip = (s, n) => { s = String(s || ''); return s.length > n ? s.slice(0, n - 1) + '…' : s; };
const daysLate = due => { if (!due) return 0; const t = new Date(); const d = Math.round((Date.UTC(t.getFullYear(), t.getMonth(), t.getDate()) - Date.parse(due)) / 864e5); return Math.max(d, 0); };

const row = (label, value, opts = {}) => ({
  type: 'box', layout: 'horizontal', spacing: 'md', contents: [
    { type: 'text', text: label, size: 'sm', color: '#888888', flex: 3, wrap: true },
    { type: 'text', text: value || '-', size: 'sm', color: opts.color || '#111111', weight: opts.bold ? 'bold' : 'regular', flex: 5, wrap: true, align: 'end' },
  ],
});

/**
 * kind 'receipt': the document itself (title follows the paid flag: ใบเสร็จรับเงิน / ใบแจ้งหนี้)
 * kind 'reminder': overdue payment notice
 */
function lineMessage(rec, st, kind, url) {
  const paid = !!rec.payment?.paid;
  const reminder = kind === 'reminder';
  const late = daysLate(rec.due_date);
  const title = reminder ? 'แจ้งเตือนค้างชำระ' : paid ? 'ใบเสร็จรับเงิน' : 'ใบแจ้งหนี้';
  const color = reminder ? '#D93025' : paid ? '#1E8E3E' : '#1A73E8';
  const firstItem = rec.items?.[0]?.description || '';
  const [itemName, itemPeriod] = String(firstItem).split('\n');

  const body = [
    // LINE rejects empty text components, so optional lines are added only when they have content
    ...(st.company_name ? [{ type: 'text', text: clip(st.company_name, 60), size: 'xs', color: '#888888', wrap: true }] : []),
    { type: 'text', text: title, size: 'xl', weight: 'bold', color },
    { type: 'separator', margin: 'md' },
    { type: 'box', layout: 'vertical', margin: 'md', spacing: 'sm', contents: [
      row('เลขที่', rec.doc_no),
      row('ลูกค้า', clip(rec.customer_name, 40)),
      row('รายการ', clip([itemName, itemPeriod].filter(Boolean).join(' '), 60)),
      paid && !reminder ? row('ชำระเมื่อ', thai(rec.payment.date)) : row('ครบกำหนด', thai(rec.due_date), { color: late ? '#D93025' : undefined }),
      ...(reminder && late ? [row('เกินกำหนด', `${late} วัน`, { color: '#D93025', bold: true })] : []),
    ] },
    { type: 'separator', margin: 'md' },
    { type: 'box', layout: 'horizontal', margin: 'md', contents: [
      { type: 'text', text: paid && !reminder ? 'ยอดชำระ' : 'ยอดที่ต้องชำระ', size: 'md', weight: 'bold', flex: 4 },
      { type: 'text', text: `${baht(rec.total)} บาท`, size: 'md', weight: 'bold', color, align: 'end', flex: 5 },
    ] },
  ];
  if (!paid && (st.pay_account_no || st.pay_bank)) {
    body.push({ type: 'box', layout: 'vertical', margin: 'lg', backgroundColor: '#F4F6F9', paddingAll: '10px', cornerRadius: '6px', contents: [
      { type: 'text', text: 'ชำระโดยโอนเข้าบัญชี', size: 'xs', color: '#888888' },
      { type: 'text', text: [st.pay_bank, st.pay_account_no].filter(Boolean).join(' ') || '-', size: 'sm', weight: 'bold', wrap: true },
      ...(st.pay_account_name ? [{ type: 'text', text: `ชื่อบัญชี ${st.pay_account_name}`, size: 'xs', wrap: true }] : []),
    ] });
  }
  if (reminder) body.push({ type: 'text', text: 'หากชำระแล้ว ขออภัยและขอบคุณค่ะ', size: 'xs', color: '#888888', margin: 'md', wrap: true });

  const alt = reminder
    ? `แจ้งเตือนค้างชำระ ${rec.doc_no} ยอด ${baht(rec.total)} บาท (ครบกำหนด ${thai(rec.due_date)})`
    : `${title} ${rec.doc_no} ยอด ${baht(rec.total)} บาท`;
  return {
    type: 'flex', altText: clip(alt, 400),
    contents: {
      type: 'bubble',
      body: { type: 'box', layout: 'vertical', contents: body },
      footer: { type: 'box', layout: 'vertical', contents: [
        { type: 'button', style: 'primary', color, action: { type: 'uri', label: reminder ? 'ดูใบแจ้งหนี้' : `เปิดดู${title} (PDF)`.slice(0, 40), uri: url } },
      ] },
    },
  };
}

module.exports = { lineMessage };
