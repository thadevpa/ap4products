// Small spreadsheet-style grid: click/drag/shift selection, arrow-key navigation, type to edit,
// Enter/Tab commit, Delete clears, Ctrl+C / Ctrl+V (TSV, works with Excel/Google Sheets),
// Ctrl+Enter fills the selection, Ctrl+D fills down, Ctrl+R fills right.
//
// column: { key, title, type: 'text'|'number'|'day'|'select'|'bool'|'readonly', width, sticky,
//           display(row) -> html-safe text, raw(row) -> edit string, copy(row) -> clipboard text,
//           options() -> [{value,label}] (select), list: datalist id (text), cls(row) -> extra class,
//           headHtml, editable(row) -> bool }
import { esc } from '/shell.js';
import { stickyHead } from './sticky-head.js';

const EDITABLE = new Set(['text', 'number', 'day', 'select', 'bool']);

// cell background colours: row.colors is {"<column key>": "#rrggbb"} (the server sends it as a JSON string)
export const CELL_COLORS = [
  ['แดง', '#ff5a5a'], ['เขียว', '#4cd964'], ['เหลือง', '#ffeb3b'], ['ส้ม', '#ffa53a'], ['ฟ้า', '#5ad2f4'],
];
export function colorsOf(row) {
  if (typeof row.colors === 'string') { try { row.colors = JSON.parse(row.colors) || {}; } catch { row.colors = {}; } }
  if (!row.colors || typeof row.colors !== 'object') row.colors = {};
  return row.colors;
}

export class Grid {
  constructor(host, { columns, onChange, onAction, onColor, menuItems, footer = [], rowClass, emptyText = '' }) {
    Object.assign(this, { host, columns, onChange, onAction, onColor, menuItems, footer, rowClass, emptyText }); // menuItems(row, col): extra right-click entries [{ label, run }]
    this.rows = [];
    this.sel = null; // {r0,c0,r1,c1}: anchor (r0,c0) is the active cell
    this.editor = null;
    this.wrap = document.createElement('div');
    this.wrap.className = 'sheet-wrap';
    this.wrap.tabIndex = 0;
    host.append(this.wrap);
    this.refreshHead = stickyHead(this.wrap);
    this.bind();
  }

  setRows(rows) { this.rows = rows; this.render(); }

  // ---------- rendering ----------
  render() {
    this.cancelEdit();
    let left = 0;
    const stickyLeft = this.columns.map(c => { const l = c.sticky ? left : null; if (c.sticky) left += c.width || 80; return l; });
    const st = (c, i) => `width:${c.width || 80}px;min-width:${c.width || 80}px;max-width:${c.width || 80}px;` + (stickyLeft[i] != null ? `left:${stickyLeft[i]}px;` : '');
    const stCls = (c, i) => (c.sticky ? ' sticky' : '') + (c.sticky && !this.columns[i + 1]?.sticky ? ' sticky-last' : '');

    const head = `<tr>${this.columns.map((c, i) => `<th class="${c.headCls || ''}${stCls(c, i)}" style="${st(c, i)}">${c.headHtml ?? esc(c.title)}</th>`).join('')}</tr>`;
    const body = this.rows.length
      ? this.rows.map((row, r) => `<tr class="${this.rowClass?.(row) || ''}">${this.columns.map((c, ci) => {
          const cls = [c.type, c.cls?.(row) || '', stCls(c, ci), c.align || ''].join(' ');
          const bg = colorsOf(row)[c.key];
          return `<td data-r="${r}" data-c="${ci}" class="${cls}${bg ? ' colored' : ''}" style="${st(c, ci)}${bg ? `--bg:${bg};background:${bg};` : ''}">${this.cellHtml(c, row, r)}</td>`;
        }).join('')}</tr>`).join('')
      : `<tr><td class="empty" colspan="${this.columns.length}">${esc(this.emptyText)}</td></tr>`;
    const foot = this.footer.map(f => `<tr class="${f.cls || ''}">${this.columns.map((c, ci) =>
      `<td class="${c.type}${stCls(c, ci)} ${c.align || ''}" style="${st(c, ci)}">${f.cell(c, ci) ?? ''}</td>`).join('')}</tr>`).join('');
    this.wrap.innerHTML = `<table class="sheet"><thead>${head}</thead><tbody>${body}</tbody><tfoot>${foot}</tfoot></table>`;
    this.refreshHead();
    this.paintSelection();
  }

