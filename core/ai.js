// AI (Claude vision) shared by all modules: read a utility meter from a photo.
// Credentials: an API key saved by an admin (ตั้งค่าระบบ › AI อ่านมิเตอร์), otherwise whatever the
// Anthropic SDK finds on the server (ANTHROPIC_API_KEY, or an `ant auth login` profile).
const express = require('express');
const Anthropic = require('@anthropic-ai/sdk');
const { z } = require('zod');
const { zodOutputFormat } = require('@anthropic-ai/sdk/helpers/zod');

const MODEL = 'claude-opus-5-5';
const MEDIA = ['image/jpeg', 'image/png', 'image/webp', 'image/gif'];

const MeterReading = z.object({
  readable: z.boolean(),           // false = not a meter / too blurry to read
  value: z.number().nullable(),    // the reading in whole units (no decimals from red/after-point digits)
  digits: z.string(),              // the register exactly as shown, e.g. "01270" or "0127.5"
  meter_type: z.enum(['water', 'electric', 'unknown']),
  serial: z.string(),              // meter number printed on the meter, if visible
  confidence: z.enum(['high', 'medium', 'low']),
  note: z.string(),                // short Thai note when something is uncertain
});

const PROMPT = (kind, prev) => `นี่คือรูปถ่ายมิเตอร์${kind === 'water' ? 'น้ำ' : kind === 'elec' ? 'ไฟฟ้า' : ''}ของห้องเช่า อ่านเลขบนหน้าปัดมิเตอร์

วิธีอ่าน:
- อ่านเฉพาะตัวเลขของหน่วยที่ใช้สะสม (มิเตอร์ไฟ: kWh, มิเตอร์น้ำ: ลูกบาศก์เมตร m³)
- ไม่นับตัวเลขหลังจุดทศนิยม หรือหลักสีแดง/กรอบสีแดง หรือเข็มหน้าปัดเล็ก ให้ value เป็นจำนวนเต็มของหน่วยเท่านั้น
- ถ้าลูกล้อตัวเลขกำลังหมุนอยู่ระหว่างสองค่า ให้ใช้ค่าที่น้อยกว่า
- digits: เขียนตัวเลขทุกหลักตามที่เห็นบนหน้าปัด (รวม 0 นำหน้า และหลักสีแดง ถ้ามี คั่นด้วยจุด)
- serial: เลขประจำมิเตอร์ที่พิมพ์ไว้ (ถ้าเห็น) ไม่เห็นให้เป็น ""
- ถ้ารูปไม่ใช่มิเตอร์ หรือเบลอจนอ่านไม่ได้ ให้ readable=false, value=null และบอกเหตุผลใน note
${prev != null ? `- เลขครั้งก่อนของมิเตอร์นี้คือ ${prev} ใช้ช่วยตัดสินเมื่อไม่แน่ใจเท่านั้น ห้ามเดา ถ้าเลขที่อ่านได้น้อยกว่านี้ให้บอกใน note` : ''}
- note: ภาษาไทยสั้นๆ เฉพาะเมื่อมีจุดที่ไม่แน่ใจ ไม่มีให้เป็น ""`;

function createAi(db, { requireAdmin }) {
  const get = () => {
    const r = db.prepare("SELECT value FROM settings WHERE key = 'ai'").get();
    return r ? JSON.parse(r.value) : {};
  };
  const put = v => db.prepare("INSERT INTO settings (key, value) VALUES ('ai', ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value").run(JSON.stringify(v));
  const client = () => {
    const key = get().api_key;
    return key ? new Anthropic({ apiKey: key }) : new Anthropic();
  };
  const explain = e => {
    if (e instanceof Anthropic.AuthenticationError) return 'API key ไม่ถูกต้อง (ตั้งค่าระบบ › AI อ่านมิเตอร์)';
    if (e instanceof Anthropic.PermissionDeniedError) return 'API key นี้ไม่มีสิทธิ์ใช้งานโมเดล';
    if (e instanceof Anthropic.RateLimitError) return 'เรียกใช้ถี่เกินไป ลองใหม่อีกครั้ง';
    if (e instanceof Anthropic.BadRequestError) return 'รูปไม่ถูกต้องหรือใหญ่เกินไป';
    if (e instanceof Anthropic.APIConnectionError) return 'เชื่อมต่อบริการ AI ไม่ได้ (ตรวจอินเทอร์เน็ต)';
    if (e instanceof Anthropic.APIError) return `บริการ AI ขัดข้อง (${e.status})`;
    if (/api key|apiKey|credentials|auth/i.test(e.message)) return 'ยังไม่ได้ตั้งค่า API key (ตั้งค่าระบบ › AI อ่านมิเตอร์)';
    return e.message;
  };

  /**
   * @param image data URL ("data:image/jpeg;base64,...")
   * @param kind 'water' | 'elec'
   * @param prev previous reading (helps only when unsure)
   */
  async function readMeter(image, { kind = '', prev = null } = {}) {
    const m = /^data:(image\/[a-z]+);base64,([A-Za-z0-9+/=]+)$/.exec(String(image || ''));
    if (!m || !MEDIA.includes(m[1])) throw new Error('ไฟล์รูปไม่ถูกต้อง');
    if (m[2].length > 7_000_000) throw new Error('รูปใหญ่เกินไป');
    let res;
    try {
      res = await client().messages.parse({
        model: MODEL,
        max_tokens: 16000,
        output_config: { effort: 'medium', format: zodOutputFormat(MeterReading) },
        messages: [{ role: 'user', content: [
          { type: 'image', source: { type: 'base64', media_type: m[1], data: m[2] } },
          { type: 'text', text: PROMPT(kind, prev) },
        ] }],
      });
    } catch (e) { throw new Error(explain(e)); }
    if (res.stop_reason === 'refusal' || !res.parsed_output) throw new Error('AI อ่านรูปนี้ไม่ได้ กรุณากรอกเอง');
    const out = res.parsed_output;
    if (out.value != null) out.value = Math.max(0, Math.floor(out.value));
    return out;
  }

  const r = express.Router();
  const wrap = fn => async (req, res) => { try { res.json((await fn(req)) ?? { ok: true }); } catch (e) { res.status(400).json({ error: e.message }); } };
  const status = () => ({ has_key: !!get().api_key, env_key: !!process.env.ANTHROPIC_API_KEY, model: MODEL });
  r.get('/status', wrap(status));
  r.put('/settings', requireAdmin, wrap(req => {
    const s = get();
    const key = String(req.body?.api_key ?? '').trim();
    if (req.body?.clear) delete s.api_key;
    else if (key) {
      if (!/^sk-ant-[A-Za-z0-9_-]{20,}$/.test(key)) throw new Error('รูปแบบ API key ไม่ถูกต้อง (ขึ้นต้นด้วย sk-ant-)');
      s.api_key = key;
    }
    put(s);
    return status();
  }));
  r.post('/test', requireAdmin, wrap(async () => {
    try { await client().models.retrieve(MODEL); } catch (e) { throw new Error(explain(e)); }
    return { ok: true, model: MODEL };
  }));

  return { api: { readMeter, isConfigured: () => !!(get().api_key || process.env.ANTHROPIC_API_KEY) }, router: r };
}

module.exports = { createAi };
