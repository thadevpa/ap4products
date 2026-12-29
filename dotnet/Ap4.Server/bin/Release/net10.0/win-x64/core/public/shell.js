// Shared page shell for core and module pages: auth check, top bar, sidebar menu built from loaded modules.
export async function api(url, { method = 'GET', body } = {}) {
  const res = await fetch(url, {
    method,
    headers: { 'x-app': '1', ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}) },
    body: body !== undefined ? JSON.stringify(body) : undefined,
  });
  if (res.status === 401 && !location.pathname.endsWith('/login.html')) {
    location.href = '/login.html?next=' + encodeURIComponent(location.pathname + location.search);
    throw new Error('ต้องเข้าสู่ระบบ');
  }
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(data.error || `เกิดข้อผิดพลาด (${res.status})`);
  return data;
}

export function toast(msg, isError = false) {
  let el = document.querySelector('.toast');
  if (!el) { el = document.createElement('div'); el.className = 'toast'; document.body.append(el); }
  el.textContent = msg;
  el.classList.toggle('error', isError);
  el.classList.add('show');
  clearTimeout(el._t);
  el._t = setTimeout(() => el.classList.remove('show'), isError ? 4000 : 1800);
}

export const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

// Renders the frame around <main id="app">. Returns { user, modules }.
export async function mountShell({ title } = {}) {
  const { user } = await api('/api/auth/status');
  if (!user) {
    location.href = '/login.html?next=' + encodeURIComponent(location.pathname + location.search);
    throw new Error('redirect');
  }
  const modules = (await api('/api/modules')).filter(m => m.enabled);
  if (title) document.title = `${title} · AP4`;

  const here = location.pathname;
  const link = (href, label) => `<a href="${href}" class="${here === href ? 'active' : ''}">${esc(label)}</a>`;
  const main = document.getElementById('app');
  const frame = document.createElement('div');
  frame.innerHTML = `
    <header class="topbar">
      <button class="menu-btn" id="menuBtn" aria-label="เมนู">☰</button>
      <a class="brand" href="/">AP4</a>
      <span class="spacer"></span>
      <span class="user">${esc(user.display_name || user.username)}${user.role === 'admin' ? ' · ผู้ดูแล' : ''}</span>
      <button class="small" id="pwBtn">เปลี่ยนรหัสผ่าน</button>
      <button class="small" id="logoutBtn">ออกจากระบบ</button>
    </header>
    <div class="layout">
      <nav class="sidebar">
        ${link('/', 'หน้าแรก')}
        ${link('/customers.html', 'ลูกค้า')}
        ${modules.map(m => `<div class="group">${esc(m.icon)} ${esc(m.name)}</div>` +
          m.menu.map(i => link(`/m/${m.id}/${i.path}`, i.label)).join('')).join('')}
        ${user.role === 'admin' ? `<div class="group">ตั้งค่าระบบ</div>${link('/users.html', 'ผู้ใช้งาน')}${link('/modules.html', 'โมดูล')}${link('/line.html', 'LINE')}${link('/ai.html', 'AI อ่านมิเตอร์')}` : ''}
      </nav>
      <div class="sidebar-backdrop" id="menuBackdrop"></div>
    </div>`;
  document.body.prepend(frame);
  main.classList.add('main');
  frame.querySelector('.layout').append(main);

  const toggleMenu = open => document.body.classList.toggle('menu-open', open);
  frame.querySelector('#menuBtn').onclick = () => toggleMenu(!document.body.classList.contains('menu-open'));
  frame.querySelector('#menuBackdrop').onclick = () => toggleMenu(false);
  frame.querySelector('#logoutBtn').onclick = async () => { await api('/api/auth/logout', { method: 'POST', body: {} }); location.href = '/login.html'; };
  frame.querySelector('#pwBtn').onclick = async () => {
    const current = prompt('รหัสผ่านปัจจุบัน'); if (current == null) return;
    const next = prompt('รหัสผ่านใหม่ (อย่างน้อย 6 ตัว)'); if (next == null) return;
    try { await api('/api/auth/password', { method: 'POST', body: { current, next } }); toast('เปลี่ยนรหัสผ่านแล้ว'); }
    catch (e) { toast(e.message, true); }
  };
  return { user, modules };
}

export const fmt = (n, digits = 2) => {
  if (n == null || n === '' || isNaN(n)) return '';
  const v = Number(n);
  return v.toLocaleString('en-US', { minimumFractionDigits: Number.isInteger(v) ? 0 : digits, maximumFractionDigits: digits });
};