  cellHtml(c, row, r) {
    if (c.type === 'action') return c.display(row, r);
    if (c.type === 'bool') return c.raw(row) ? '✓' : '';
    return c.display ? c.display(row, r) : esc(c.raw?.(row) ?? '');
  }

  td(r, c) { return this.wrap.querySelector(`td[data-r="${r}"][data-c="${c}"]`); }

  paintSelection() {
    this.wrap.querySelectorAll('td.sel, td.active').forEach(td => td.classList.remove('sel', 'active'));
    if (!this.sel || !this.rows.length) return;
    const { rA, rB, cA, cB } = this.range();
    for (let r = rA; r <= rB; r++) for (let c = cA; c <= cB; c++) this.td(r, c)?.classList.add('sel');
    const a = this.td(this.sel.r0, this.sel.c0);
    a?.classList.add('active');
  }

  range() {
    const s = this.sel;
    return { rA: Math.min(s.r0, s.r1), rB: Math.max(s.r0, s.r1), cA: Math.min(s.c0, s.c1), cB: Math.max(s.c0, s.c1) };
  }

  clamp(r, c) {
    return [Math.max(0, Math.min(this.rows.length - 1, r)), Math.max(0, Math.min(this.columns.length - 1, c))];
  }

  select(r, c, extend = false) {
    [r, c] = this.clamp(r, c);
    if (extend && this.sel) { this.sel.r1 = r; this.sel.c1 = c; }
    else this.sel = { r0: r, c0: c, r1: r, c1: c };
    this.paintSelection();
    const td = extend ? this.td(r, c) : this.td(this.sel.r0, this.sel.c0);
    td?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  }

  move(dr, dc, extend) {
    if (!this.sel) return this.select(0, 0);
    const r = (extend ? this.sel.r1 : this.sel.r0) + dr, c = (extend ? this.sel.c1 : this.sel.c0) + dc;
    this.select(r, c, extend);
  }

  isEditable(r, c) {
    const col = this.columns[c];
    return col && EDITABLE.has(col.type) && (col.editable ? col.editable(this.rows[r]) : true);
  }

  // ---------- editing ----------
  startEdit(initial, mode = 'edit') {
    if (!this.sel) return;
    const { r0: r, c0: c } = this.sel;
    if (!this.isEditable(r, c)) return;
    const col = this.columns[c], row = this.rows[r];
    if (col.type === 'bool') return this.commit([{ r, c, value: col.raw(row) ? '' : '1' }]);
    const td = this.td(r, c);
    let el;
    if (col.type === 'select') {
      el = document.createElement('select');
      el.innerHTML = col.options(row).map(o => `<option value="${esc(o.value)}">${esc(o.label)}</option>`).join('');
      el.value = String(col.raw(row) ?? '');
      el.onchange = () => this.finishEdit(0, 0);
    } else {
      el = document.createElement('input');
      if (col.list) el.setAttribute('list', col.list);
      el.value = initial ?? String(col.raw(row) ?? '');
      el.autocomplete = 'off';
    }
    el.className = 'cell-editor';
    td.append(el);
    this.editor = { el, r, c, mode, original: String(col.raw(row) ?? '') };
    el.focus();
    if (el.select && initial == null) el.select();
    if (col.type === 'select' && el.showPicker) try { el.showPicker(); } catch {}
    el.addEventListener('blur', () => { if (this.editor?.el === el) this.finishEdit(0, 0, true); });
  }

