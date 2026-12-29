// Keeps a scroll box's table header row visible while the *page* scrolls: when the box's top edge
// goes under the app's top bar, its <thead> cells are shifted down (translateY) so they sit just
// below the bar, until the box's bottom edge reaches them. Scrolling inside the box is already
// handled by `position: sticky` in CSS; horizontal scrolling stays in sync because these are
// the real header cells.
const boxes = new Set();
let queued = false;

function update(box) {
  const ths = box.querySelectorAll('thead th');
  if (!ths.length) return;
  const barBottom = document.querySelector('.topbar')?.getBoundingClientRect().bottom ?? 0;
  const rect = box.getBoundingClientRect();
  const headH = box.querySelector('thead').getBoundingClientRect().height;
  const footH = box.querySelector('tfoot')?.getBoundingClientRect().height || 0;
  // sticky cells already sit at the box's visible top; push them down by however much of the box
  // is hidden under the bar, but never past the footer / bottom edge of the box
  const y = rect.top < barBottom ? Math.max(0, Math.min(barBottom - rect.top, box.clientHeight - headH - footH)) : 0;
  const t = y ? `translateY(${y}px)` : '';
  for (const th of ths) if (th.style.transform !== t) th.style.transform = t;
  box.classList.toggle('head-floating', !!y);
}

function updateAll() { queued = false; for (const b of boxes) if (b.isConnected) update(b); else boxes.delete(b); }
function schedule() { if (!queued) { queued = true; requestAnimationFrame(updateAll); } }
addEventListener('scroll', schedule, { passive: true });
addEventListener('resize', schedule);

/** Register a scroll box; call the returned function again after re-rendering its table. */
export function stickyHead(box) {
  boxes.add(box);
  box.addEventListener('scroll', schedule, { passive: true });
  schedule();
  return schedule;
}
