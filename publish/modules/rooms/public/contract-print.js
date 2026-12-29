import { api, esc } from '/shell.js';
import { thaiDate, dateParts, bahtText, money } from '/thai.js';
import { periodEnd, unitOf } from './contract-common.js';

const q = new URLSearchParams(location.search);
const id = Number(q.get('id'));
document.getElementById('editLink').href = `contract.html?id=${id}`;
const c = await api(`/api/m/rooms/contracts/${id}`);
const room = c.room_id ? await api(`/api/m/rooms/rooms/${c.room_id}`).catch(() => null) : null;
const d = c.data;
document.title = `สัญญาเช่าห้อง ${d.contract_no || ''} ${d.tenant_name || ''}`.trim();

const F = (v, w = 90) => (v != null && String(v).trim() !== '' ? `<span class="f" style="min-width:${w}px">${esc(v)}</span>` : `<span class="b" style="min-width:${w}px"></span>`);
const f = (k, w) => F(d[k], w);
const m = (v, w = 90) => F(v ? money(v) : '', w);
const words = v => (v ? `(${bahtText(v)})` : '');
const daily = d.rent_type === 'รายวัน';
const unit = unitOf(d.rent_type);
const end = periodEnd(d.start_date, d.term, d.rent_type);
const cd = dateParts(d.contract_date);
const roomName = [c.building_name, room ? `ห้อง ${room.name}` : c.room_name].filter(Boolean).join(' ');
const utilities = d.utilities || (room ? [
  room.eff_water_rate != null ? `ค่าน้ำประปาหน่วยละ ${money(room.eff_water_rate)} บาท` : '',
  room.eff_elec_rate != null ? `ค่าไฟฟ้าหน่วยละ ${money(room.eff_elec_rate)} บาท` : '',
  ...(room.extras || []).map(x => `${x.label} ${money(x.amount)} บาท/เดือน`),
].filter(Boolean).join(' ') : '');
const rules = String(d.rules || '').split(/\r?\n/).map(s => s.trim()).filter(Boolean);
let n = 0;
const clause = html => `<p class="c">ข้อ ${++n}. ${html}</p>`;
const renewals = (d.renewals || []).filter(r => Number(r.term) > 0);