  cancelEdit() {
    if (!this.editor) return;
    const { el } = this.editor;
    this.editor = null;
    el.remove();
    this.wrap.focus({ preventScroll: true });
  }

  // commit current editor and move (dr, dc)
  finishEdit(dr, dc, fromBlur = false, fillSelection = false) {
    if (!this.editor) return;
    const { el, r, c, original } = this.editor;
    const value = el.value;
    this.editor = null;
    el.remove();
    if (!fromBlur) this.wrap.focus({ preventScroll: true });
    const changes = [];
    if (fillSelection) {
      const { rA, rB, cA, cB } = this.range();
      for (let rr = rA; rr <= rB; rr++) for (let cc = cA; cc <= cB; cc++) if (this.isEditable(rr, cc)) changes.push({ r: rr, c: cc, value });
    } else if (value !== original) changes.push({ r, c, value });
    if (changes.length) this.commit(changes);
    if (!fromBlur && (dr || dc)) this.move(dr, dc, false);
  }

  commit(changes) {
    const list = changes.filter(ch => this.isEditable(ch.r, ch.c))
      .map(ch => ({ row: this.rows[ch.r], col: this.columns[ch.c], value: ch.value, r: ch.r, c: ch.c }));
    if (list.length) this.onChange?.(list);
  }

  // ---------- clipboard ----------
  copyText() {
    const { rA, rB, cA, cB } = this.range();
    const lines = [];
    for (let r = rA; r <= rB; r++) {
      const cells = [];
      for (let c = cA; c <= cB; c++) {
        const col = this.columns[c], row = this.rows[r];
        cells.push(String(col.copy ? col.copy(row) : col.raw ? col.raw(row) ?? '' : '').replace(/[\t\n]/g, ' '));
      }
      lines.push(cells.join('\t'));
    }
    return lines.join('\n');
  }

  paste(text) {
    if (!this.sel) return;
    const matrix = text.replace(/\r/g, '').replace(/\n$/, '').split('\n').map(l => l.split('\t'));
    const { rA, rB, cA, cB } = this.range();
    const changes = [];
    if (matrix.length === 1 && matrix[0].length === 1 && (rB > rA || cB > cA)) {
      for (let r = rA; r <= rB; r++) for (let c = cA; c <= cB; c++) changes.push({ r, c, value: matrix[0][0] });
    } else {
      matrix.forEach((line, i) => line.forEach((v, j) => {
        const r = rA + i, c = cA + j;
        if (r < this.rows.length && c < this.columns.length) changes.push({ r, c, value: v.trim() });
      }));
      this.sel = { r0: rA, c0: cA, r1: Math.min(this.rows.length - 1, rA + matrix.length - 1), c1: Math.min(this.columns.length - 1, cA + Math.max(...matrix.map(l => l.length)) - 1) };
    }
    this.commit(changes);
  }

  fill(direction) {
    const { rA, rB, cA, cB } = this.range();
    const changes = [];
    for (let r = rA; r <= rB; r++) for (let c = cA; c <= cB; c++) {
      const sr = direction === 'down' ? rA : r, sc = direction === 'right' ? cA : c;
      if (sr === r && sc === c) continue;
      const col = this.columns[sc];
      changes.push({ r, c, value: String(col.raw?.(this.rows[sr]) ?? '') });
    }
    this.commit(changes);
  }

  // ---------- colours (right-click) ----------
  colorTargets() {
    const s = this.sel; if (!s) return [];
    const out = [];
    for (let r = Math.min(s.r0, s.r1); r <= Math.max(s.r0, s.r1); r++)
      for (let c = Math.min(s.c0, s.c1); c <= Math.max(s.c0, s.c1); c++) {
        const col = this.columns[c];
        if (col && col.key && col.type !== 'action') out.push({ row: this.rows[r], key: col.key });
      }
    return out;
  }

