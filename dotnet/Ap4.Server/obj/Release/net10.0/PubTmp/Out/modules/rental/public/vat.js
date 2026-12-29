// VAT 7% on receipts, same rounding as the server (Vat.Split). mode: '' none | 'incl' | 'excl'. Works in whole satang.
export function splitVat(amount, mode) {
  const a = Math.round(amount * 100);
  const v = mode === 'incl' ? Math.floor((a * 14 + 107) / 214) : mode === 'excl' ? Math.floor((a * 14 + 100) / 200) : 0;
  return mode === 'excl' ? { base: a / 100, vat: v / 100, total: (a + v) / 100 } : { base: (a - v) / 100, vat: v / 100, total: a / 100 };
}
// a tax invoice is only issued once the money is received; before that the document is an invoice
export const isTaxInvoice = r => !!(r.vat_mode && r.payment?.paid);
export const docTitle = r => (!r.vat_mode ? 'ใบแจ้งหนี้/ใบเสร็จรับเงิน' : isTaxInvoice(r) ? 'ใบกำกับภาษี/ใบเสร็จรับเงิน' : 'ใบแจ้งหนี้');
