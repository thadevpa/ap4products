// Map (Leaflet + OpenStreetMap) shared by the GPS pages. Loaded from a CDN: without internet the lists still work.
const V = 'https://unpkg.com/leaflet@1.9.4/dist/leaflet';
const add = (tag, attrs) => new Promise((ok, no) => {
  const el = Object.assign(document.createElement(tag), attrs, { crossOrigin: '', onload: ok, onerror: () => no(new Error('โหลดแผนที่ไม่ได้ ตรวจการเชื่อมต่ออินเทอร์เน็ต')) });
  document.head.append(el);
});

/** Returns { L, map } or throws with a message to show. */
export async function createMap(el) {
  await Promise.all([
    add('link', { rel: 'stylesheet', href: V + '.css', integrity: 'sha256-p4NxAoJBhIIN+hmNHrzRCf9tD/miZyoHS5obTRR9BMY=' }),
    add('script', { src: V + '.js', integrity: 'sha256-20nQCchB9co0qIjJZRGuk2/Z9VM+kNiyxNV1lvTlZBo=' }),
  ]);
  const L = window.L, map = L.map(el).setView([18.79, 98.98], 11);
  L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png', { maxZoom: 19, attribution: '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a>' }).addTo(map);
  return { L, map };
}
export const mapsLink = (lat, lng) => `https://www.google.com/maps?q=${lat},${lng}`;
export const minutes = n => (n == null ? '' : n < 60 ? `${n} นาที` : n < 1440 ? `${Math.floor(n / 60)} ชม. ${n % 60} นาที` : `${Math.floor(n / 1440)} วัน ${Math.floor(n % 1440 / 60)} ชม.`);
export const km = n => Number(n || 0).toLocaleString('en-US', { maximumFractionDigits: 1 });