  setColor(color) {
    const targets = this.colorTargets();
    if (!targets.length) return;
    for (const t of targets) { const m = colorsOf(t.row); if (color) m[t.key] = color; else delete m[t.key]; }
    this.render();
    this.onColor?.(targets.map(t => ({ row_id: t.row.id, key: t.key, color: color || '' })));
  }

  showColorMenu(x, y, items = []) {
    closeColorMenu();
    const m = document.createElement('div');
    m.className = 'color-menu';
    m.innerHTML = items.map((it, i) => `<button data-item="${i}">${it.label}</button>`).join('') + (items.length ? '<div class="cm-sep"></div>' : '')
      + '<div class="cm-title">สีพื้นช่อง</div>'
      + CELL_COLORS.map(([name, hex]) => `<button data-color="${hex}"><span class="sw" style="background:${hex}"></span>${name}</button>`).join('')
      + '<button data-color=""><span class="sw none"></span>ไม่มีสี (ล้างสี)</button>';
    document.body.append(m);
    const w = m.offsetWidth, h = m.offsetHeight;
    m.style.left = Math.min(x, innerWidth - w - 8) + 'px';
    m.style.top = Math.min(y, innerHeight - h - 8) + 'px';
    m.addEventListener('mousedown', e => e.preventDefault());
    m.addEventListener('click', e => {
      const it = e.target.closest('button[data-item]');
      if (it) { closeColorMenu(); items[+it.dataset.item].run(); return; }
      const b = e.target.closest('button[data-color]'); if (!b) return;
      closeColorMenu(); this.setColor(b.dataset.color); this.wrap.focus({ preventScroll: true });
    });
    openMenu = m;
  }

