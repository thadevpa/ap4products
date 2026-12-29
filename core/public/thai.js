// Thai formatting helpers shared by all modules: dates (B.E.), money, amount in Thai words.
// ---------- helpers ----------
export const MONTH_FULL = ['มกราคม', 'กุมภาพันธ์', 'มีนาคม', 'เมษายน', 'พฤษภาคม', 'มิถุนายน', 'กรกฎาคม', 'สิงหาคม', 'กันยายน', 'ตุลาคม', 'พฤศจิกายน', 'ธันวาคม'];
export const MONTH_ABBR = ['ม.ค.', 'ก.พ.', 'มี.ค.', 'เม.ย.', 'พ.ค.', 'มิ.ย.', 'ก.ค.', 'ส.ค.', 'ก.ย.', 'ต.ค.', 'พ.ย.', 'ธ.ค.'];
const parseISO = s => { const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(s || ''); return m ? { y: +m[1], m: +m[2], d: +m[3] } : null; };
export const thaiDate = (s, full = false) => { const p = parseISO(s); return p ? `${p.d} ${(full ? MONTH_FULL : MONTH_ABBR)[p.m - 1]} ${p.y + 543}` : (s || ''); };
export const dateParts = s => { const p = parseISO(s); return p ? { d: String(p.d), m: MONTH_FULL[p.m - 1], y: String(p.y + 543) } : { d: '', m: '', y: '' }; };
export const addYears = (s, n) => { const p = parseISO(s); if (!p || !n) return ''; const d = new Date(Date.UTC(p.y + Number(n), p.m - 1, p.d)); return d.toISOString().slice(0, 10); };
export const daysBetween = (a, b) => { const x = parseISO(a), y = parseISO(b); if (!x || !y) return ''; return Math.round((Date.UTC(y.y, y.m - 1, y.d) - Date.UTC(x.y, x.m - 1, x.d)) / 864e5); };
export const num = v => Number(String(v ?? '').replace(/,/g, ''));
export const money = v => { if (v === '' || v == null || isNaN(num(v))) return v ?? ''; return num(v).toLocaleString('en-US', { maximumFractionDigits: 2 }); };

// 850 -> "แปดร้อยห้าสิบบาทถ้วน"
export function bahtText(value) {
  const n = num(value);
  if (!value && value !== 0 || isNaN(n)) return '';
  const DIG = ['ศูนย์', 'หนึ่ง', 'สอง', 'สาม', 'สี่', 'ห้า', 'หก', 'เจ็ด', 'แปด', 'เก้า'];
  const POS = ['', 'สิบ', 'ร้อย', 'พัน', 'หมื่น', 'แสน'];
  const read = (s, higher = false) => {
    s = s.replace(/^0+/, '');
    if (!s) return '';
    if (s.length > 6) return read(s.slice(0, -6)) + 'ล้าน' + read(s.slice(-6), true);
    let out = '';
    const len = s.length;
    for (let i = 0; i < len; i++) {
      const d = +s[i], pos = len - 1 - i;
      if (!d) continue;
      if (pos === 1 && d === 1) out += 'สิบ';
      else if (pos === 1 && d === 2) out += 'ยี่สิบ';
      else if (pos === 0 && d === 1 && (len > 1 || higher)) out += 'เอ็ด';
      else out += DIG[d] + POS[pos];
    }
    return out;
  };
  const [i, f] = Math.abs(n).toFixed(2).split('.');
  const baht = read(i) || (f === '00' ? 'ศูนย์' : '');
  return (n < 0 ? 'ลบ' : '') + (baht ? baht + 'บาท' : '') + (f === '00' ? 'ถ้วน' : read(f) + 'สตางค์');
}
export const pad2 = n => String(n).padStart(2, '0');
export const isoDate = d => `${d.getFullYear()}-${pad2(d.getMonth() + 1)}-${pad2(d.getDate())}`;
export const todayISO = () => isoDate(new Date());
export const dmy = s => { const p = parseISO(s); return p ? `${pad2(p.d)}/${pad2(p.m)}/${p.y}` : ''; };
export const money2 = n => Number(n || 0).toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
