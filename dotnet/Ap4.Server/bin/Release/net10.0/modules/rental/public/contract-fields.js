// Fields of the long-term EV rental contract (สัญญาเช่ารถยนต์ไฟฟ้าระยะยาว), shared by the form and the print page.
const ADDR = p => [
  [p + 'addr_no', 'บ้านเลขที่', 1], [p + 'moo', 'หมู่', 1], [p + 'road', 'ถนน', 2],
  [p + 'subdistrict', 'ตำบล/แขวง', 2], [p + 'district', 'อำเภอ/เขต', 2], [p + 'province', 'จังหวัด', 2],
];

// [key, label, span(1-4), type?, extra?]   extra.kind: only for that contract type ('own' เช่าได้รถ / 'rent' เช่าปกติ)
export const KIND_OPTIONS = [['own', 'เช่าได้รถ — เช่าครบตามจำนวนวันแล้วได้รถ'], ['rent', 'เช่าปกติ — เช่าตามจำนวนวันแล้วคืนรถ']];
export const SECTIONS = [
  { title: 'ข้อมูลสัญญา', fields: [
    ['contract_kind', 'ประเภทสัญญา', 4, 'select', { options: KIND_OPTIONS }],
    ['contract_no', 'สัญญาเลขที่', 1], ['contract_date', 'วันที่ทำสัญญา', 1, 'date'], ['written_at', 'เขียนที่', 2, 'text', { lessor: 1 }],
  ] },
  { title: 'ผู้ให้เช่า', lessor: true, fields: [
    ['lessor_name', 'ชื่อนิติบุคคล / ผู้ให้เช่า', 2], ['lessor_reg_no', 'ทะเบียนนิติบุคคลเลขที่', 2],
    ...ADDR('lessor_').map(f => (f[0] === 'lessor_addr_no' ? ['lessor_addr_no', 'สำนักงาน/ที่อยู่เลขที่', 1] : f)),
    ['lessor_rep_name', 'ผู้มีอำนาจลงนาม (โดยมี)', 2], ['lessor_rep_id_card', 'เลขบัตรประชาชนผู้มีอำนาจ', 2],
  ] },
  { title: 'ผู้เช่า', fields: [
    ['tenant_name', 'ชื่อ-นามสกุล', 2, 'text', { list: 'customerList' }], ['tenant_id_card', 'เลขบัตรประชาชน', 1], ['tenant_birth_date', 'เกิดวันที่', 1, 'date'],
    ...ADDR('tenant_'), ['tenant_phone', 'เบอร์โทรศัพท์', 2],
  ] },
  { title: 'ผู้ค้ำประกัน (ถ้ามี)', fields: [
    ['guarantor_name', 'ชื่อ-นามสกุล', 2, 'text', { list: 'customerList' }], ['guarantor_id_card', 'เลขบัตรประชาชน', 2],
    ...ADDR('guarantor_'), ['guarantor_phone', 'เบอร์โทรศัพท์', 2], ['guarantor_limit', 'วงเงินค้ำประกัน (บาท)', 2, 'money'],
  ] },
  { title: 'ข้อ 1 รายละเอียดรถยนต์', fields: [
    ['energy', 'ประเภทพลังงาน', 2, 'select', { options: [['bev', 'รถยนต์ไฟฟ้าแบตเตอรี่ (BEV)'], ['phev', 'ปลั๊กอินไฮบริด (PHEV)'], ['hev', 'ไฮบริด (HEV)'], ['ice', 'เครื่องยนต์สันดาปภายใน']] }],
    ['brand', 'ยี่ห้อ', 1], ['model', 'รุ่น', 1], ['car_year', 'ปีที่ผลิต', 1], ['color', 'สี', 1], ['plate', 'เลขทะเบียน', 2],
    ['vin', 'เลขตัวถัง', 2], ['mileage', 'เลขไมล์ขณะส่งมอบ (กม.)', 1, 'money'], ['keys', 'กุญแจ (ดอก)', 1],
    ['battery_kwh', 'ความจุแบตเตอรี่ (kWh)', 1], ['range_km', 'ระยะวิ่งต่อชาร์จ (กม.)', 1], ['battery_pct', 'แบตเตอรี่ขณะส่งมอบ (%)', 1],
    ['usage_area', 'พื้นที่ใช้รถ', 3],
  ] },
  { title: 'ข้อ 3 ระยะเวลาและค่าเช่า', fields: [
    ['years', 'ระยะเวลาเช่า (ปี)', 1, 'number', { kind: 'own' }], ['start_date', 'วันเริ่มเช่า', 1, 'date'], ['days', 'รวม (วัน)', 1, 'money'], ['end_date', 'วันสิ้นสุด', 1, 'date'],
    ['rate', 'ค่าเช่าวันละ (บาท)', 1, 'money'], ['pay_every_days', 'ชำระล่วงหน้าทุก (วัน)', 1, 'text', { lessor: 1 }], ['pay_before_time', 'ไม่เกินเวลา (น.)', 1, 'text', { lessor: 1 }],
    ['own_total', 'ยอดค่าเช่ารวมจนได้รถ (บาท)', 2, 'money', { kind: 'own' }], ['deposit', 'เงินประกัน/มัดจำ (บาท)', 2, 'money', { kind: 'rent' }],
    ['own_note', 'รายละเอียด/เงื่อนไขการได้รถ', 4, 'text', { kind: 'own' }], ['rent_note', 'รายละเอียด/เงื่อนไขการเช่า', 4, 'text', { kind: 'rent' }],
    ['bank_account_name', 'ชื่อบัญชี', 2, 'text', { lessor: 1 }], ['bank_account_no', 'เลขที่บัญชี', 1, 'text', { lessor: 1 }], ['bank_name', 'ธนาคาร', 1, 'text', { lessor: 1 }],
  ] },
  { title: 'ข้อ 4–5 การปลดภาระและเงินดาวน์', kind: 'own', fields: [
    ['payoff_days', 'ปิดยอดหนี้ภายใน (วัน) ข้อ 4.1', 2, 'text', { lessor: 1 }], ['proof_every_months', 'แสดงหลักฐานทุก (เดือน) ข้อ 4.2', 2, 'text', { lessor: 1 }],
    ['down_payment', 'เงินดาวน์ (บาท) ข้อ 5.1', 2, 'money'],
  ] },
  { title: 'ข้อ 9 และ 15', kind: 'own', fields: [
    ['tires_times', 'เปลี่ยนยางไม่เกิน (ครั้ง)', 1, 'text', { lessor: 1 }], ['battery12v_times', 'แบต 12V ไม่เกิน (ครั้ง)', 1, 'text', { lessor: 1 }],
    ['insurance_times', 'ต่อประกันไม่เกิน (ครั้ง)', 1, 'text', { lessor: 1 }],
    ['late_penalty_per_day', 'ค่าเสียหายล่าช้า (บาท/วัน) ข้อ 15.3', 2, 'money', { lessor: 1 }], ['late_max_days', 'ล่าช้าเกิน (วัน) บอกเลิกได้', 2, 'text', { lessor: 1 }],
    ['transfer_cost_note', 'ค่าใช้จ่ายการโอน ข้อ 15.4', 4, 'text', { lessor: 1 }],
  ] },
  { title: 'ผู้ลงนาม', fields: [
    ['sign_tenant', 'ชื่อในช่องลงนามผู้เช่า', 2], ['sign_lessor', 'ชื่อในช่องลงนามผู้ให้เช่า', 2],
    ['sign_guarantor', 'ชื่อในช่องลงนามผู้ค้ำประกัน', 2], ['witness1', 'พยานคนที่ 1', 1], ['witness2', 'พยานคนที่ 2', 1],
  ] },
];