  // ---------- events ----------
  bind() {
    let dragging = false;
    if (this.onColor) this.wrap.addEventListener('contextmenu', e => {
      const td = e.target.closest('td[data-r]');
      if (!td || e.target.closest('.cell-editor')) return;
      e.preventDefault();
      if (this.editor) this.finishEdit(0, 0);
      const r = +td.dataset.r, c = +td.dataset.c, s = this.sel;
      const inSel = s && r >= Math.min(s.r0, s.r1) && r <= Math.max(s.r0, s.r1) && c >= Math.min(s.c0, s.c1) && c <= Math.max(s.c0, s.c1);
      if (!inSel) this.select(r, c);
      this.showColorMenu(e.clientX, e.clientY, this.menuItems?.(this.rows[r], this.columns[c]) || []);
    });
    this.wrap.addEventListener('mousedown', e => {
      if (e.target.closest('.cell-editor')) return;
      const btn = e.target.closest('[data-action]');
      const td = e.target.closest('td[data-r]');
      if (btn && td) { e.preventDefault(); this.onAction?.(btn.dataset.action, this.rows[+td.dataset.r], btn); return; }
      if (!td) return;
      if (e.button === 2) return; // right-click: handled by contextmenu (keeps the current selection)
      e.preventDefault();
      if (this.editor) this.finishEdit(0, 0);
      this.wrap.focus({ preventScroll: true });
      this.select(+td.dataset.r, +td.dataset.c, e.shiftKey);
      dragging = true;
    });
    this.wrap.addEventListener('mouseover', e => {
      if (!dragging) return;
      const td = e.target.closest('td[data-r]');
      if (td) { this.sel.r1 = +td.dataset.r; this.sel.c1 = +td.dataset.c; this.paintSelection(); }
    });
    window.addEventListener('mouseup', () => { dragging = false; });
    this.wrap.addEventListener('dblclick', e => {
      const td = e.target.closest('td[data-r]');
      if (td && !e.target.closest('[data-action]')) { this.select(+td.dataset.r, +td.dataset.c); this.startEdit(); }
    });

    this.wrap.addEventListener('keydown', e => {
      const ed = this.editor;
      if (ed) {
        const isSelect = ed.el.tagName === 'SELECT';
        if (e.key === 'Escape') { e.preventDefault(); this.cancelEdit(); }
        else if (e.key === 'Enter') { e.preventDefault(); this.finishEdit(e.ctrlKey ? 0 : e.shiftKey ? -1 : 1, 0, false, e.ctrlKey); }
        else if (e.key === 'Tab') { e.preventDefault(); this.finishEdit(0, e.shiftKey ? -1 : 1); }
        else if (ed.mode === 'enter' && !isSelect && ['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight'].includes(e.key)) {
          e.preventDefault();
          const d = { ArrowUp: [-1, 0], ArrowDown: [1, 0], ArrowLeft: [0, -1], ArrowRight: [0, 1] }[e.key];
          this.finishEdit(...d);
        }
        return;
      }
      if (!this.sel && this.rows.length) this.select(0, 0);
      if (!this.sel) return;
      const k = e.key, ctrl = e.ctrlKey || e.metaKey;
      const arrows = { ArrowUp: [-1, 0], ArrowDown: [1, 0], ArrowLeft: [0, -1], ArrowRight: [0, 1] };
      if (arrows[k]) { e.preventDefault(); this.move(...arrows[k], e.shiftKey); }
      else if (k === 'Tab') { e.preventDefault(); this.move(0, e.shiftKey ? -1 : 1, false); }
      else if (k === 'Enter') { e.preventDefault(); if (this.columns[this.sel.c0]?.type === 'select' || this.columns[this.sel.c0]?.type === 'bool') this.startEdit(); else this.move(e.shiftKey ? -1 : 1, 0, false); }
      else if (k === 'F2') { e.preventDefault(); this.startEdit(); }
      else if (k === ' ' && this.columns[this.sel.c0]?.type === 'bool') { e.preventDefault(); this.startEdit(); }
      else if (k === 'Delete' || k === 'Backspace') {
        e.preventDefault();
        const { rA, rB, cA, cB } = this.range();
        const ch = [];
        for (let r = rA; r <= rB; r++) for (let c = cA; c <= cB; c++) ch.push({ r, c, value: '' });
        this.commit(ch);
      }
      else if (ctrl && (k === 'd' || k === 'D')) { e.preventDefault(); this.fill('down'); }
      else if (ctrl && (k === 'r' || k === 'R')) { e.preventDefault(); this.fill('right'); }
      else if (ctrl && (k === 'a' || k === 'A')) { e.preventDefault(); this.sel = { r0: 0, c0: 0, r1: this.rows.length - 1, c1: this.columns.length - 1 }; this.paintSelection(); }
      else if ((k === 'Process' || k === 'Unidentified') && this.isEditable(this.sel.r0, this.sel.c0)) {
        this.startEdit('', 'enter'); // IME / virtual keyboard: let the composition land in the editor
      }
      else if (!ctrl && !e.altKey && k.length === 1) {
        const col = this.columns[this.sel.c0];
        if (col?.type === 'select') { e.preventDefault(); this.startEdit(); }
        else if (this.isEditable(this.sel.r0, this.sel.c0)) { e.preventDefault(); this.startEdit(k, 'enter'); }
      }
    });

    this.wrap.addEventListener('copy', e => {
      if (this.editor || !this.sel) return;
      e.preventDefault();
      e.clipboardData.setData('text/plain', this.copyText());
    });
    this.wrap.addEventListener('paste', e => {
      if (this.editor) return;
      e.preventDefault();
      this.paste(e.clipboardData.getData('text/plain'));
    });
  }
}

let openMenu = null;
function closeColorMenu() { openMenu?.remove(); openMenu = null; }
addEventListener('mousedown', e => { if (openMenu && !openMenu.contains(e.target)) closeColorMenu(); }, true);
addEventListener('keydown', e => { if (e.key === 'Escape') closeColorMenu(); }, true);
addEventListener('scroll', closeColorMenu, true);
addEventListener('resize', closeColorMenu);