document.getElementById('doc').innerHTML = `
<h1>สัญญาเช่าห้องพัก</h1>
<p class="r">สัญญาเลขที่ ${f('contract_no', 120)}</p>
<p class="r">เขียนที่ ${f('written_at', 220)}</p>
<p class="r">วันที่ ${F(cd.d, 30)} เดือน ${F(cd.m, 110)} พ.ศ. ${F(cd.y, 50)}</p>
<p class="c">สัญญาฉบับนี้ทำขึ้นระหว่าง ${f('lessor_name', 240)} เลขประจำตัว ${f('lessor_id_card', 150)} ที่อยู่ ${f('lessor_address', 300)}
  โทรศัพท์ ${f('lessor_phone', 120)} ซึ่งต่อไปในสัญญานี้เรียกว่า "ผู้ให้เช่า" ฝ่ายหนึ่ง กับ
  ${f('tenant_name', 220)} เลขประจำตัวประชาชน ${f('tenant_id_card', 150)} ที่อยู่ตามบัตร ${f('tenant_address', 300)}
  โทรศัพท์ ${f('tenant_phone', 120)} ซึ่งต่อไปในสัญญานี้เรียกว่า "ผู้เช่า" อีกฝ่ายหนึ่ง ทั้งสองฝ่ายตกลงทำสัญญากันดังต่อไปนี้</p>
${clause(`ผู้ให้เช่าตกลงให้เช่าและผู้เช่าตกลงเช่า ${F(roomName, 200)} เพื่อใช้เป็นที่พักอาศัย มีผู้พักอาศัยไม่เกิน ${f('occupants', 40)} คน`)}
${clause(`กำหนดระยะเวลาเช่า ${f('term', 40)} ${unit} เริ่มตั้งแต่วันที่ ${F(thaiDate(d.start_date, true), 130)} ถึงวันที่ ${F(thaiDate(end, true), 130)}`)}
${clause(`ผู้เช่าตกลงชำระค่าเช่า${daily ? 'วัน' : 'เดือน'}ละ ${m(d.rent)} บาท ${words(d.rent)}${daily ? '' : ` โดยชำระภายในวันที่ ${f('pay_day', 30)} ของทุกเดือน`}
  หากชำระล่าช้า ผู้เช่ายินยอมชำระค่าปรับวันละ ${m(d.late_fee, 60)} บาท`)}
${clause(`ผู้เช่าตกลงชำระค่าน้ำประปา ค่าไฟฟ้า และค่าใช้จ่ายอื่นตามที่ใช้จริง ดังนี้ ${F(utilities, 300)} โดยชำระพร้อมค่าเช่า`)}
${clause(`ในวันทำสัญญา ผู้เช่าได้วางเงินประกันการเช่าจำนวน ${m(d.deposit)} บาท ${words(d.deposit)} และชำระค่าเช่าล่วงหน้า ${m(d.advance)} บาท
  เงินประกันนี้ผู้ให้เช่าจะคืนให้เมื่อสัญญาสิ้นสุดและผู้เช่าส่งมอบห้องคืนในสภาพเรียบร้อย หลังหักค่าเช่า ค่าใช้จ่ายที่ค้างชำระ และค่าซ่อมแซมความเสียหายที่เกิดจากผู้เช่า (ถ้ามี)`)}
${clause('ผู้เช่าต้องดูแลรักษาห้องและทรัพย์สินภายในห้องเสมือนวิญญูชนพึงรักษาทรัพย์สินของตนเอง ไม่ดัดแปลงต่อเติมห้อง ไม่นำห้องไปให้ผู้อื่นเช่าช่วง และไม่ใช้ห้องประกอบกิจการหรือกระทำการใดที่ผิดกฎหมายหรือก่อความเดือดร้อนรำคาญแก่ผู้อื่น')}
${rules.length ? clause(`ผู้เช่าตกลงปฏิบัติตามข้อตกลงเพิ่มเติมดังนี้<br>${rules.map((r, i) => `&nbsp;&nbsp;(${i + 1}) ${esc(r)}`).join('<br>')}`) : ''}
${clause(`หากผู้เช่าประสงค์จะเลิกเช่าก่อนครบกำหนด ต้องแจ้งให้ผู้ให้เช่าทราบล่วงหน้าไม่น้อยกว่า ${f('notice_days', 40)} วัน`)}
${clause('หากผู้เช่าผิดนัดชำระค่าเช่าหรือผิดสัญญาข้อหนึ่งข้อใด ผู้ให้เช่ามีสิทธิบอกเลิกสัญญาได้ทันที และเรียกให้ผู้เช่าชำระเงินที่ค้างชำระพร้อมค่าเสียหายที่เกิดขึ้นจริง')}
${clause('เมื่อครบกำหนดสัญญา หากทั้งสองฝ่ายตกลงต่อสัญญา ให้บันทึกระยะเวลาและค่าเช่าที่ต่อไว้ท้ายสัญญานี้ โดยเงื่อนไขอื่นเป็นไปตามสัญญานี้ทุกประการ')}
${renewals.length ? `<p class="c"><b>บันทึกการต่อสัญญา</b></p>${renewals.map((r, i) => `<p class="c">ครั้งที่ ${i + 1}: ${F(r.term, 30)} ${unit} ${r.start_date ? `เริ่มวันที่ ${F(thaiDate(r.start_date, true), 120)} ` : '(ต่อจากช่วงก่อนหน้า) '}ค่าเช่า${daily ? 'วัน' : 'เดือน'}ละ ${m(r.rent || d.rent, 70)} บาท ${r.note ? esc(r.note) : ''} &nbsp; ลงชื่อผู้ให้เช่า <span class="b" style="min-width:110px"></span> ผู้เช่า <span class="b" style="min-width:110px"></span></p>`).join('')}` : ''}
<p class="c">สัญญานี้ทำขึ้นเป็นสองฉบับมีข้อความตรงกัน คู่สัญญาได้อ่านและเข้าใจข้อความโดยตลอดแล้ว จึงลงลายมือชื่อไว้เป็นสำคัญต่อหน้าพยาน และต่างยึดถือไว้ฝ่ายละหนึ่งฉบับ</p>
<div class="sigs">
  <div class="sig">ลงชื่อ <span class="line"></span> ผู้ให้เช่า<br>(${F(d.lessor_name, 180)})</div>
  <div class="sig">ลงชื่อ <span class="line"></span> ผู้เช่า<br>(${F(d.tenant_name, 180)})</div>
  <div class="sig">ลงชื่อ <span class="line"></span> พยาน<br>(${F(d.witness1, 180)})</div>
  <div class="sig">ลงชื่อ <span class="line"></span> พยาน<br>(${F(d.witness2, 180)})</div>
</div>`;
if (q.get('print') === '1') setTimeout(() => print(), 400);