export const kindOf = d => (d?.contract_kind === 'rent' ? 'rent' : 'own');
export const DAYS_LABEL = { own: 'เช่าครบกี่วันจึงได้รถ', rent: 'จำนวนวันที่เช่า' };

export const ATTACHMENTS = [
  'สำเนาบัตรประจำตัวประชาชนผู้เช่า', 'สำเนาทะเบียนบ้านผู้เช่า', 'สำเนาใบอนุญาตขับขี่ผู้เช่า', 'สำเนาบัตรประจำตัวประชาชนผู้ค้ำประกัน',
  'สำเนาทะเบียนบ้านผู้ค้ำประกัน', 'สำเนาสัญญาเช่าซื้อ/สินเชื่อเดิมระหว่างผู้ให้เช่ากับผู้ให้สินเชื่อเดิม',
  'หนังสือ/statement แสดงยอดหนี้คงเหลือจากผู้ให้สินเชื่อเดิม (ล่าสุด)', 'รูปถ่ายรถยนต์ - ด้านหน้า', 'รูปถ่ายรถยนต์ - ด้านหลัง',
  'รูปถ่ายรถยนต์ - ด้านข้างซ้าย', 'รูปถ่ายรถยนต์ - ด้านข้างขวา', 'รูปถ่ายภายในรถยนต์ หน้าปัดเลขไมล์และระดับพลังงาน/แบตเตอรี่',
  'รูปถ่ายสายชาร์จและช่องชาร์จ (กรณีรถยนต์ไฟฟ้า)', 'หนังสือยินยอมติดตั้งอุปกรณ์ GPS (ภาคผนวก 2)',
  'หนังสือรับทราบภาระผูกพันทางการเงินของรถยนต์ (ภาคผนวก 3)', 'หนังสือค้ำประกัน (ภาคผนวก 4)',
];

export const LESSOR_KEYS = SECTIONS.flatMap(s => s.fields.filter(f => s.lessor || f[4]?.lessor).map(f => f[0]));

// ---------- helpers ----------
export const MONTH_FULL = ['มกราคม', 'กุมภาพันธ์', 'มีนาคม', 'เมษายน', 'พฤษภาคม', 'มิถุนายน', 'กรกฎาคม', 'สิงหาคม', 'กันยายน', 'ตุลาคม', 'พฤศจิกายน', 'ธันวาคม'];
export const MONTH_ABBR = ['ม.ค.', 'ก.พ.', 'มี.ค.', 'เม.ย.', 'พ.ค.', 'มิ.ย.', 'ก.ค.', 'ส.ค.', 'ก.ย.', 'ต.ค.', 'พ.ย.', 'ธ.ค.'];
const parseISO = s => { const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(s || ''); return m ? { y: +m[1], m: +m[2], d: +m[3] } : null; };
export const thaiDate = (s, full = false) => { const p = parseISO(s); return p ? `${p.d} ${(full ? MONTH_FULL : MONTH_ABBR)[p.m - 1]} ${p.y + 543}` : (s || ''); };
export const dateParts = s => { const p = parseISO(s); return p ? { d: String(p.d), m: MONTH_FULL[p.m - 1], y: String(p.y + 543) } : { d: '', m: '', y: '' }; };
export const addDays = (s, n) => { const p = parseISO(s); if (!p || !Number(n)) return ''; return new Date(Date.UTC(p.y, p.m - 1, p.d + Number(n))).toISOString().slice(0, 10); };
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
