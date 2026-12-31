'use strict';
// Longhand in the browser. The server runs the notebook (asking Claude, saving, conversations); this page draws it:
// the ruled sheet, the ink, Claude's notes in a handwriting font, and it does the two things only a browser can,
// measure text and draw the picture Claude reads.

// Page geometry: the same numbers as the Windows app (PageLayout.cs), so a page looks alike wherever it is opened.
const PAGE_MAX = 880, LINE = 40, TOP = 120, MARGIN_X = 76, RIGHT_PAD = 36, FONT_PX = 26, TEXT_NUDGE = 3;
const PEN = 2.4;
const HAND = '"Ink Free","Segoe Print","Bradley Hand","Caveat","Comic Neue","Comic Sans MS","Chalkboard SE",cursive';

const $ = id => document.getElementById(id);
// The calendar app (/calendar) is this page too: one day of the calendar instead of the notebook.
const calendarMode = location.pathname.replace(/\/+$/, '') === '/calendar';
const scroller = $('scroller'), sheet = $('sheet'), inkCanvas = $('ink'), notesLayer = $('notes');
const inkCtx = inkCanvas.getContext('2d');

const strokes = new Map();   // id -> { id, pts: [[x, y], ...], pen?, w?, hl? }, in page coordinates
const notes = new Map();     // id -> { id, y, hint, text, lines, drawLines, el, tick, drawings: Map }
let maxId = 0, sheetWidth = 800, erasing = false, touchWrite = false, socket = null, state = { busy: false, canAsk: false };

const dark = () => matchMedia('(prefers-color-scheme: dark)').matches;
const inkColor = () => (dark() ? '#E6E8EC' : '#22262C');
const claudeColor = () => (dark() ? '#93A9FF' : '#2C4FC4');

// The pens: the same colours and widths as Pens.cs. A stroke keeps its colour by name ([light, dark] here), so it follows the
// theme; a stroke with no pen is plain ink at the regular width. None of them is the model's blue.
const PEN_COLORS = { ink: ['#22262C', '#E6E8EC'], red: ['#C62828', '#FF8A80'], green: ['#2E7D32', '#7FD88A'], purple: ['#7B1FA2', '#D29BF5'], orange: ['#D86A00', '#FFB066'] };
const HL_COLORS = { yellow: ['#FFE14D', '#B39B12'], green: ['#8EE08E', '#3E8F4A'], pink: ['#FFA3C8', '#A84874'], orange: ['#FFBE73', '#B0651F'] };
const SIZES = [['fine', 1.6], ['regular', PEN], ['bold', 3.6], ['marker', 5.5]];
const HL_WIDTH = 14, HL_ALPHA = 0.45;
const penPair = s => (s.hl ? HL_COLORS[s.pen] || HL_COLORS.yellow : PEN_COLORS[s.pen] || PEN_COLORS.ink);
const strokeColor = s => penPair(s)[dark() ? 1 : 0];
const strokeWidth = s => s.w ?? (s.hl ? HL_WIDTH : PEN);
// In the picture the model reads (drawn on white): the newest ink at full strength, plain ink in black; earlier ink faded.
function snapshotColor(s, earlier) {
  if (!s.hl && (!s.pen || s.pen === 'ink')) return earlier ? '#8C9098' : '#000';
  const hex = penPair(s)[0];
  if (!earlier) return hex;
  const mix = i => Math.round(parseInt(hex.slice(i, i + 2), 16) / 2 + 127.5).toString(16).padStart(2, '0');
  return '#' + mix(1) + mix(3) + mix(5);
}
const textWidth = () => Math.max(200, sheetWidth - MARGIN_X - RIGHT_PAD - 8);

// ---------- talking to the server ----------

function send(message) {
  if (socket && socket.readyState === 1) socket.send(JSON.stringify(message));
}

function connect() {
  socket = new WebSocket((location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + '/ws' + (calendarMode ? '?mode=calendar' : ''));
  socket.onopen = () => {
    if (devMode && connectedOnce) { location.reload(); return; }
    connectedOnce = true;
    send({ t: 'hello', width: sheetWidth, zone: Intl.DateTimeFormat().resolvedOptions().timeZone });
  };
  socket.onmessage = e => {
    const m = JSON.parse(e.data);
    const handler = handlers[m.t];
    if (handler) handler(m);
  };
  socket.onclose = () => {
    toast('Disconnected from the server. Reconnecting…', 2);
    setTimeout(connect, devMode ? 500 : 1500);
  };
}

// Development only (the server was started with --www): reload when the page's files change, and when the server comes back after a restart.
let devMode = false, connectedOnce = false;

const reply = (m, value) => send({ t: 'reply', req: m.req, value });
const fail = m => send({ t: 'reply', req: m.req, error: true });

// ---------- the sheet ----------

function layout() {
  const w = Math.min(scroller.clientWidth, PAGE_MAX);
  if (w <= 0) return;
  const changed = Math.abs(w - sheetWidth) > 0.5;
  sheetWidth = w;
  sheet.style.width = w + 'px';
  for (const n of notes.values()) n.el.style.width = textWidth() + 'px';
  updateSelection();
  const h = scroller.clientHeight, dpr = ratioUsed = inkRatio();
  inkCanvas.width = Math.round(w * dpr);
  inkCanvas.height = Math.round(h * dpr);
  inkCanvas.style.width = w + 'px';
  inkCanvas.style.height = h + 'px';
  inkCanvas.style.marginBottom = -h + 'px';
  updateHeight();
  redraw();
  return changed;
}

function contentBottom() {
  let bottom = TOP;
  for (const s of strokes.values()) bottom = Math.max(bottom, bounds(s).bottom);
  for (const n of notes.values()) bottom = Math.max(bottom, n.y + (n.lines + n.drawLines + 1) * LINE);
  return bottom;
}

// The sheet always runs well past the last ink, so there are fresh lines to write on.
function updateHeight() {
  const viewport = Math.max(scroller.clientHeight, 400);
  sheet.style.height = Math.max(viewport, contentBottom() + viewport * 0.75) + 'px';
}

function bounds(s) {
  if (!s.box) {
    let l = Infinity, t = Infinity, r = -Infinity, b = -Infinity;
    for (const [x, y] of s.pts) { l = Math.min(l, x); r = Math.max(r, x); t = Math.min(t, y); b = Math.max(b, y); }
    const half = strokeWidth(s) / 2;
    s.box = { left: l - half, right: r + half, top: t - half, bottom: b + half };
  }
  return s.box;
}

// ---------- ink ----------

function tracePath(c, pts) {
  c.beginPath();
  c.moveTo(pts[0][0], pts[0][1]);
  if (pts.length === 1) c.lineTo(pts[0][0] + 0.01, pts[0][1]);
  for (let i = 1; i < pts.length - 1; i++) {
    c.quadraticCurveTo(pts[i][0], pts[i][1], (pts[i][0] + pts[i + 1][0]) / 2, (pts[i][1] + pts[i + 1][1]) / 2);
  }
  if (pts.length > 1) c.lineTo(pts[pts.length - 1][0], pts[pts.length - 1][1]);
}

function paintStroke(c, pts, color, width = PEN, alpha = 1) {
  tracePath(c, pts);
  c.strokeStyle = color;
  c.lineWidth = width;
  c.lineCap = c.lineJoin = 'round';
  c.globalAlpha = alpha;
  c.stroke();
  c.globalAlpha = 1;
}
// A stroke in its own pen, or in another colour (the selection's blue, the picture's colours).
const paintInk = (c, s, color = strokeColor(s)) => paintStroke(c, s.pts, color, strokeWidth(s), s.hl ? HL_ALPHA : 1);
// Highlighters go on the paper first, under every stroke of ink.
const inkOrder = list => [...list.filter(s => s.hl), ...list.filter(s => !s.hl)];

// The ink is drawn at the screen's pixels, and more when the page is pinched larger, so it stays sharp (up to 4 to a pixel of the page).
let ratioUsed = 1;
const inkRatio = () => Math.min(4, (devicePixelRatio || 1) * (window.visualViewport ? visualViewport.scale : 1));

function viewTransform() {
  const dpr = ratioUsed;
  inkCtx.setTransform(dpr, 0, 0, dpr, 0, -scroller.scrollTop * dpr);
}

function redraw() {
  inkCtx.setTransform(1, 0, 0, 1, 0, 0);
  inkCtx.clearRect(0, 0, inkCanvas.width, inkCanvas.height);
  viewTransform();
  const from = scroller.scrollTop - 10, to = from + scroller.clientHeight + 20;
  for (const s of inkOrder([...strokes.values()])) {
    const b = bounds(s);
    if (b.bottom >= from && b.top <= to) paintInk(inkCtx, s, inkSel?.has(s.id) ? claudeColor() : strokeColor(s));
  }
  paintInkSelection();
}
scroller.addEventListener('scroll', redraw, { passive: true });

let active = null; // the pointer that is writing, erasing or scrolling right now

const pagePoint = e => {
  const r = inkCanvas.getBoundingClientRect();
  return [Math.round((e.clientX - r.left) * 10) / 10, Math.round((e.clientY - r.top + scroller.scrollTop) * 10) / 10];
};

function distanceToSegment(px, py, a, b) {
  const dx = b[0] - a[0], dy = b[1] - a[1], len = dx * dx + dy * dy;
  const t = len === 0 ? 0 : Math.max(0, Math.min(1, ((px - a[0]) * dx + (py - a[1]) * dy) / len));
  return Math.hypot(px - (a[0] + t * dx), py - (a[1] + t * dy));
}

function eraseAt(x, y, erased) {
  for (const s of [...strokes.values()]) {
    const b = bounds(s);
    if (x < b.left - 10 || x > b.right + 10 || y < b.top - 10 || y > b.bottom + 10) continue;
    let hit = s.pts.length === 1 && Math.hypot(x - s.pts[0][0], y - s.pts[0][1]) < 10;
    for (let i = 1; i < s.pts.length && !hit; i++) hit = distanceToSegment(x, y, s.pts[i - 1], s.pts[i]) < 10;
    if (hit) {
      strokes.delete(s.id);
      erased.push(s.id);
    }
  }
}

inkCanvas.addEventListener('pointerdown', e => {
  if (active) return;
  const p = pagePoint(e);
  if (e.pointerType === 'touch' && !touchWrite) {
    // A finger scrolls; on the handles of a selected part it edits instead; a tap on a part selects it.
    const grab = selection && grabAt(p);
    if (grab) { startEdit(e, grab, p); return; }
    if (inkAt(p)) { startInkMove(e, p); return; }
    active = { id: e.pointerId, mode: 'pan', lastY: e.clientY, p, t0: performance.now(), travelled: 0 };
    inkCanvas.setPointerCapture(e.pointerId);
    return;
  }
  // The pen's barrel button, or a mouse's right button, makes the pen a lasso for the parts of drawings that can be edited.
  const lasso = (e.buttons & 2) !== 0 && (e.buttons & 32) === 0 && !erasing;
  if (e.pointerType === 'mouse' && e.button !== 0 && !lasso) return;
  inkCanvas.setPointerCapture(e.pointerId);
  if (lasso) {
    active = { id: e.pointerId, mode: 'lasso', pts: [p] };
    e.preventDefault();
    return;
  }
  const wipe = erasing || (e.pointerType === 'pen' && (e.buttons & 32));
  if (!wipe) {
    const grab = selection && grabAt(p);
    if (grab) { startEdit(e, grab, p); e.preventDefault(); return; }
    if (inkAt(p)) { startInkMove(e, p); e.preventDefault(); return; }
    if (selection) clearSelection(); // writing elsewhere puts the selection away
    clearInk();
  }
  if (wipe) {
    active = { id: e.pointerId, mode: 'erase', erased: [] };
    eraseAt(p[0], p[1], active.erased);
    redraw();
  } else {
    active = { id: e.pointerId, mode: 'draw', pts: [p], t0: performance.now(), pen: penOf(pens[penIndex]) };
    viewTransform();
    paintInk(inkCtx, { pts: [p], ...active.pen });
  }
  e.preventDefault();
});

inkCanvas.addEventListener('pointermove', e => {
  if (!active) inkCanvas.style.cursor = !erasing && inkAt(pagePoint(e)) ? 'move' : '';
  if (!active || active.id !== e.pointerId) return;
  if (active.mode === 'pan') {
    scroller.scrollTop -= e.clientY - active.lastY;
    active.travelled += Math.abs(e.clientY - active.lastY);
    active.lastY = e.clientY;
    return;
  }
  if (active.mode === 'edit') { moveEdit(active, pagePoint(e)); return; }
  if (active.mode === 'moveInk') { moveInk(active, pagePoint(e)); return; }
  for (const ev of (e.getCoalescedEvents ? e.getCoalescedEvents() : [e])) {
    const p = pagePoint(ev);
    if (active.mode === 'erase') {
      eraseAt(p[0], p[1], active.erased);
    } else if (active.mode === 'lasso') {
      active.pts.push(p);
    } else {
      const last = active.pts[active.pts.length - 1];
      if (Math.hypot(p[0] - last[0], p[1] - last[1]) < 0.5) continue;
      active.pts.push(p);
      if (active.pen.hl) continue; // see-through: drawn whole below, or its pieces would overlap darker
      viewTransform();
      paintInk(inkCtx, { pts: [last, p], ...active.pen });
    }
  }
  if (active.mode === 'draw' && active.pen.hl) { redraw(); paintInk(inkCtx, { pts: active.pts, ...active.pen }); }
  if (active.mode === 'erase') redraw();
  if (active.mode === 'lasso') { redraw(); paintLasso(active.pts); }
});

// A tap is a pen or mouse press that hardly moves and is over quickly.
const isTap = pts => pts.every(q => Math.hypot(q[0] - pts[0][0], q[1] - pts[0][1]) < 5);
// A dot right after other ink and next to it is part of the writing (the dot of an i, a full stop), not a tap on something.
function followsInk(t0, p) {
  return lastInk && t0 - lastInk.t < 1000 && lastInk.pts.some(q => Math.hypot(q[0] - p[0], q[1] - p[1]) < 70);
}
let lastInk = null;

function finishPointer(e) {
  if (!active || active.id !== e.pointerId) return;
  const done = active;
  active = null;
  if (done.mode === 'edit') {
    finishEdit(done, pagePoint(e));
  } else if (done.mode === 'moveInk') {
    finishInkMove(done);
  } else if (done.mode === 'lasso') {
    lassoSelect(done.pts);
    redraw();
  } else if (done.mode === 'pan') {
    if (done.travelled < 6 && performance.now() - done.t0 < 400) tapAt(done.p);
  } else if (done.mode === 'draw') {
    const now = performance.now();
    if (now - done.t0 < 400 && isTap(done.pts) && !followsInk(done.t0, done.pts[0]) && tapAt(done.pts[0], true)) {
      redraw(); // the tap selected something: it leaves no dot
      return;
    }
    const stroke = { id: ++maxId, pts: done.pts.length === 1 ? [done.pts[0], [done.pts[0][0] + 0.1, done.pts[0][1]]] : done.pts, ...done.pen };
    strokes.set(stroke.id, stroke);
    lastInk = { t: now, pts: done.pts.slice(-40) };
    send({ t: 'stroke', stroke });
    updateHeight();
    redraw();
  } else if (done.mode === 'erase' && done.erased.length > 0) {
    send({ t: 'erase', ids: done.erased });
  }
}
inkCanvas.addEventListener('pointerup', finishPointer);
// A second finger coming down to pinch takes the first one away from the page: what it had started is dropped, not finished.
inkCanvas.addEventListener('pointercancel', e => {
  if (!active || active.id !== e.pointerId) return;
  if (active.mode === 'moveInk') { cancelInkMove(); return; }
  if (active.mode === 'pan' || active.mode === 'draw') {
    active = null;
    redraw();
    return;
  }
  finishPointer(e);
});
inkCanvas.addEventListener('contextmenu', e => e.preventDefault());

// ---------- editing Claude's layouts ----------

// A layout is shown in a frame that runs nothing. The page reaches into the frame (it is the same origin) to find the parts the
// model marked edit (data-edit) and the containers that accept drops (data-drop). What the user does is shown at once and reported
// to the server as a structural change (this part into that container at that place, turned by so many degrees, deleted); the
// server changes the layout, which is the truth, and sends it back. Nothing goes to the model until the user asks.
//
// Tap a part with the pen (or click it) to select it: a frame appears with a knob to turn it and a cross to delete it, and dragging
// inside the frame moves it: drop it into a container that accepts drops. Hold the pen's barrel button (or the mouse's right button)
// and circle parts to select several.

let selection = null; // { d, els: [elements in d's frame] }

const frameDoc = d => d.el.contentDocument;
const frameScale = d => (d.nw > 0 && d.w < d.nw - 0.5 ? d.w / d.nw : 1);
const wrapAngle = a => ((((a + 180) % 360) + 360) % 360) - 180;

// Page pixels <-> the frame's own pixels.
const toFrame = (d, px, py) => { const s = frameScale(d); return [(px - MARGIN_X) / s, (py - d.top) / s]; };
function pageRect(d, el) {
  const r = el.getBoundingClientRect(), s = frameScale(d);
  return { left: MARGIN_X + r.left * s, top: d.top + r.top * s, right: MARGIN_X + r.right * s, bottom: d.top + r.bottom * s };
}
const area = r => Math.max(0, r.right - r.left) * Math.max(0, r.bottom - r.top);
const rectHas = (r, x, y, tol = 0) => x >= r.left - tol && x <= r.right + tol && y >= r.top - tol && y <= r.bottom + tol;

function eachDrawing(fn) {
  for (const n of notes.values()) for (const d of n.drawings.values()) if (d.edit && d.kind === 'layout' && d.w > 0 && frameDoc(d)) fn(d, n);
}

// The smallest editable part under a point of the page.
function editableAt(px, py) {
  let best = null;
  eachDrawing(d => {
    if (!rectHas({ left: MARGIN_X, top: d.top, right: MARGIN_X + d.w, bottom: d.top + d.h }, px, py, 8)) return;
    for (const el of frameDoc(d).querySelectorAll('[data-edit]')) {
      const r = pageRect(d, el);
      if (rectHas(r, px, py, 4) && (!best || area(r) < best.area)) best = { d, el, area: area(r) };
    }
  });
  return best;
}

// ----- the selection and its frame -----

const selEl = document.createElement('div');
selEl.id = 'selection';
selEl.hidden = true;
selEl.innerHTML = '<div class="knob rotate" title="Turn">↻</div><div class="knob delete" title="Delete">×</div><div class="knob resize" title="Change the end">↕</div>';
notesLayer.append(selEl);

function select(d, els) {
  // A part inside another selected part moves with it already.
  els = els.filter(a => !els.some(b => b !== a && b.contains(a)));
  if (els.length === 0) { clearSelection(); return; }
  selection = { d, els };
  updateSelection();
}

function clearSelection() {
  selection = null;
  selEl.hidden = true;
}

// The frame around the selected parts, in page pixels.
function selectionFrame() {
  if (!selection) return null;
  const { d, els } = selection;
  if (!d.w || !frameDoc(d)) return null;
  let l = Infinity, t = Infinity, r = -Infinity, b = -Infinity;
  for (const el of els) {
    if (!el.isConnected) continue;
    const q = pageRect(d, el);
    l = Math.min(l, q.left); t = Math.min(t, q.top); r = Math.max(r, q.right); b = Math.max(b, q.bottom);
  }
  if (!isFinite(l)) return null;
  const PAD = 6;
  return { left: l - PAD, top: t - PAD, right: r + PAD, bottom: b + PAD, cx: (l + r) / 2, cy: (t + b) / 2 };
}

// What the selection can be asked: parts of a timeline are placed by time, so they aren't turned; a single timed one can have its end moved.
function selectionCan() {
  const els = selection ? selection.els : [];
  return { rotate: !els.some(inTimeline), resize: els.length === 1 && inTimeline(els[0]) && els[0].hasAttribute('data-start') };
}

function updateSelection() {
  const f = selectionFrame();
  if (!f) { clearSelection(); return; }
  Object.assign(selEl.style, { left: f.left + 'px', top: f.top + 'px', width: f.right - f.left + 'px', height: f.bottom - f.top + 'px' });
  const can = selectionCan();
  selEl.querySelector('.rotate').style.display = can.rotate ? '' : 'none';
  selEl.querySelector('.resize').style.display = can.resize ? '' : 'none';
  selEl.hidden = false;
}

// What a press at a page point lands on: the delete cross, the turn knob, the end knob, or the inside of the frame (to move).
function grabAt(p) {
  const f = selectionFrame();
  if (!f) return null;
  const can = selectionCan();
  if (Math.hypot(p[0] - f.right, p[1] - f.top) <= 15) return 'delete';
  if (can.rotate && Math.hypot(p[0] - f.cx, p[1] - (f.top - 30)) <= 15) return 'rotate';
  if (can.resize && Math.hypot(p[0] - f.cx, p[1] - f.bottom) <= 15) return 'resize';
  if (p[0] >= f.left && p[0] <= f.right && p[1] >= f.top && p[1] <= f.bottom) return 'move';
  return null;
}

// A tap at a page point: selects the part under it (true), or, for a touch, puts the selection away.
function tapAt(p, keepIfNothing) {
  const hit = editableAt(p[0], p[1]);
  if (hit) { select(hit.d, [hit.el]); return true; }
  if (!keepIfNothing) clearSelection();
  return false;
}

// ----- the lasso -----

function paintLasso(pts) {
  if (pts.length < 2) return;
  viewTransform();
  inkCtx.save();
  inkCtx.setLineDash([6, 5]);
  inkCtx.lineWidth = 1.5;
  inkCtx.strokeStyle = claudeColor();
  inkCtx.beginPath();
  inkCtx.moveTo(pts[0][0], pts[0][1]);
  for (const q of pts) inkCtx.lineTo(q[0], q[1]);
  inkCtx.closePath();
  inkCtx.stroke();
  inkCtx.restore();
}

function insidePolygon(x, y, poly) {
  let inside = false;
  for (let i = 0, j = poly.length - 1; i < poly.length; j = i++) {
    const [xi, yi] = poly[i], [xj, yj] = poly[j];
    if ((yi > y) !== (yj > y) && x < ((xj - xi) * (y - yi)) / (yj - yi) + xi) inside = !inside;
  }
  return inside;
}

// The editable parts that the loop mostly encloses (in one layout: the one with the most).
function lassoSelect(poly) {
  if (poly.length < 3 || isTap(poly)) { // a barrel press without a loop selects what is under it
    tapAt(poly[0]);
    return;
  }
  let best = null;
  eachDrawing(d => {
    const els = [];
    for (const el of frameDoc(d).querySelectorAll('[data-edit]')) {
      const r = pageRect(d, el);
      let inside = 0;
      for (let i = 0; i < 5; i++) for (let j = 0; j < 5; j++)
        if (insidePolygon(r.left + ((r.right - r.left) * (i + 0.5)) / 5, r.top + ((r.bottom - r.top) * (j + 0.5)) / 5, poly)) inside++;
      if (inside >= 13) els.push(el);
    }
    if (els.length > 0 && (!best || els.length > best.els.length)) best = { d, els };
  });
  if (best) { select(best.d, best.els); return; }
  clearSelection();
  // No part of a layout in the loop: it takes your own strokes instead, those mostly inside it.
  const ids = [];
  for (const st of strokes.values()) {
    const step = Math.max(1, Math.floor(st.pts.length / 20));
    let inside = 0, all = 0;
    for (let i = 0; i < st.pts.length; i += step, all++) if (insidePolygon(st.pts[i][0], st.pts[i][1], poly)) inside++;
    if (inside >= all * 0.7) ids.push(st.id);
  }
  selectInk(ids);
}

// ----- your own ink: selected with the lasso, then dragged, copied, cut, deleted, or pasted (here or on another page) -----

// On the clipboard, ink is text that starts with this, then the strokes as JSON (where they were, so a paste can land near).
const INK_MARK = 'longhand-ink:';
let inkSel = null;   // the ids of the selected strokes

function selectInk(ids) {
  inkSel = ids.length > 0 ? new Set(ids) : null;
  if (inkSel) toast(`${ids.length} stroke${ids.length === 1 ? '' : 's'} selected: drag to move, Ctrl+C copies, Ctrl+X cuts, Delete deletes.`, 2.5);
  redraw();
}
function clearInk() { cancelInkMove(); if (inkSel) { inkSel = null; redraw(); } }
function inkBox(ids) {
  const box = { left: Infinity, top: Infinity, right: -Infinity, bottom: -Infinity };
  for (const id of ids) {
    const st = strokes.get(id);
    if (!st) continue;
    const b = bounds(st);
    box.left = Math.min(box.left, b.left); box.top = Math.min(box.top, b.top);
    box.right = Math.max(box.right, b.right); box.bottom = Math.max(box.bottom, b.bottom);
  }
  return box;
}
// The frame round the selected strokes, a little outside them; dragging inside it moves them.
function inkFrame() {
  if (!inkSel) return null;
  const b = inkBox(inkSel);
  return { left: b.left - 8, top: b.top - 8, right: b.right + 8, bottom: b.bottom + 8 };
}
function inkAt(p) {
  const f = inkFrame();
  return !!f && p[0] >= f.left && p[0] <= f.right && p[1] >= f.top && p[1] <= f.bottom;
}
function shiftInk(ids, dx, dy) {
  for (const id of ids) {
    const s = strokes.get(id);
    if (!s) continue;
    for (const q of s.pts) { q[0] += dx; q[1] += dy; }
    s.box = null;
  }
}
// The strokes follow the pointer; the server hears how far they went once they are let go (dx, dy is how far they are now).
function startInkMove(e, p) {
  inkCanvas.setPointerCapture(e.pointerId);
  active = { id: e.pointerId, mode: 'moveInk', ids: [...inkSel], box: inkBox(inkSel), start: p, moved: false, dx: 0, dy: 0 };
}
function moveInk(a, p) {
  let dx = p[0] - a.start[0], dy = p[1] - a.start[1];
  a.moved ||= Math.hypot(dx, dy) > 4;
  if (!a.moved) return;
  // Kept on the sheet, the same as LayoutHit.KeepOnSheet.
  dx = Math.max(Math.min(0, -a.box.left), Math.min(Math.max(0, sheetWidth - a.box.right), dx));
  dy = Math.max(Math.min(0, -a.box.top), dy);
  shiftInk(a.ids, dx - a.dx, dy - a.dy);
  a.dx = dx; a.dy = dy;
  redraw();
}
function finishInkMove(a) {
  if (a.dx === 0 && a.dy === 0) return;
  send({ t: 'moveInk', ids: a.ids, dx: a.dx, dy: a.dy });
  updateHeight();
  redraw();
}
function cancelInkMove() {
  if (active?.mode !== 'moveInk') return;
  const a = active;
  active = null;
  shiftInk(a.ids, -a.dx, -a.dy);
  redraw();
}
function paintInkSelection() {
  if (!inkSel) return;
  for (const id of inkSel) if (!strokes.has(id)) inkSel.delete(id);
  if (inkSel.size === 0) { inkSel = null; return; }
  const f = inkFrame();
  inkCtx.save();
  inkCtx.setLineDash([6, 5]);
  inkCtx.lineWidth = 1.5;
  inkCtx.strokeStyle = claudeColor();
  inkCtx.strokeRect(f.left, f.top, f.right - f.left, f.bottom - f.top);
  inkCtx.restore();
}
function inkText(ids) {
  const list = [...ids].map(id => strokes.get(id)).filter(Boolean).map(st => ({ pts: st.pts, ...penOf(st) }));
  return INK_MARK + JSON.stringify({ v: 2, box: inkBox(ids), strokes: list });
}
function deleteInk() {
  if (!inkSel) return;
  cancelInkMove();
  const ids = [...inkSel];
  for (const id of ids) strokes.delete(id);
  inkSel = null;
  send({ t: 'erase', ids });
  redraw();
}
// Pasted ink lands where it was if that is in view, or else at the same distance from the margin near the top of what is in
// view; if ink just like it is already there (its original, or an earlier paste), it moves down and right until it isn't hidden.
// It then counts as new writing, and is left selected.
function pasteInk(text) {
  let data;
  try { data = JSON.parse(text.slice(INK_MARK.length)); } catch { return false; }
  if (!data || !Array.isArray(data.strokes) || !data.box) return false;
  // Version 1 had only each stroke's points; version 2 has { pts, pen, w, hl }.
  const copied = data.strokes.map(st => (Array.isArray(st) ? { pts: st } : st)).filter(st => st && Array.isArray(st.pts) && st.pts.length > 0);
  if (copied.length === 0 || !Array.isArray(copied[0].pts[0])) return false;
  const top = scroller.scrollTop, bottom = top + scroller.clientHeight;
  const inView = data.box.top >= top + 20 && data.box.bottom <= bottom - 100;
  let dx = 0, dy = inView ? 0 : top + 140 - data.box.top;
  const first = copied[0].pts, start = first[0], end = first[first.length - 1];
  const taken = (ox, oy) => [...strokes.values()].some(st => st.pts.length === first.length
    && Math.abs(st.pts[0][0] - (start[0] + ox)) < 1 && Math.abs(st.pts[0][1] - (start[1] + oy)) < 1
    && Math.abs(st.pts[st.pts.length - 1][0] - (end[0] + ox)) < 1 && Math.abs(st.pts[st.pts.length - 1][1] - (end[1] + oy)) < 1);
  for (let i = 0; i < 50 && taken(dx, dy); i++) { dx += 24; dy += 24; }
  const maxX = sheetWidth - 10, ids = [];
  for (const st of copied.slice(0, 2000)) {
    const moved = st.pts.slice(0, 5000).filter(q => Array.isArray(q) && isFinite(q[0]) && isFinite(q[1]))
      .map(q => [Math.max(0, Math.min(maxX, Math.round((q[0] + dx) * 10) / 10)), Math.max(0, Math.round((q[1] + dy) * 10) / 10)]);
    if (moved.length === 0) continue;
    const stroke = { id: ++maxId, pts: moved.length === 1 ? [moved[0], [moved[0][0] + 0.1, moved[0][1]]] : moved, ...penOf(st) };
    strokes.set(stroke.id, stroke);
    send({ t: 'stroke', stroke });
    ids.push(stroke.id);
  }
  if (ids.length === 0) return false;
  clearSelection();
  inkSel = new Set(ids);
  updateHeight();
  redraw();
  return true;
}
const typingTarget = e => e.target.closest?.('input, textarea, dialog, [contenteditable]');
document.addEventListener('copy', e => {
  if (typingTarget(e) || !inkSel) return;
  const text = inkText(inkSel);
  e.clipboardData.setData('text/plain', text);
  e.preventDefault();
  toast('Copied.', 1.5);
});
document.addEventListener('cut', e => {
  if (typingTarget(e) || !inkSel) return;
  const text = inkText(inkSel);
  e.clipboardData.setData('text/plain', text);
  e.preventDefault();
  deleteInk();
});
// Pasting on the page: ink copied in Longhand comes back as ink; any other text becomes a typed note, as if typed in the box.
document.addEventListener('paste', e => {
  if (typingTarget(e) || calendarMode) return;
  const text = e.clipboardData?.getData('text/plain') ?? '';
  e.preventDefault();
  if (text.startsWith(INK_MARK)) { if (!pasteInk(text)) toast('That ink couldn\'t be pasted.'); return; }
  if (text.trim()) { send({ t: 'type', text: text.trim().slice(0, 4000) }); return; }
  toast('Only text, and ink copied in Longhand, can be pasted on the page.');
});

// ----- moving, turning, resizing and deleting -----

const rotationOf = el => parseFloat(el.dataset.rot || '0') || 0;
const turned = (el, degrees) => { el.style.transform = degrees ? `rotate(${degrees}deg)` : ''; };

// Timelines: a column marked timeline holds its items on a grid of hours (.tl, which says where it starts and how tall an hour is).
const SNAP = 15, DAY = 1440;
const inTimeline = el => !!el.parentElement && el.parentElement.classList.contains('tl');
const snap = m => Math.round(m / SNAP) * SNAP;
const hhmm = m => String(Math.floor(m / 60)).padStart(2, '0') + ':' + String(m % 60).padStart(2, '0');
const gridOf = col => [...col.children].find(c => c.classList.contains('tl'));
// The time at a height of the page (not snapped), on a grid.
const minutesAt = (d, tl, pageY) => +tl.dataset.from + (pageY - pageRect(d, tl).top) / ((+tl.dataset.ph * frameScale(d)) / 60);
// Where an item being dragged would start if it were dropped on a grid: its top edge, snapped, and kept inside the day.
function startFor(a, it, tl) {
  const length = it.timed ? it.end - it.start : 60;
  return Math.max(0, Math.min(DAY - Math.max(SNAP, length), snap(minutesAt(a.d, tl, pageRect(a.d, it.el).top))));
}
const heightFor = (minutes, ph) => Math.max(14, (minutes * ph) / 60 - 2);

function startEdit(e, kind, p) {
  inkCanvas.setPointerCapture(e.pointerId);
  const { d, els } = selection, f = selectionFrame();
  const items = els.map(el => {
    const timed = inTimeline(el) && el.hasAttribute('data-start');
    return { el, rot: rotationOf(el), style: el.getAttribute('style'), timed, tl: timed ? el.parentElement : null, start: timed ? +el.dataset.start : 0, end: timed ? +el.dataset.end : 0, ph: timed ? +el.parentElement.dataset.ph : 0 };
  });
  active = {
    id: e.pointerId, mode: 'edit', kind, d, items, start: p, drop: null, moved: false, degrees: 0, end: 0,
    center: [f.cx, f.cy], angle: Math.atan2(p[1] - f.cy, p[0] - f.cx),
  };
  // A part of a timeline is placed by its time, so it stays where the page put it and only follows the pointer.
  if (kind === 'move') for (const it of items) Object.assign(it.el.style, { pointerEvents: 'none', opacity: '0.55', zIndex: '5', ...(it.timed ? {} : { position: 'relative' }) });
}

// The container that accepts drops under a point of the page (the smallest one, and never one inside what is being dragged),
// and where among its parts the point falls: before which part, and so which place. A timeline column always takes its own items.
// For a timeline column, where it falls is a time: the start of the first part, from where its top edge is.
function dropAt(a, p) {
  const doc = frameDoc(a.d);
  const own = new Set(a.items.map(it => it.el.parentElement).filter(el => el && el.hasAttribute('data-tl')));
  let best = null;
  for (const t of doc.querySelectorAll('[data-drop], [data-tl]')) {
    if (!t.hasAttribute('data-drop') && !own.has(t)) continue;
    if (a.items.some(it => it.el === t || it.el.contains(t))) continue;
    const r = pageRect(a.d, t);
    if (rectHas(r, p[0], p[1]) && (!best || area(r) < best.area)) best = { t, area: area(r) };
  }
  if (!best) return null;
  const t = best.t, tl = t.hasAttribute('data-tl') ? gridOf(t) : null;
  if (tl) return { t, tl, timeline: true, start: startFor(a, a.items[0], tl) };
  const row = t.classList.contains('row');
  const kids = [...t.children].filter(c => c.classList.contains('n') && !a.items.some(it => it.el === c));
  let index = kids.length;
  for (let i = 0; i < kids.length; i++) {
    const r = pageRect(a.d, kids[i]), mid = row ? (r.left + r.right) / 2 : (r.top + r.bottom) / 2;
    if ((row ? p[0] : p[1]) < mid) { index = i; break; }
  }
  return { t, index, kids, row };
}

// A line where the part would land (on a timeline, at the time it would start, with the time written on it).
function showDropMark(a, drop) {
  const doc = frameDoc(a.d);
  let mark = doc.getElementById('dropmark');
  if (!drop) { if (mark) mark.remove(); return; }
  if (!mark) {
    mark = doc.createElement('div');
    mark.id = 'dropmark';
    mark.style.cssText = 'position:absolute;background:currentColor;border-radius:2px;pointer-events:none;z-index:9';
    const label = doc.createElement('span');
    label.style.cssText = 'position:absolute;left:2px;top:-17px;font:12px/14px sans-serif;background:Canvas;padding:0 4px;border-radius:3px';
    mark.append(label);
  }
  if (!mark.isConnected) doc.body.append(mark);
  const label = mark.firstChild, scroll = doc.documentElement;
  label.hidden = !drop.timeline;
  if (drop.timeline) {
    const r = drop.tl.getBoundingClientRect();
    label.textContent = hhmm(drop.start);
    Object.assign(mark.style, { left: r.left + 'px', top: r.top + ((drop.start - +drop.tl.dataset.from) * +drop.tl.dataset.ph) / 60 - 1 + scroll.scrollTop + 'px', width: r.width + 'px', height: '3px' });
    return;
  }
  const { t, index, kids, row } = drop;
  const r = (kids[index] || kids[kids.length - 1] || t).getBoundingClientRect(), tr = t.getBoundingClientRect();
  if (kids.length === 0) Object.assign(mark.style, { left: tr.left + 8 + 'px', top: tr.top + 8 + 'px', width: Math.max(10, tr.width - 16) + 'px', height: '3px' });
  else if (row) Object.assign(mark.style, { left: (index < kids.length ? r.left - 7 : r.right + 5) + scroll.scrollLeft + 'px', top: r.top + 'px', width: '3px', height: r.height + 'px' });
  else Object.assign(mark.style, { left: r.left + 'px', top: (index < kids.length ? r.top - 5 : r.bottom + 3) + scroll.scrollTop + 'px', width: r.width + 'px', height: '3px' });
}

function moveEdit(a, p) {
  if (a.kind === 'delete') return;
  if (a.kind === 'move') {
    const s = frameScale(a.d), dx = (p[0] - a.start[0]) / s, dy = (p[1] - a.start[1]) / s;
    for (const it of a.items) it.el.style.transform = `translate(${dx}px, ${dy}px)` + (it.rot ? ` rotate(${it.rot}deg)` : '');
    a.drop = dropAt(a, p);
    showDropMark(a, a.drop);
    a.moved = a.moved || Math.hypot(p[0] - a.start[0], p[1] - a.start[1]) > 4;
  } else if (a.kind === 'resize') {
    // The end follows the pointer, a step at a time, never before the start (plus a step) or after the day.
    const it = a.items[0];
    a.end = Math.min(DAY, Math.max(it.start + SNAP, snap(minutesAt(a.d, it.tl, p[1]))));
    it.el.style.height = heightFor(a.end - it.start, it.ph) + 'px';
    a.moved = a.moved || a.end !== it.end;
  } else {
    const angle = Math.atan2(p[1] - a.center[1], p[0] - a.center[0]);
    a.degrees += wrapAngle(((angle - a.angle) * 180) / Math.PI);
    a.angle = angle;
    for (const it of a.items) turned(it.el, Math.round((it.rot + a.degrees) * 10) / 10);
    a.moved = a.moved || Math.abs(a.degrees) > 0.5;
  }
  updateSelection();
}

function reportEdit(d, changes) {
  send({ t: 'edit', note: d.note, drawing: d.id, changes });
}

function finishEdit(a, p) {
  if (a.kind === 'delete') {
    if (selection && grabAt(p) === 'delete') deleteSelection();
    return;
  }
  showDropMark(a, null);
  const restore = () => { for (const it of a.items) { if (it.style === null) it.el.removeAttribute('style'); else it.el.setAttribute('style', it.style); } };
  if (a.kind === 'resize') {
    const it = a.items[0];
    if (!a.moved) { restore(); return; }
    reportEdit(a.d, [{ id: it.el.id, op: 'resize', end: hhmm(a.end) }]); // the new height stays until the server's layout follows
    updateSelection();
    return;
  }
  if (!a.moved) { restore(); return; }
  if (a.kind === 'move') {
    if (!a.drop) { restore(); updateSelection(); return; } // dropped where nothing accepts it: it goes back
    if (a.drop.timeline) {
      // Each part starts where its own top edge is. The times are worked out before the parts are put back (they are still being dragged).
      const tl = a.drop.tl, from = +tl.dataset.from, ph = +tl.dataset.ph, starts = a.items.map(it => startFor(a, it, tl));
      restore();
      a.items.forEach((it, k) => {
        const length = it.timed ? it.end - it.start : 60;
        tl.append(it.el); // shown at once; the server's layout follows
        Object.assign(it.el.style, { transform: '', top: ((starts[k] - from) * ph) / 60 + 'px', height: heightFor(length, ph) + 'px', left: '1px', width: 'calc(100% - 3px)' });
      });
      reportEdit(a.d, a.items.map((it, k) => ({ id: it.el.id, op: 'move', to: a.drop.t.id, index: 0, at: hhmm(starts[k]) })));
    } else {
      const { t, index, kids } = a.drop, before = kids[index] || null;
      restore();
      for (const it of a.items) {
        for (const prop of ['top', 'height', 'left', 'width']) if (it.timed) it.el.style.removeProperty(prop); // it has no time out of a timeline
        t.insertBefore(it.el, before); // shown at once; the server's layout follows
      }
      reportEdit(a.d, a.items.map((it, k) => ({ id: it.el.id, op: 'move', to: t.id, index: index + k })));
    }
  } else {
    for (const it of a.items) { it.el.dataset.rot = String(it.rot + a.degrees); }
    reportEdit(a.d, a.items.map(it => ({ id: it.el.id, op: 'rotate', deg: Math.round(a.degrees * 10) / 10 })));
  }
  updateSelection();
}

function deleteSelection() {
  if (!selection) return;
  const { d, els } = selection, changes = els.map(el => ({ id: el.id, op: 'delete' }));
  for (const el of els) el.remove();
  clearSelection();
  reportEdit(d, changes);
}

// ---------- Claude's notes ----------

function addNote(m) {
  const el = document.createElement('div');
  el.className = 'note' + (m.hint ? ' hint' : '') + (m.typed ? ' typed' : '');
  el.textContent = m.text;
  el.style.left = MARGIN_X + 'px';
  el.style.width = textWidth() + 'px';
  el.style.top = m.y + TEXT_NUDGE + 'px';
  const tick = document.createElement('div');
  tick.className = 'tick' + (m.hint ? ' hint' : '') + (m.typed ? ' typed' : '');
  tick.style.left = MARGIN_X - 31 + 'px';
  tick.style.top = m.y + LINE * 0.35 + 'px';
  tick.style.height = '4px';
  notesLayer.append(tick, el);
  notes.set(m.id, { id: m.id, y: m.y, hint: m.hint, text: m.text, lines: 1, drawLines: 0, el, tick, drawings: new Map() });
}

function removeNote(n) {
  if (selection && n.drawings.has(selection.d.id)) clearSelection();
  n.el.remove();
  n.tick.remove();
  for (const d of n.drawings.values()) d.el.remove();
}

// ---------- blocks: Claude's tables, laid-out text and drawings ----------

// The server sends each block as a whole document with a stand-in for the ink colour, which follows the theme.
const inked = (doc, color) => doc.split('%INK%').join(color);

// A block is shown in a frame that runs no scripts and loads nothing (the document's own policy says so too). It shares the
// page's origin only so the page can measure it; it takes no input, so writing over it reaches the ink as usual.
function showBlock(d) {
  d.loaded = new Promise(resolve => d.el.addEventListener('load', resolve, { once: true }));
  d.el.srcdoc = inked(d.doc, claudeColor());
}

function colorDrawings() {
  for (const n of notes.values()) for (const d of n.drawings.values()) showBlock(d);
}

// Width over height of a block laid out at the given width, as tall as its content.
async function blockAspect(d, width) {
  await d.loaded;
  const doc = d.el.contentDocument;
  if (!doc) return 0;
  if (doc.fonts) await doc.fonts.ready;
  Object.assign(d.el.style, { width: width + 'px', height: '1px', transform: '' });
  const height = Math.max(doc.documentElement.scrollHeight, doc.body ? doc.body.scrollHeight : 0, 1);
  return width / height;
}

// ---------- what the server tells the page ----------

const handlers = {
  clear() {
    clearSelection();
    cancelInkMove();
    strokes.clear();
    for (const n of notes.values()) removeNote(n);
    notes.clear();
    redraw();
  },
  note: addNote,
  text(m) {
    const n = notes.get(m.id);
    if (!n) return;
    n.text = m.text;
    n.el.textContent = m.text;
  },
  noteRemoved(m) {
    const n = notes.get(m.id);
    if (!n) return;
    removeNote(n);
    notes.delete(m.id);
    updateHeight();
  },
  drawing(m) {
    const n = notes.get(m.note);
    if (!n) return;
    const el = document.createElement('iframe');
    el.className = 'drawing';
    el.title = m.alt;
    el.setAttribute('sandbox', 'allow-same-origin');
    el.setAttribute('scrolling', 'no');
    el.tabIndex = -1;
    notesLayer.append(el);
    const d = { id: m.id, note: m.note, doc: m.doc, kind: m.kind, text: m.text, edit: m.edit, el, top: 0, w: 0, h: 0, nw: 0, nh: 0 };
    n.drawings.set(m.id, d);
    showBlock(d);
  },
  // The block was changed (by an edit, by the model, or by undoing one): show it again. The server measures it next. What was
  // selected stays selected, once the new frame has loaded.
  drawingChanged(m) {
    const n = notes.get(m.note), d = n && n.drawings.get(m.id);
    if (!d) return;
    const keep = selection && selection.d === d ? selection.els.map(el => el.id).filter(Boolean) : [];
    if (keep.length) clearSelection();
    Object.assign(d, { doc: m.doc, kind: m.kind, text: m.text, edit: m.edit });
    d.el.title = m.alt;
    showBlock(d);
    if (keep.length) d.loaded.then(() => {
      const doc = frameDoc(d);
      if (doc && !selection) select(d, keep.map(id => doc.getElementById(id)).filter(Boolean));
    });
  },
  drawingsCleared(m) {
    const n = notes.get(m.note);
    if (!n) return;
    if (selection && n.drawings.has(selection.d.id)) clearSelection();
    for (const d of n.drawings.values()) d.el.remove();
    n.drawings.clear();
  },
  place(m) {
    const n = notes.get(m.id);
    if (!n) return;
    n.y = m.y;
    n.lines = m.lines;
    n.drawLines = m.drawLines;
    n.el.style.top = m.y + TEXT_NUDGE + 'px';
    n.tick.style.top = m.y + LINE * 0.35 + 'px';
    n.tick.style.height = Math.max(4, (m.lines + m.drawLines) * LINE - LINE * 0.35 + 4) + 'px';
    for (const p of m.drawings) {
      const d = n.drawings.get(p.id);
      if (!d) continue;
      Object.assign(d, { top: p.top, w: p.w, h: p.h, nw: p.nw, nh: p.nh });
      // Laid out at its natural size, then scaled down if it is taller than a block may be.
      Object.assign(d.el.style, { top: p.top + 'px', width: p.nw + 'px', height: p.nh + 'px', transform: p.w < p.nw - 0.5 ? `scale(${p.w / p.nw})` : '' });
    }
    updateHeight();
    updateSelection();
  },
  // The calendar app: where the day's hour grid is on the page, so ink can be read as times.
  timeline(m) {
    const n = notes.get(m.note), d = n && n.drawings.get(m.drawing), doc = d && frameDoc(d);
    const tl = doc && doc.querySelector('.tl');
    if (!tl) { reply(m, null); return; }
    const r = pageRect(d, tl), perMinute = (+tl.dataset.ph * frameScale(d)) / 60, from = +tl.dataset.from;
    // Where each event's box is, so writing over one can rename it (the all-day ones too, above the hours).
    const items = {};
    for (const el of doc.querySelectorAll('[id]')) if (/^e\d+$/.test(el.id)) items[el.id] = pageRect(d, el);
    reply(m, { top: r.top, pxPerMinute: perMinute, from, to: from + Math.round((r.bottom - r.top) / perMinute), left: r.left, right: r.right, items });
  },
  // The model copies text to the clipboard. A browser may refuse unless the user has just done something (Ask was a while ago,
  // or the tab isn't focused): then a button in the toast copies it on a tap.
  async copy(m) {
    try {
      await navigator.clipboard.writeText(m.text);
      reply(m, 'copied');
      toast('Copied to the clipboard.', 2);
    } catch {
      reply(m, 'tap');
      copyToast(m.text);
    }
  },
  // The calendar app: the title of an event drawn on the day, typed, since a browser can't read handwriting. Skip leaves it out.
  title(m) {
    const dialog = $('eventTitle'), input = $('eventTitleInput');
    // Writing over an event renames it: the box says which, and starts from its title.
    $('eventTitleHeading').textContent = m.current ? 'Rename event' : 'New event';
    $('eventWhen').textContent = m.current
      ? `"${m.current}" (${m.when.replace('–', ' to ')}). Type its new title:`
      : 'From ' + m.when.replace('–', ' to ') + '. Type its title:';
    $('eventAdd').textContent = m.current ? 'Rename' : 'Add';
    input.value = m.current || '';
    let done = false;
    const finish = value => {
      if (done) return;
      done = true;
      dialog.onclose = null;
      if (dialog.open) dialog.close();
      reply(m, value);
    };
    $('eventAdd').onclick = () => finish(input.value.trim() || null);
    $('eventSkip').onclick = () => finish(null);
    input.onkeydown = e => { if (e.key === 'Enter') { e.preventDefault(); finish(input.value.trim() || null); } };
    dialog.onclose = () => finish(null);
    dialog.showModal();
    input.focus();
  },
  // The calendar app shows this day.
  day(m) {
    $('dayLabel').textContent = m.label;
    $('dayToday').disabled = m.today;
  },
  page(m) {
    inkSel = null;
    strokes.clear();
    for (const s of m.strokes) strokes.set(s.id, s);
    maxId = Math.max(maxId, m.maxId);
    updateHeight();
    scroller.scrollTop = 0;
    redraw();
  },
  move(m) {
    shiftInk(m.ids, m.dx, m.dy);
    updateHeight();
    redraw();
  },
  delete(m) {
    for (const id of m.ids) strokes.delete(id);
    redraw();
  },
  add(m) {
    for (const s of m.strokes) {
      strokes.set(s.id, s);
      maxId = Math.max(maxId, s.id);
    }
    updateHeight();
    redraw();
  },
  async measure(m) {
    try {
      if (document.fonts) await document.fonts.ready;
      const n = notes.get(m.note);
      if (!n) return reply(m, 1);
      n.el.style.width = m.width + 'px';
      n.el.textContent = m.text;
      const lines = Math.round(n.el.getBoundingClientRect().height / LINE);
      const aspects = {};
      for (const id of m.blocks || []) {
        const d = n.drawings.get(id);
        if (d) aspects[id] = await blockAspect(d, m.width);
      }
      reply(m, { lines, aspects });
    } catch (e) {
      fail(m);
    }
  },
  async snapshot(m) {
    try {
      reply(m, await makeSnapshot(m));
    } catch (e) {
      console.error(e);
      fail(m);
    }
  },
  toast: m => toast(m.message, m.seconds),
  state(m) {
    state = m;
    $('askLabel').textContent = calendarMode ? 'Add' : m.busy ? 'Stop' : 'Ask';
    $('spinner').hidden = !m.busy;
    $('askIcon').style.display = m.busy ? 'none' : '';
    $('ask').disabled = !m.canAsk;
  },
  visible(m) {
    const limit = scroller.scrollTop + scroller.clientHeight - 90;
    if (m.bottom > limit) scroller.scrollTo({ top: m.bottom - scroller.clientHeight + 90, behavior: 'smooth' });
  },
  conversations(m) {
    conversationState = m;
    renderConversations();
  },
  dev() { devMode = true; },
  reload() { location.reload(); },
  needKey: m => openSettings(m.provider || 'chatgpt'),
  // A typed note couldn't be sent: its words come back into the box.
  typed(m) {
    showTypeBar(true);
    const box = $('typeInput');
    box.value = box.value ? m.text + '\n' + box.value : m.text;
  },
};

// ---------- the picture Claude reads ----------

// The new ink on white, in its pen's colour (plain ink in black); with a context, what it was written over too: earlier writing
// faded (plain ink in grey), Claude's replies in blue.
// This is the same recipe as the Windows app's InkSnapshot, drawn here because the browser has the handwriting font.
async function makeSnapshot(m) {
  const fresh = m.ids.map(id => strokes.get(id)).filter(Boolean);
  const earlier = m.earlier.map(id => strokes.get(id)).filter(Boolean);
  const replies = m.replies.map(id => notes.get(id)).filter(Boolean);

  const rects = [];
  const grow = (l, t, r, b) => rects.push({ l, t, r, b });
  for (const s of [...earlier, ...fresh]) { const b = bounds(s); grow(b.left, b.top, b.right, b.bottom); }
  const ink = rects.reduce((a, r) => ({ l: Math.min(a.l, r.l), t: Math.min(a.t, r.t), r: Math.max(a.r, r.r), b: Math.max(a.b, r.b) }), { l: Infinity, t: Infinity, r: -Infinity, b: -Infinity });
  const parts = [];
  for (const n of replies) {
    if (n.text.length > 0) {
      const lines = wrap(n.text, textWidth());
      parts.push({ kind: 'text', lines, x: MARGIN_X, y: n.y + TEXT_NUDGE });
      grow(MARGIN_X, n.y + TEXT_NUDGE, MARGIN_X + textWidth(), n.y + TEXT_NUDGE + lines.length * LINE);
    }
    for (const d of n.drawings.values()) {
      parts.push({ kind: 'drawing', d, x: MARGIN_X, y: d.top });
      grow(MARGIN_X, d.top, MARGIN_X + d.w, d.top + d.h);
    }
  }
  const area = rects.reduce((a, r) => ({ l: Math.min(a.l, r.l), t: Math.min(a.t, r.t), r: Math.max(a.r, r.r), b: Math.max(a.b, r.b) }), { l: Infinity, t: Infinity, r: -Infinity, b: -Infinity });
  if (!isFinite(area.l)) throw new Error('nothing to draw');

  // Enlarge small writing so it reads clearly; keep the long side within the API's limit.
  const width = Math.max(1, area.r - area.l), height = Math.max(1, area.b - area.t), longSide = Math.max(width, height);
  const k = Math.min(Math.min(2.5, Math.max(1, 1400 / longSide)), 7000 / longSide);
  const PAD = 32;
  const canvas = document.createElement('canvas');
  canvas.width = Math.ceil(width * k) + 2 * PAD;
  canvas.height = Math.ceil(height * k) + 2 * PAD;
  const c = canvas.getContext('2d');
  c.fillStyle = '#fff';
  c.fillRect(0, 0, canvas.width, canvas.height);
  c.setTransform(k, 0, 0, k, PAD - area.l * k, PAD - area.t * k);

  for (const p of parts) {
    if (p.kind === 'text') {
      c.font = `${FONT_PX}px ${HAND}`;
      c.fillStyle = '#2C4FC4';
      c.textBaseline = 'middle';
      p.lines.forEach((line, i) => c.fillText(line, p.x, p.y + i * LINE + LINE / 2));
    } else {
      await paintBlock(c, p.d, p.x, p.y);
    }
  }
  for (const s of inkOrder(earlier)) paintInk(c, s, snapshotColor(s, true));
  for (const s of inkOrder(fresh)) paintInk(c, s, snapshotColor(s, false));
  return canvas.toDataURL('image/png').split(',')[1];
}

// A block in the picture, as it is now (edits included), in the light ink, drawn as an image so it looks as it does on the page. A
// layout is its document in a foreignObject; a picture is the SVG itself. A browser that won't let a page read back such a picture
// gets the block's text in a box instead.
async function paintBlock(c, d, x, y) {
  try {
    let svg;
    if (d.kind === 'layout') {
      // The snapshot is drawn on white: the palette's light colours, whatever the theme.
      const parsed = new DOMParser().parseFromString(inked(d.doc, '#2C4FC4').replace(/prefers-color-scheme:\s*dark/g, 'prefers-color-scheme: none'), 'text/html');
      parsed.querySelectorAll('meta').forEach(e => e.remove());
      const xhtml = new XMLSerializer().serializeToString(parsed.documentElement);
      svg = `<svg xmlns="http://www.w3.org/2000/svg" width="${d.nw}" height="${d.nh}"><foreignObject x="0" y="0" width="100%" height="100%">${xhtml}</foreignObject></svg>`;
    } else {
      const root = d.el.contentDocument && d.el.contentDocument.querySelector('svg');
      if (!root) throw new Error('not shown');
      const size = root.getBoundingClientRect(), copy = root.cloneNode(true);
      copy.setAttribute('xmlns', 'http://www.w3.org/2000/svg');
      copy.setAttribute('width', size.width);
      copy.setAttribute('height', size.height);
      if (!copy.hasAttribute('viewBox')) copy.setAttribute('viewBox', `0 0 ${size.width} ${size.height}`);
      copy.setAttribute('style', `color:#2C4FC4;overflow:visible;font-family:${HAND.replace(/"/g, "'")}`);
      svg = new XMLSerializer().serializeToString(copy);
    }
    const img = await loadImage('data:image/svg+xml;charset=utf-8,' + encodeURIComponent(svg));
    const probe = document.createElement('canvas');
    probe.width = probe.height = 1;
    probe.getContext('2d').drawImage(img, 0, 0, 1, 1);
    probe.toDataURL(); // throws where the picture would spoil the snapshot
    c.drawImage(img, x, y, d.w, d.h);
  } catch (e) {
    c.strokeStyle = '#2C4FC4';
    c.lineWidth = 1.5;
    c.strokeRect(x, y, d.w, d.h);
    c.font = `20px ${HAND}`;
    c.fillStyle = '#2C4FC4';
    c.textBaseline = 'top';
    wrap(d.text, d.w - 16).forEach((line, i) => { if (i * 28 + 36 < d.h) c.fillText(line, x + 8, y + 8 + i * 28); });
  }
}

const loadImage = url => new Promise((resolve, reject) => {
  const img = new Image();
  img.onload = () => resolve(img);
  img.onerror = () => reject(new Error('a drawing could not be loaded'));
  img.src = url;
});

// Breaks text into lines of at most maxWidth, the way the page wraps it.
function wrap(text, maxWidth) {
  const c = document.createElement('canvas').getContext('2d');
  c.font = `${FONT_PX}px ${HAND}`;
  const lines = [];
  for (const paragraph of text.split('\n')) {
    let line = '';
    for (const word of paragraph.split(' ')) {
      const trial = line ? line + ' ' + word : word;
      if (line && c.measureText(trial).width > maxWidth) {
        lines.push(line);
        line = word;
      } else {
        line = trial;
      }
    }
    lines.push(line);
  }
  return lines;
}

// ---------- toolbar ----------

let toastTimer = 0;
function toast(message, seconds = 3.5) {
  const box = $('toast');
  box.textContent = message;
  box.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { box.hidden = true; }, seconds * 1000);
}

// A toast with a Copy button, for text the browser wouldn't let the page copy on its own.
function copyToast(text) {
  toast('The answer has text for your clipboard. ', 30);
  const button = document.createElement('button');
  button.className = 'toastCopy';
  button.textContent = 'Copy';
  button.onclick = async () => {
    try {
      await navigator.clipboard.writeText(text);
      toast('Copied to the clipboard.', 2);
    } catch {
      toast("The browser wouldn't let the page copy to the clipboard.");
    }
  };
  $('toast').append(button);
}

function setErasing(on) {
  erasing = on;
  $('eraser').classList.toggle('on', on);
  inkCanvas.style.cursor = on ? 'cell' : 'crosshair';
  renderPens();
}
$('eraser').onclick = () => { closePenPicker(); setErasing(true); };

// ---------- the pens ----------

// Three pens and a highlighter sit in the tray. Tap one to write with it; tap the one in use again to change its colour and
// width (a highlighter only its colour). They are remembered in this browser.
const DEFAULT_PENS = [{ pen: 'ink' }, { pen: 'red' }, { pen: 'purple' }, { hl: true, pen: 'yellow' }];
const PEN_ICON = 'M12 20h9M16.5 3.5a2.1 2.1 0 0 1 3 3L7 19l-4 1 1-4z';
const HL_ICON = 'm9 11-6 6v3h9l3-3M22 12l-4.6 4.6a2 2 0 0 1-2.8 0l-5.2-5.2a2 2 0 0 1 0-2.8L14 4';
const COLOR_NAMES = { ink: 'Ink', red: 'Red', green: 'Green', purple: 'Purple', orange: 'Orange', yellow: 'Yellow', pink: 'Pink' };
const SIZE_NAMES = { fine: 'Fine', regular: 'Regular', bold: 'Bold', marker: 'Marker' };

// A stroke's pen as it is sent and saved: only what isn't the default (plain ink, regular width), and only what there is.
function penOf(x) {
  const out = {}, table = x.hl ? HL_COLORS : PEN_COLORS;
  if (x.hl) out.hl = true;
  if (x.pen && Object.hasOwn(table, x.pen) && !(x.pen === 'ink' && !x.hl)) out.pen = x.pen;
  else if (x.hl) out.pen = 'yellow';
  if (!x.hl && typeof x.w === 'number' && isFinite(x.w) && x.w >= 0.5 && x.w <= 20 && x.w !== PEN) out.w = x.w;
  return out;
}
let pens = (() => {
  try {
    const saved = JSON.parse(localStorage.getItem('longhand.pens'));
    if (Array.isArray(saved) && saved.length === DEFAULT_PENS.length) return saved.map((p, i) => (!!p?.hl === !!DEFAULT_PENS[i].hl ? penOf(p) : penOf(DEFAULT_PENS[i])));
  } catch { }
  return DEFAULT_PENS.map(penOf);
})();
let penIndex = (() => { try { return Math.min(pens.length - 1, Math.max(0, +localStorage.getItem('longhand.pen') || 0)); } catch { return 0; } })();
function savePens() {
  try { localStorage.setItem('longhand.pens', JSON.stringify(pens)); localStorage.setItem('longhand.pen', String(penIndex)); } catch { }
}
const sizeOf = p => SIZES.reduce((a, b) => (Math.abs(b[1] - strokeWidth(p)) < Math.abs(a[1] - strokeWidth(p)) ? b : a))[0];
const penLabel = p => `${COLOR_NAMES[p.pen || 'ink']} ${p.hl ? 'highlighter' : 'pen, ' + SIZE_NAMES[sizeOf(p)].toLowerCase()}`;

function svgIcon(path, color) {
  const ns = 'http://www.w3.org/2000/svg', svg = document.createElementNS(ns, 'svg'), el = document.createElementNS(ns, 'path');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('aria-hidden', 'true');
  svg.style.stroke = color;
  el.setAttribute('d', path);
  svg.append(el);
  return svg;
}
function renderPens() {
  const box = $('pens');
  box.replaceChildren();
  pens.forEach((p, i) => {
    const b = document.createElement('button'), on = i === penIndex && !erasing, color = strokeColor(p);
    b.className = 'tool penSlot' + (on ? ' on' : '');
    b.title = penLabel(p) + (on ? '. Tap again to change it.' : '');
    b.setAttribute('aria-label', penLabel(p));
    b.setAttribute('aria-pressed', on);
    b.append(svgIcon(p.hl ? HL_ICON : PEN_ICON, p.hl ? (dark() ? '#E6C84A' : '#9C7F00') : color));
    const bar = document.createElement('span');
    bar.className = 'bar';
    bar.style.background = color;
    bar.style.height = Math.max(2, Math.round(p.hl ? 6 : strokeWidth(p))) + 'px';
    b.append(bar);
    b.onclick = () => {
      if (on) { $('penPicker').hidden ? openPenPicker() : closePenPicker(); return; }
      penIndex = i;
      savePens();
      closePenPicker();
      setErasing(false);
    };
    box.append(b);
  });
}
function openPenPicker() {
  const picker = $('penPicker'), p = pens[penIndex];
  const choice = (cls, on, label, onclick) => {
    const b = document.createElement('button');
    b.type = 'button';
    b.className = cls + (on ? ' on' : '');
    b.title = label;
    b.setAttribute('aria-label', label);
    b.setAttribute('aria-pressed', on);
    b.onclick = () => { onclick(); savePens(); renderPens(); openPenPicker(); };
    return b;
  };
  const colors = document.createElement('div');
  colors.className = 'row';
  for (const name of Object.keys(p.hl ? HL_COLORS : PEN_COLORS)) {
    const b = choice('swatch', (p.pen || 'ink') === name, COLOR_NAMES[name], () => { pens[penIndex] = penOf({ ...p, pen: name }); });
    b.style.background = b.style.color = strokeColor({ pen: name, hl: p.hl });
    colors.append(b);
  }
  const rows = [colors];
  if (!p.hl) {
    const sizes = document.createElement('div');
    sizes.className = 'row';
    for (const [name, w] of SIZES) {
      const b = choice('size', sizeOf(p) === name, SIZE_NAMES[name], () => { pens[penIndex] = penOf({ ...p, w }); });
      const dot = document.createElement('span');
      dot.style.width = dot.style.height = w * 3 + 'px';
      dot.style.background = strokeColor(p);
      b.append(dot);
      sizes.append(b);
    }
    rows.push(sizes);
  }
  picker.replaceChildren(...rows);
  picker.setAttribute('aria-label', penLabel(p));
  picker.hidden = false;
  const slot = $('pens').children[penIndex].getBoundingClientRect(), tray = $('tray').getBoundingClientRect();
  picker.style.left = Math.max(8, Math.min(innerWidth - picker.offsetWidth - 8, slot.left + slot.width / 2 - picker.offsetWidth / 2)) + 'px';
  picker.style.bottom = (innerHeight - tray.top + 8) + 'px';
}
function closePenPicker() { $('penPicker').hidden = true; }
document.addEventListener('pointerdown', e => { if (!e.target.closest?.('#penPicker, #pens')) closePenPicker(); }, true);
renderPens();

$('undo').onclick = () => send({ t: 'undo' });
$('touch').onclick = () => {
  touchWrite = !touchWrite;
  $('touch').classList.toggle('on', touchWrite);
  toast(touchWrite ? 'Finger writing is on. Scroll with the mouse wheel.' : 'Fingers scroll the page again. Write with a pen or mouse.');
};
$('ask').onclick = () => send({ t: 'ask' });

// ---------- saving the page as a PDF ----------

// The browser makes the PDF: the button opens its print dialog, where "Save as PDF" is one of the printers (Ctrl+P does the same).
// The ink canvas only ever holds what is in view, so for printing the whole page's ink is drawn again as one SVG over the sheet,
// in vectors. The paper is as wide as the sheet and an A4 page tall, cut on a rule, so the page prints as it looks on the screen,
// in the theme it is shown in; the tray, the contents and the dialogs stay off the paper.
let printing = null;

function inkSvg(height) {
  const NS = 'http://www.w3.org/2000/svg', svg = document.createElementNS(NS, 'svg');
  svg.id = 'printInk';
  svg.setAttribute('width', sheetWidth);
  svg.setAttribute('height', height);
  svg.setAttribute('viewBox', `0 0 ${sheetWidth} ${height}`);
  for (const s of inkOrder([...strokes.values()])) {
    const pts = s.pts, at = p => `${p[0]} ${p[1]}`;
    let d = 'M' + at(pts[0]);
    if (pts.length === 1) d += `L${pts[0][0] + 0.01} ${pts[0][1]}`;
    for (let i = 1; i < pts.length - 1; i++) d += `Q${at(pts[i])} ${(pts[i][0] + pts[i + 1][0]) / 2} ${(pts[i][1] + pts[i + 1][1]) / 2}`;
    if (pts.length > 1) d += 'L' + at(pts[pts.length - 1]);
    const path = document.createElementNS(NS, 'path');
    path.setAttribute('d', d);
    path.setAttribute('stroke', strokeColor(s));
    path.setAttribute('stroke-width', strokeWidth(s));
    if (s.hl) path.setAttribute('stroke-opacity', HL_ALPHA);
    svg.append(path);
  }
  return svg;
}

function preparePrint() {
  if (printing) return;
  const pageHeight = Math.max(LINE, Math.round(sheetWidth * Math.SQRT2 / LINE) * LINE);
  const height = Math.max(1, Math.ceil((contentBottom() + LINE / 2) / pageHeight)) * pageHeight;
  const style = document.createElement('style');
  style.textContent = `@page { size: ${sheetWidth}px ${pageHeight}px; margin: 0; }
@media print { #sheet { width: ${sheetWidth}px !important; height: ${height}px !important; } }`;
  const svg = inkSvg(height);
  document.head.append(style);
  sheet.append(svg);
  // The title the browser suggests for the file.
  const name = !calendarMode && (conversationState?.name || conversationState?.auto);
  printing = { style, svg, title: document.title };
  if (name) document.title = name;
}

function finishPrint() {
  if (!printing) return;
  printing.style.remove();
  printing.svg.remove();
  document.title = printing.title;
  printing = null;
}

addEventListener('beforeprint', preparePrint);
addEventListener('afterprint', finishPrint);
$('exportPdf').onclick = () => {
  preparePrint();
  window.print();
  // Some browsers return from print() before the dialog closes; afterprint puts the page back then.
};

// ---------- typing ----------

function showTypeBar(on) {
  $('typebar').hidden = !on;
  document.body.classList.toggle('typing', on);
  $('keyboard').classList.toggle('on', on);
  if (on) $('typeInput').focus();
}

function sendTyped() {
  const box = $('typeInput'), text = box.value.trim();
  if (!text) return;
  send({ t: 'type', text });
  box.value = '';
}

$('keyboard').onclick = () => showTypeBar($('typebar').hidden);
$('typeSend').onclick = sendTyped;
$('typeInput').addEventListener('keydown', e => {
  if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); sendTyped(); }
  else if (e.key === 'Escape') showTypeBar(false);
});
document.addEventListener('keydown', e => {
  if (e.target.closest && e.target.closest('dialog, input, textarea')) return;
  if ((e.ctrlKey || e.metaKey) && e.key === 'z') { e.preventDefault(); send({ t: 'undo' }); }
  else if (selection && (e.key === 'Delete' || e.key === 'Backspace')) { e.preventDefault(); deleteSelection(); }
  else if (inkSel && (e.key === 'Delete' || e.key === 'Backspace')) { e.preventDefault(); deleteInk(); }
  else if (e.key === 'Escape' && !$('penPicker').hidden) closePenPicker();
  else if (inkSel && e.key === 'Escape') clearInk();
  else if (selection && e.key === 'Escape') clearSelection();
  else if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); send({ t: 'ask' }); }
  else if (calendarMode && !selection && e.altKey && (e.key === 'ArrowLeft' || e.key === 'ArrowRight')) { e.preventDefault(); send({ t: 'day', delta: e.key === 'ArrowLeft' ? -1 : 1 }); }
});

// ---------- the contents (conversations) ----------

// Every page of the notebook is a conversation. The server sends them as rows in order with how deep each sits (outline), the
// archived ones the same way (archive), and the path down to the open page.
let conversationState = { current: null, items: [], outline: [], archive: [], path: [] }, armedDelete = null, renaming = null, showArchived = false;

const icon = d => `<svg viewBox="0 0 24 24"><path d="${d}"/></svg>`;
const archiveIcon = '<svg viewBox="0 0 24 24"><rect x="2" y="3" width="20" height="5" rx="1"/><path d="M4 8v11a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8M10 12h4"/></svg>';
const unarchiveIcon = '<svg viewBox="0 0 24 24"><rect x="2" y="3" width="20" height="5" rx="1"/><path d="M4 8v11a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8M12 18v-6M9 15l3-3 3 3"/></svg>';

function when(iso) {
  const d = new Date(iso), now = new Date();
  return d.toDateString() === now.toDateString()
    ? d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
    : d.toLocaleDateString([], { day: 'numeric', month: 'short' });
}

// Docked beside the page when the window is wide enough; otherwise over it, folded again once a page is picked.
const wide = matchMedia('(min-width: 900px)');
const remembered = () => { try { return localStorage.getItem('longhand.contents'); } catch { return null; } };
let contentsOpen = !calendarMode && wide.matches && remembered() !== 'folded';

function showContents(open, remember = true) {
  contentsOpen = open && !calendarMode;
  if (remember && wide.matches) { try { localStorage.setItem('longhand.contents', contentsOpen ? 'open' : 'folded'); } catch { } }
  if (!contentsOpen) { armedDelete = renaming = null; showArchived = false; }
  placeContents();
  if (contentsOpen) renderConversations();
}

// Which side the contents sit on: the left unless moved, remembered by this browser.
let sideRight = (() => { try { return localStorage.getItem('longhand.contentsSide') === 'right'; } catch { return false; } })();

function placeContents() {
  const docked = contentsOpen && wide.matches;
  const right = sideRight;
  if (document.body.classList.contains('right') !== right) {
    document.body.classList.toggle('right', right);
    $('swapSide').title = $('swapSide').ariaLabel = right ? 'Move the contents to the left' : 'Move the contents to the right';
    if (docked && layout()) send({ t: 'width', width: sheetWidth });
  }
  $('contents').hidden = !contentsOpen;
  $('pullTab').hidden = calendarMode;
  document.body.classList.toggle('open', contentsOpen);
  $('pullTab').title = $('pullTab').ariaLabel = contentsOpen ? 'Fold the contents away' : 'Show the contents';
  $('scrim').hidden = !contentsOpen || wide.matches;
  if (document.body.classList.contains('docked') !== docked) {
    document.body.classList.toggle('docked', docked);
    if (layout()) send({ t: 'width', width: sheetWidth });
  }
}

function openPage(id) {
  if (!wide.matches) showContents(false, false);
  send({ t: 'open', id });
}

function renderConversations() {
  renderCrumbs();
  if (!contentsOpen) return;
  const list = $('conversationList');
  list.textContent = '';
  if (showArchived && conversationState.archive.length === 0) showArchived = false;
  $('contentsTitle').textContent = showArchived ? 'ARCHIVED' : 'CONTENTS';
  $('archiveBack').hidden = !showArchived;
  $('newConversation').hidden = showArchived;
  const rows = showArchived ? conversationState.archive : conversationState.outline;
  for (const c of rows) list.append(entry(c));
  const archivedRoots = conversationState.archive.filter(c => c.depth === 0).length;
  $('archivedToggle').hidden = showArchived || archivedRoots === 0;
  $('archivedToggle').textContent = `Archived (${archivedRoots})`;
}

function entry(c) {
  const row = document.createElement('div');
  row.className = 'entry' + (c.id === conversationState.current ? ' current' : '') + (armedDelete === c.id ? ' armed' : '');
  row.style.setProperty('--depth', c.depth);
  row.dataset.id = c.id;
  row.dataset.depth = c.depth;
  row.setAttribute('role', 'treeitem');
  if (c.kids > 0) row.setAttribute('aria-expanded', String(!c.collapsed));

  const fold = button('', c.collapsed ? 'Show the pages under it' : 'Fold the pages under it', () => send({ t: 'fold', id: c.id, collapsed: !c.collapsed }));
  fold.className = 'fold' + (c.collapsed ? ' closed' : '');
  fold.innerHTML = icon('m6 9 6 6 6-6');
  fold.disabled = c.kids === 0;
  row.append(fold);

  if (renaming === c.id) {
    const input = document.createElement('input');
    input.value = c.title; input.maxLength = 80; input.placeholder = 'Name (empty for the automatic one)';
    const commit = () => { if (renaming !== c.id) return; renaming = null; send({ t: 'rename', id: c.id, name: input.value }); renderConversations(); };
    input.onkeydown = e => {
      if (e.key === 'Enter') commit();
      else if (e.key === 'Escape') { renaming = null; renderConversations(); }
    };
    input.onblur = commit;
    row.append(input);
    setTimeout(() => { input.focus(); input.select(); });
    return row;
  }

  const open = document.createElement('button');
  open.className = 'open';
  open.innerHTML = '<span class="t"></span>';
  open.firstChild.textContent = c.title;
  open.title = c.title;
  open.onclick = () => { if (dragJustEnded) return; armedDelete = null; openPage(c.id); };
  row.append(open);

  const meta = document.createElement('span');
  meta.className = 'when';
  meta.textContent = c.collapsed && c.kids > 0 ? `${c.kids} more` : when(c.updated);
  row.append(meta);

  const acts = document.createElement('span');
  acts.className = 'acts';
  const act = (svg, title, onclick) => { const b = button('', title, onclick); b.innerHTML = svg; return b; };
  const rename = act(icon('M12 20h9M16.5 3.5a2.1 2.1 0 0 1 3 3L7 19l-4 1 1-4z'), 'Rename', () => { renaming = c.id; armedDelete = null; renderConversations(); });
  if (!showArchived) {
    acts.append(
      act(icon('M12 5v14M5 12h14'), 'A new page under this one', () => { if (!wide.matches) showContents(false, false); send({ t: 'new', parent: c.id }); }),
      rename,
      act(archiveIcon, c.kids > 0 ? 'Archive, with the pages under it' : 'Archive (it stays under Archived)', () => { armedDelete = null; send({ t: 'archive', id: c.id, archived: true }); }));
  } else {
    const armed = armedDelete === c.id;
    const del = button(armed ? 'Delete?' : '', armed ? 'Tap again to delete this page for good' + (c.kids ? ', with the pages under it' : '') : 'Delete for good', () => {
      if (!armed) { armedDelete = c.id; renderConversations(); return; }
      armedDelete = null;
      send({ t: 'delete', id: c.id });
    });
    if (armed) del.className = 'armed';
    else del.innerHTML = icon('M3 6h18M8 6V4h8v2M19 6l-1 14H6L5 6');
    // Only a page archived itself comes back; one under it goes with it.
    if (c.depth === 0) acts.append(act(unarchiveIcon, 'Back to the contents', () => { armedDelete = null; send({ t: 'archive', id: c.id, archived: false }); }));
    acts.append(rename, del);
  }
  row.append(acts);
  return row;
}

function button(label, title, onclick) {
  const b = document.createElement('button');
  b.textContent = label; b.title = title; b.onclick = onclick;
  return b;
}

// The title box at the top of the page: what you type there names the page (sent when you're done, or after a pause). Left
// empty, the automatic title from the first thing the model heard shows in grey.
let titleTimer = 0, titleFor = null;
function renderTitle() {
  const box = $('pageTitle');
  box.hidden = false;
  document.body.classList.add('notebook');
  box.placeholder = conversationState.auto || 'Title';
  if (document.activeElement === box && titleFor === conversationState.current) return;
  titleFor = conversationState.current;
  box.value = conversationState.name || '';
}
function saveTitle() {
  clearTimeout(titleTimer);
  const box = $('pageTitle');
  if (!titleFor || box.value.trim() === (conversationState.name || '').trim()) return;
  send({ t: 'rename', id: titleFor, name: box.value });
}
$('pageTitle').addEventListener('input', () => { clearTimeout(titleTimer); titleTimer = setTimeout(saveTitle, 700); });
$('pageTitle').addEventListener('blur', saveTitle);
$('pageTitle').addEventListener('keydown', e => {
  if (e.key === 'Enter') { e.preventDefault(); $('pageTitle').blur(); }
  else if (e.key === 'Escape') { $('pageTitle').value = conversationState.name || ''; clearTimeout(titleTimer); $('pageTitle').blur(); }
});

// The header of the page says where it is; the pages above it can be tapped.
function renderCrumbs() {
  if (calendarMode) return;
  renderTitle();
  const crumbs = $('crumbs'), path = conversationState.path || [];
  crumbs.textContent = '';
  // Only the pages above this one: its own name is in the title box below.
  const nested = path.length > 1;
  crumbs.hidden = !nested;
  if (!nested) return;
  path.slice(0, -1).forEach((p, i) => {
    if (i > 0) { const sep = document.createElement('span'); sep.className = 'sep'; sep.textContent = '›'; crumbs.append(sep); }
    crumbs.append(button(p.title, 'Open ' + p.title, () => openPage(p.id)));
  });
  const sep = document.createElement('span'); sep.className = 'sep'; sep.textContent = '›'; crumbs.append(sep);
}

// Dragging a page in the contents: onto the top or bottom of another to go before or after it, onto its middle to go under it,
// below the last to go to the end. A mouse or pen drags at once; a finger after holding still a moment (otherwise it scrolls).
let drag = null, dragJustEnded = false;
$('conversationList').addEventListener('pointerdown', e => {
  const row = e.target.closest('.entry');
  if (!row || showArchived || !e.target.closest('.open') || e.button > 0) return;
  drag = { id: row.dataset.id, row, x: e.clientX, y: e.clientY, pointer: e.pointerId, live: false, touch: e.pointerType === 'touch' };
  if (drag.touch) drag.timer = setTimeout(() => { if (drag && !drag.live) startDrag(); }, 450);
});
function startDrag() {
  drag.live = true;
  try { $('conversationList').setPointerCapture(drag.pointer); } catch { }
  // The page and everything under it move together, so none of those can be where it lands.
  const rows = [...$('conversationList').querySelectorAll('.entry')], from = rows.indexOf(drag.row), depth = +drag.row.dataset.depth;
  drag.inside = new Set([drag.id]);
  for (let i = from + 1; i < rows.length && +rows[i].dataset.depth > depth; i++) drag.inside.add(rows[i].dataset.id);
  for (const r of rows) if (drag.inside.has(r.dataset.id)) r.classList.add('dragging');
}
function clearDrop() {
  for (const r of document.querySelectorAll('.drop-before, .drop-after, .drop-inside')) r.classList.remove('drop-before', 'drop-after', 'drop-inside');
  $('conversationList').classList.remove('drop-end');
}
$('conversationList').addEventListener('pointermove', e => {
  if (!drag || e.pointerId !== drag.pointer) return;
  const moved = Math.hypot(e.clientX - drag.x, e.clientY - drag.y);
  if (!drag.live) {
    if (drag.touch) { if (moved > 8) { clearTimeout(drag.timer); drag = null; } return; }
    if (moved < 6) return;
    startDrag();
  }
  e.preventDefault();
  clearDrop();
  drag.target = undefined;
  const under = document.elementFromPoint(e.clientX, e.clientY);
  const row = under?.closest?.('.entry');
  if (row && row.dataset.id && !drag.inside.has(row.dataset.id)) {
    const r = row.getBoundingClientRect(), f = (e.clientY - r.top) / r.height;
    const place = f < .28 ? 'before' : f > .72 ? 'after' : 'inside';
    row.classList.add('drop-' + place);
    drag.target = { target: row.dataset.id, place };
  } else if (under && (under === $('conversationList') || under.closest('#newConversation'))) {
    $('conversationList').classList.add('drop-end');
    drag.target = { target: null, place: 'inside' };
  }
  // Near the top or bottom of the list, it scrolls.
  const box = $('conversationList').getBoundingClientRect();
  if (e.clientY < box.top + 24) $('conversationList').scrollTop -= 8;
  else if (e.clientY > box.bottom - 24) $('conversationList').scrollTop += 8;
});
function endDrag(e, drop) {
  if (!drag || e.pointerId !== drag.pointer) return;
  clearTimeout(drag.timer);
  const was = drag;
  drag = null;
  clearDrop();
  if (!was.live) return;
  for (const r of document.querySelectorAll('.entry.dragging')) r.classList.remove('dragging');
  dragJustEnded = true;
  setTimeout(() => { dragJustEnded = false; });
  if (drop && was.target) send({ t: 'move', id: was.id, target: was.target.target, place: was.target.place });
}
$('conversationList').addEventListener('pointerup', e => endDrag(e, true));
$('conversationList').addEventListener('pointercancel', e => endDrag(e, false));
// Once a finger has picked a page up, moving it drags instead of scrolling the list.
$('conversationList').addEventListener('touchmove', e => { if (drag?.live) e.preventDefault(); }, { passive: false });
// A held finger shouldn't bring up the browser's menu.
$('conversationList').addEventListener('contextmenu', e => { if (e.target.closest('.entry')) e.preventDefault(); });

// The pull tab: a tap opens or folds the contents; pulling it sideways sets how wide they are (and opens them). The width is kept.
const PANEL_MIN = 200, PANEL_DEFAULT = 300;
const panelMax = () => Math.max(PANEL_MIN, Math.min(640, innerWidth * 0.6));
let panelWidth = (() => { try { return +localStorage.getItem('longhand.contentsWidth') || PANEL_DEFAULT; } catch { return PANEL_DEFAULT; } })();
function setPanelWidth(w) {
  panelWidth = Math.round(Math.max(PANEL_MIN, Math.min(panelMax(), w)));
  document.documentElement.style.setProperty('--panel', panelWidth + 'px');
}
setPanelWidth(panelWidth);
let tabPull = null, pulledAt = -Infinity; // when a pull last ended: the click right after it is not a tap (none yet, so a tap just after loading counts)
$('pullTab').addEventListener('click', () => { if (performance.now() - pulledAt > 120) showContents(!contentsOpen); });
$('pullTab').addEventListener('pointerdown', e => {
  if (e.button > 0) return;
  tabPull = { id: e.pointerId, x: e.clientX, moved: false, from: contentsOpen ? panelWidth : 0 };
  $('pullTab').setPointerCapture(e.pointerId);
  e.preventDefault();
});
$('pullTab').addEventListener('pointermove', e => {
  if (!tabPull || e.pointerId !== tabPull.id) return;
  if (!tabPull.moved && Math.abs(e.clientX - tabPull.x) < 6) return;
  if (!tabPull.moved) {
    tabPull.moved = true;
    document.body.classList.add('resizing');
    if (!contentsOpen) showContents(true);
  }
  // The edge follows the pointer, wherever on the tab it was taken.
  setPanelWidth(tabPull.from + (sideRight ? tabPull.x - e.clientX : e.clientX - tabPull.x));
  if (!tabPull.frame) tabPull.frame = requestAnimationFrame(() => { tabPull && (tabPull.frame = 0); layout(); });
});
function endPull(e) {
  if (!tabPull || e.pointerId !== tabPull.id) return;
  const was = tabPull;
  tabPull = null;
  document.body.classList.remove('resizing');
  if (!was.moved) return; // a tap: the click that follows opens or folds them
  pulledAt = performance.now();
  try { localStorage.setItem('longhand.contentsWidth', String(panelWidth)); } catch { }
  if (layout()) send({ t: 'width', width: sheetWidth });
}
$('pullTab').addEventListener('pointerup', endPull);
$('pullTab').addEventListener('pointercancel', endPull);
addEventListener('resize', () => setPanelWidth(panelWidth));
$('swapSide').onclick = () => {
  sideRight = !sideRight;
  try { localStorage.setItem('longhand.contentsSide', sideRight ? 'right' : 'left'); } catch { }
  placeContents();
};
$('scrim').onclick = () => showContents(false, false);
$('archivedToggle').onclick = () => { showArchived = true; armedDelete = renaming = null; renderConversations(); };
$('archiveBack').onclick = () => { showArchived = false; armedDelete = renaming = null; renderConversations(); };
$('newConversation').onclick = () => { if (!wide.matches) showContents(false, false); send({ t: 'new' }); };
wide.addEventListener('change', () => {
  // Going narrow puts the contents away (it would cover the page); going wide brings back what was chosen there.
  contentsOpen = !calendarMode && (wide.matches ? remembered() !== 'folded' : false);
  placeContents();
  if (contentsOpen) renderConversations();
});
document.addEventListener('keydown', e => {
  if (e.key === 'Escape' && contentsOpen && !wide.matches && !e.target.closest?.('input, textarea, dialog')) showContents(false, false);
});

// ---------- settings and symbols ----------

const api = async (method, path, body) => {
  const r = await fetch(path, { method, headers: { 'X-Longhand': '1', 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) });
  const data = r.headers.get('content-type')?.includes('json') ? await r.json() : null;
  if (!r.ok) throw new Error(data?.error || 'The server said no.');
  return data;
};

// needKey: 'chatgpt' or 'mistral' when an answer needs that sign-in (the dialog says so and puts the cursor there).
async function openSettings(needKey) {
  const s = await (await fetch('/api/settings')).json();
  $('keyInput').value = '';
  $('keyInput').placeholder = s.hasSignIn ? 'Signed in. Paste a new auth.json to replace it.' : '{"tokens":{"access_token":"…","refresh_token":"…","account_id":"…"}}';
  $('keyNote').textContent = s.signInSource === 'environment' ? 'The sign-in comes from the LONGHAND_CODEX_SIGNIN environment variable of the server; one pasted here is used instead.' : needKey === 'chatgpt' ? 'Sign in with ChatGPT to get answers.' : '';
  $('removeKey').hidden = s.signInSource !== 'saved';
  $('mistralKeyInput').value = '';
  $('mistralKeyInput').placeholder = s.hasMistralKey ? 'A key is saved. Type a new one to replace it.' : 'Your key from console.mistral.ai';
  $('mistralKeyNote').textContent = s.mistralKeySource === 'environment' ? 'The key comes from the LONGHAND_MISTRAL_API_KEY environment variable of the server; one typed here is used instead.' : needKey === 'mistral' ? 'Add your Mistral API key to get answers from Mistral.' : '';
  $('removeMistralKey').hidden = s.mistralKeySource !== 'saved';
  $('version').textContent = 'Longhand version ' + s.version;
  const select = $('modelSelect');
  select.textContent = '';
  // The model belongs to the open conversation; the server says which it is with the conversation list.
  const current = conversationState?.model || s.model;
  // Grouped by who answers, since each needs its own sign-in.
  const groups = { chatgpt: 'OpenAI, with your ChatGPT sign-in', mistral: 'Mistral, with your API key' };
  for (const [provider, label] of Object.entries(groups)) {
    const group = document.createElement('optgroup');
    group.label = label;
    for (const m of s.models.filter(m => (m.provider || 'chatgpt') === provider)) group.append(new Option(m.label, m.id, false, m.id === current));
    if (group.children.length) select.append(group);
  }
  resetSymbolForm();
  await loadSymbols();
  if (!$('settings').open) $('settings').showModal();
  if (needKey) $(needKey === 'mistral' ? 'mistralKeyInput' : 'keyInput').focus();
}
$('settingsButton').onclick = () => openSettings(false);
$('settingsClose').onclick = () => $('settings').close();
$('removeKey').onclick = async () => { await api('PUT', '/api/settings', { signOut: true }); $('settings').close(); toast('Signed out.'); };
$('removeMistralKey').onclick = async () => { await api('PUT', '/api/settings', { removeMistralKey: true }); $('settings').close(); toast('The Mistral key is removed.'); };
$('settingsSave').onclick = async () => {
  const key = $('keyInput').value.trim(), mistralKey = $('mistralKeyInput').value.trim();
  try {
    if (key) await api('PUT', '/api/settings', { signIn: key });
    if (mistralKey) await api('PUT', '/api/settings', { mistralKey });
    const model = $('modelSelect').value;
    if (model && model !== conversationState?.model) send({ t: 'model', id: model });
    $('settings').close();
    if (key || mistralKey) toast(key && mistralKey ? 'Signed in with ChatGPT, and the Mistral key is saved.' : key ? 'Signed in with ChatGPT.' : 'The Mistral key is saved.');
  } catch (e) { toast(e.message); }
};

let symbols = [], editingSymbol = null, armedSymbol = null, removeDrawing = false;
const pad = $('pad'), padCtx = pad.getContext('2d');
let padStrokes = [], padActive = null;

function drawPad() {
  padCtx.clearRect(0, 0, pad.width, pad.height);
  for (const pts of padStrokes) paintStroke(padCtx, pts, inkColor());
}
function padPoint(e) {
  const r = pad.getBoundingClientRect();
  return [(e.clientX - r.left) * pad.width / r.width, (e.clientY - r.top) * pad.height / r.height];
}
pad.onpointerdown = e => { pad.setPointerCapture(e.pointerId); padActive = [padPoint(e)]; padStrokes.push(padActive); drawPad(); e.preventDefault(); };
pad.onpointermove = e => { if (padActive) { padActive.push(padPoint(e)); drawPad(); } };
pad.onpointerup = pad.onpointercancel = () => { padActive = null; };

// The drawing is saved as black ink on white, cropped to the ink, so it reads the same however it was drawn.
function padPng() {
  let l = Infinity, t = Infinity, r = -Infinity, b = -Infinity;
  for (const pts of padStrokes) for (const [x, y] of pts) { l = Math.min(l, x); r = Math.max(r, x); t = Math.min(t, y); b = Math.max(b, y); }
  const PAD = 16, w = Math.max(r - l, 8), h = Math.max(b - t, 8), k = Math.min(3, 300 / Math.max(w, h));
  const c = document.createElement('canvas');
  c.width = Math.ceil(w * k) + 2 * PAD; c.height = Math.ceil(h * k) + 2 * PAD;
  const x = c.getContext('2d');
  x.fillStyle = '#fff'; x.fillRect(0, 0, c.width, c.height);
  x.setTransform(k, 0, 0, k, PAD - l * k, PAD - t * k);
  for (const pts of padStrokes) paintStroke(x, pts, '#000');
  return c.toDataURL('image/png');
}

function resetSymbolForm() {
  editingSymbol = null; removeDrawing = false; padStrokes = []; drawPad();
  $('symName').value = $('symMeaning').value = '';
  $('symbolFormTitle').textContent = 'New symbol';
  $('saveSymbol').textContent = 'Add symbol';
  for (const id of ['cancelSymbol', 'dropSaved', 'savedImage', 'savedLabel']) $(id).hidden = true;
}

async function loadSymbols() {
  symbols = await (await fetch('/api/symbols')).json();
  const list = $('symbolList');
  list.textContent = '';
  if (symbols.length === 0) list.textContent = 'No symbols yet.';
  for (const s of symbols) {
    const row = document.createElement('div');
    row.className = 'sym';
    const img = document.createElement('img');
    if (s.hasDrawing) img.src = `/api/symbols/${s.id}.png?${Date.now()}`; else img.style.visibility = 'hidden';
    const text = document.createElement('div');
    text.className = 'text';
    text.innerHTML = '<b></b><span></span>';
    text.firstChild.textContent = s.name;
    text.lastChild.textContent = s.meaning;
    const edit = button('✎', 'Edit', () => {
      resetSymbolForm();
      editingSymbol = s.id;
      $('symName').value = s.name; $('symMeaning').value = s.meaning;
      $('symbolFormTitle').textContent = 'Edit symbol';
      $('saveSymbol').textContent = 'Save changes';
      $('cancelSymbol').hidden = false;
      if (s.hasDrawing) { $('savedImage').src = `/api/symbols/${s.id}.png?${Date.now()}`; for (const id of ['savedImage', 'savedLabel', 'dropSaved']) $(id).hidden = false; }
      $('symbolMessage').textContent = '';
    });
    const armed = armedSymbol === s.id;
    const del = button(armed ? 'Delete?' : '🗑', armed ? 'Tap again to delete this symbol' : 'Delete', async () => {
      if (!armed) { armedSymbol = s.id; loadSymbols(); return; }
      armedSymbol = null;
      try { await api('DELETE', '/api/symbols/' + s.id); if (editingSymbol === s.id) resetSymbolForm(); } catch (e) { $('symbolMessage').textContent = e.message; }
      loadSymbols();
    });
    row.append(img, text, edit, del);
    list.append(row);
  }
}

$('clearPad').onclick = () => { padStrokes = []; drawPad(); };
$('dropSaved').onclick = () => { removeDrawing = true; for (const id of ['savedImage', 'savedLabel', 'dropSaved']) $(id).hidden = true; };
$('cancelSymbol').onclick = () => { resetSymbolForm(); $('symbolMessage').textContent = ''; };
$('saveSymbol').onclick = async () => {
  try {
    await api('PUT', '/api/symbols', {
      id: editingSymbol, name: $('symName').value, meaning: $('symMeaning').value,
      drawing: padStrokes.length > 0 ? padPng() : undefined, removeDrawing,
    });
    $('symbolMessage').textContent = 'Saved.';
    resetSymbolForm();
    await loadSymbols();
  } catch (e) { $('symbolMessage').textContent = e.message; }
};

// ---------- connected apps ----------

let appsData = { apps: [], nextcloud: {} }, tokenFor = null, watching = 0;

const encode = encodeURIComponent;
const appsSay = (text, link) => {
  const box = $('appsMessage');
  box.textContent = text || '';
  if (link) {
    const a = document.createElement('a');
    a.href = link; a.target = '_blank'; a.rel = 'noopener'; a.textContent = ' Open it here.';
    box.append(a);
  }
};

async function loadApps() {
  appsData = await (await fetch('/api/apps')).json();
  renderApps();
  renderNextcloud();
  renderGoogle();
  renderDefaultCalendar();
  return appsData;
}

// Keeps looking until the browser tab where you approved the sign-in has finished, or the time is up.
async function waitFor(done, ms = 10 * 60 * 1000) {
  const mine = ++watching;
  for (let waited = 0; waited < ms && mine === watching; waited += 1500) {
    await new Promise(r => setTimeout(r, 1500));
    if (!$('apps').open) return false;
    if (done(await loadApps())) return true;
  }
  return false;
}
addEventListener('message', e => { if (e.origin === location.origin && e.data === 'longhand-oauth' && $('apps').open) loadApps(); });

function renderApps() {
  const list = $('appList');
  list.textContent = '';
  if (appsData.apps.length === 0) list.textContent = 'No apps yet. Find one in the registry below, or add one by address.';
  for (const a of appsData.apps) {
    const row = document.createElement('div');
    row.className = 'app';
    const status = a.access === 'open' ? 'No sign-in needed'
      : a.access === 'token' ? (a.ready ? 'Access token saved' : 'Needs an access token')
      : (a.ready ? 'Signed in' : 'Not signed in');
    const text = document.createElement('div');
    text.className = 'text';
    text.innerHTML = '<b></b><small></small>';
    text.firstChild.textContent = a.name;
    text.lastChild.textContent = status;
    row.append(text);
    if (a.access !== 'open') {
      const label = a.access === 'token' ? (a.ready ? 'Remove token' : 'Add token') : (a.ready ? 'Sign out' : 'Sign in');
      row.append(button(label, label, async () => {
        if (a.ready) { await api('POST', `/api/apps/${encode(a.name)}/signout`); loadApps(); }
        else if (a.access === 'token') { tokenFor = a.name; renderApps(); }
        else signIn(a);
      }));
    }
    row.append(button('🗑', 'Remove', async () => { await api('DELETE', `/api/apps/${encode(a.name)}`); loadApps(); }));
    list.append(row);
    if (tokenFor === a.name) {
      const box = document.createElement('div');
      box.className = 'stack';
      const input = document.createElement('input');
      input.type = 'password'; input.placeholder = 'Access token from the service'; input.autocomplete = 'off';
      const save = button('Save token', 'Save token', async () => {
        if (!input.value.trim()) return;
        try { await api('POST', `/api/apps/${encode(a.name)}/token`, { token: input.value }); tokenFor = null; loadApps(); }
        catch (e) { appsSay(e.message); }
      });
      const cancel = button('Cancel', 'Cancel', () => { tokenFor = null; renderApps(); });
      const buttons = document.createElement('div');
      buttons.className = 'buttons';
      buttons.append(save, cancel);
      box.append(input, buttons);
      list.append(box);
    }
  }
}

// The sign-in page opens in another tab and sends the browser back to this server when you approve. The window is opened
// straight from the click (a window opened later is blocked as a pop-up), and pointed at the sign-in page when it is known.
async function signIn(app) {
  const win = window.open('', '_blank');
  try {
    appsSay(`Contacting ${app.name}…`);
    const { url } = await api('POST', `/api/apps/${encode(app.name)}/signin`);
    if (win) { win.location = url; appsSay(`Finish signing in to ${app.name} in the other tab. This page continues when you come back.`); }
    else appsSay('Your browser blocked the sign-in window.', url);
    if (await waitFor(d => d.apps.find(x => x.name === app.name)?.ready)) appsSay(`Signed in to ${app.name}.`);
  } catch (e) {
    if (win) win.close();
    appsSay(`Couldn't sign in to ${app.name}: ${e.message}`);
  }
}

async function addApp(name, url, tokenRequired, client = {}) {
  try {
    appsSay('Checking how it lets you in…');
    const { app } = await api('POST', '/api/apps', { name, url, tokenRequired, ...client });
    appsSay(app.access === 'oauth' ? `Added ${app.name}. Sign in to use it.`
      : app.access === 'token' ? `Added ${app.name}. It needs an access token: get one from the service, then tap Add token.`
      : `Added ${app.name}. It needs no sign-in.`);
    await loadApps();
    return true;
  } catch (e) {
    appsSay(`Couldn't add ${name}: ${e.message}`);
    return false;
  }
}

// ----- which calendars the model may use -----

// A provider's calendars as ticks: the model reads (and changes) only the ticked ones. A tick is saved as soon as it is made. The last
// list is kept, so a re-render of the dialog shows it at once while the fresh one is fetched.
const calendarLists = {};
function calendarPicker(provider) {
  const box = document.createElement('div');
  box.className = 'calendars';
  const show = list => {
    calendarLists[provider] = list;
    box.textContent = '';
    const head = document.createElement('p');
    head.className = 'note-text';
    head.textContent = list.calendars.length === 0 ? 'No calendars found.' : 'Calendars the model can use:';
    box.append(head);
    for (const c of list.calendars) {
      const row = document.createElement('label');
      row.className = 'note-text';
      const tick = document.createElement('input');
      tick.type = 'checkbox';
      tick.checked = c.used;
      tick.onchange = async () => {
        const ids = [...box.querySelectorAll('input[type=checkbox]')].filter(t => t.checked).map(t => t.dataset.id);
        box.querySelectorAll('input').forEach(t => { t.disabled = true; });
        try {
          show(await api('PUT', `/api/${provider}/calendars`, { ids }));
          appsSay(ids.length === 0 ? 'No calendar is ticked, so the model can\'t use any of them.' : 'Saved.');
        } catch (e) {
          appsSay(e.message);
          show(list);
        }
      };
      tick.dataset.id = c.id;
      row.append(tick, ' ' + (c.writable ? c.name : c.name + ' (read only)'));
      box.append(row);
    }
  };
  if (calendarLists[provider]) show(calendarLists[provider]);
  else box.textContent = 'Loading your calendars…';
  api('GET', `/api/${provider}/calendars`).then(show, e => { if (!calendarLists[provider]) box.textContent = e.message; });
  return box;
}

// ----- the calendar new events go to -----

function renderDefaultCalendar() {
  const box = $('defaultCalendar');
  if (!appsData.nextcloud.connected && !(appsData.google && appsData.google.connected)) {
    box.innerHTML = '<p class="note-text">Connect a calendar above first.</p>';
    return;
  }
  if (!box.firstChild) box.innerHTML = '<p class="note-text">Loading your calendars…</p>';
  api('GET', '/api/calendar/default').then(data => {
    box.textContent = '';
    const p = document.createElement('p');
    p.className = 'note-text';
    p.textContent = 'The calendar new events go to, when you don\'t name one: those you draw in the calendar app, and those the model adds from the notebook.';
    const select = document.createElement('select');
    select.id = 'defaultCalendarSelect';
    select.append(new Option('Each calendar\'s own default (Google\'s main one, Nextcloud\'s personal one)', ''));
    for (const o of data.options) select.append(new Option(o.label, o.provider + '|' + o.id));
    if (data.current && !data.options.some(o => o.provider === data.current.provider && o.id === data.current.id))
      select.append(new Option(data.current.label + ' (not available now)', data.current.provider + '|' + data.current.id));
    select.value = data.current ? data.current.provider + '|' + data.current.id : '';
    select.onchange = async () => {
      const [provider, ...rest] = select.value.split('|');
      select.disabled = true;
      try {
        await api('PUT', '/api/calendar/default', select.value ? { provider, id: rest.join('|') } : {});
        appsSay('Saved.');
      } catch (e) {
        appsSay(e.message);
      }
      select.disabled = false;
    };
    box.append(p, select);
    if (data.problems.length) {
      const note = document.createElement('p');
      note.className = 'note-text';
      note.textContent = 'Couldn\'t list: ' + data.problems.join(' ');
      box.append(note);
    }
  }, e => { box.textContent = e.message; });
}

// ----- Nextcloud -----

function renderNextcloud() {
  const box = $('nextcloud');
  const n = appsData.nextcloud;
  box.textContent = '';
  if (n.connected) {
    const line = document.createElement('p');
    line.className = 'note-text';
    line.textContent = `Connected as ${n.user} on ${n.host}`;
    const buttons = document.createElement('div');
    buttons.className = 'buttons';
    buttons.append(
      button('Disconnect', 'Disconnect', async () => { await api('POST', '/api/nextcloud/disconnect'); delete calendarLists.nextcloud; appsSay('Disconnected from Nextcloud.'); loadApps(); }),
    );
    box.append(line, calendarPicker('nextcloud'), buttons);
    return;
  }
  const intro = document.createElement('p');
  intro.className = 'note-text';
  intro.textContent = "Lets the model read your calendar, and add, change or delete events when you ask it to. You approve the connection in your browser; no password is typed here.";
  const server = document.createElement('input');
  server.placeholder = 'Your Nextcloud, like cloud.example.com';
  const connect = button(n.pending ? 'Waiting for you to approve…' : 'Connect', 'Connect', async () => {
    const win = window.open('', '_blank');
    try {
      appsSay('Contacting Nextcloud…');
      const { url } = await api('POST', '/api/nextcloud/connect', { server: server.value });
      if (win) { win.location = url; appsSay('Approve the connection in the other tab. This page continues when you have.'); }
      else appsSay('Your browser blocked the window.', url);
      renderNextcloud();
      await waitFor(d => d.nextcloud.connected || (!d.nextcloud.pending && d.nextcloud.error));
      const d = appsData.nextcloud;
      if (d.connected) appsSay('Connected. Tick the calendars the model can use.');
      else if (d.error) appsSay("Couldn't connect to Nextcloud: " + d.error);
    } catch (e) {
      if (win) win.close();
      appsSay(e.message);
    }
  });
  connect.disabled = !!n.pending;
  box.append(intro, server, connect);
}

// ----- Google Calendar -----

// Google doesn't let apps register themselves, so this uses an OAuth client the user made in their own Google Cloud project: its ID and
// secret are typed once. The model reads the calendar; if the box is ticked it may also add, change and delete events.
let googleDraft = { clientId: null, write: null };
function renderGoogle() {
  const box = $('google');
  const g = appsData.google;
  box.textContent = '';
  const redirect = location.origin + '/oauth/callback';
  if (g.connected) {
    const line = document.createElement('p');
    line.className = 'note-text';
    line.textContent = 'Connected. ' + (g.canWrite ? 'The model can read your events and, when you ask it to, add, change and delete them.' : 'The model can read your events (it can\'t change them).');
    const buttons = document.createElement('div');
    buttons.className = 'buttons';
    buttons.append(
      button('Disconnect', 'Disconnect', async () => { await api('POST', '/api/google/disconnect', {}); delete calendarLists.google; appsSay('Disconnected from Google Calendar.'); loadApps(); }),
      button('Forget client', 'Disconnect and forget the OAuth client too', async () => { await api('POST', '/api/google/disconnect', { forget: true }); delete calendarLists.google; appsSay('Google Calendar and its OAuth client are forgotten.'); loadApps(); }),
    );
    box.append(line, calendarPicker('google'), buttons);
    return;
  }
  const intro = document.createElement('p');
  intro.className = 'note-text';
  intro.textContent = 'Lets the model read your Google Calendar. Google needs an OAuth client of your own: in a Google Cloud project, enable the Google Calendar API, set up the OAuth consent screen (add yourself as a test user), create a "Web application" client, and register the redirect address below with it. Then paste the client\'s ID and secret here and connect; you approve it in your browser. The secret stays on this server, readable only by you.';
  const where = document.createElement('p');
  where.className = 'note-text';
  where.innerHTML = 'Redirect address: <code></code>';
  where.lastChild.textContent = redirect;
  const id = document.createElement('input');
  id.placeholder = 'Client ID (ends in .apps.googleusercontent.com)';
  id.autocomplete = 'off';
  id.value = googleDraft.clientId ?? g.clientId ?? '';
  const secret = document.createElement('input');
  secret.type = 'password';
  secret.autocomplete = 'off';
  secret.placeholder = g.hasSecret ? 'Client secret (kept: leave empty to keep it)' : 'Client secret';
  const label = document.createElement('label');
  label.className = 'note-text';
  const write = document.createElement('input');
  write.type = 'checkbox';
  write.checked = googleDraft.write ?? g.canWrite;
  label.append(write, ' Also let the model add, change and delete events (asks Google for more access; it only does so when you ask it to)');
  const connect = button('Connect', 'Connect', async () => {
    const win = window.open('', '_blank');
    try {
      googleDraft = { clientId: id.value, write: write.checked };
      appsSay('Contacting Google…');
      await api('PUT', '/api/google/client', { clientId: id.value, clientSecret: secret.value, write: write.checked });
      const { url } = await api('POST', '/api/google/connect');
      if (win) { win.location = url; appsSay('Approve the connection in the other tab. This page continues when you have.'); }
      else appsSay('Your browser blocked the window.', url);
      if (await waitFor(d => d.google.connected)) {
        googleDraft = { clientId: null, write: null };
        appsSay('Connected. Tick the calendars the model can use.');
      }
    } catch (e) {
      if (win) win.close();
      appsSay(e.message);
    }
  });
  box.append(intro, where, id, secret, label, connect);
}

// ----- the registry -----

let registry = { query: '', cursor: null, shown: 0, hidden: 0 };

function resolveUrl(server, values) {
  let url = server.url;
  for (const v of server.variables) {
    const value = ((values[v.name] || '').trim() || (v.default || '')).trim();
    if (!value && v.required) return null;
    url = url.split('{' + v.name + '}').join(value);
  }
  return url.includes('{') ? null : url;
}

function resultRow(server) {
  const box = document.createElement('div');
  box.className = 'hit';
  const top = document.createElement('div');
  top.className = 'top';
  const text = document.createElement('div');
  text.className = 'text';
  text.innerHTML = '<b></b><small></small><span></span>';
  text.children[0].textContent = server.title;
  text.children[1].textContent = server.host + (server.tokenRequired ? ' · needs an access token' : '');
  text.children[2].textContent = server.description;
  const add = button('Add', 'Add', async () => {
    if (server.variables.length === 0) { add.disabled = true; await addApp(server.name, server.url, server.tokenRequired); add.disabled = false; return; }
    // The address has blanks (an account or region name): ask for them first.
    add.disabled = true;
    const form = document.createElement('div');
    form.className = 'stack';
    const getters = {};
    for (const v of server.variables) {
      const label = document.createElement('small');
      label.textContent = (v.description || v.name) + (v.required ? ' *' : '');
      form.append(label);
      if (v.choices.length > 0) {
        const select = document.createElement('select');
        for (const c of v.choices) select.append(new Option(c, c, false, c === v.default));
        form.append(select);
        getters[v.name] = () => select.value;
      } else {
        const input = document.createElement('input');
        input.value = v.default || ''; input.placeholder = v.name;
        form.append(input);
        getters[v.name] = () => input.value;
      }
    }
    const confirm = button('Add ' + server.title, 'Add', async () => {
      const values = {};
      for (const k of Object.keys(getters)) values[k] = getters[k]();
      const url = resolveUrl(server, values);
      if (!url) { appsSay('Fill in the starred boxes with plain values (no slashes or spaces).'); return; }
      confirm.disabled = true;
      await addApp(server.name, url, server.tokenRequired);
      form.remove();
      add.disabled = false;
    });
    form.append(confirm);
    box.append(form);
  });
  top.append(text, add);
  box.append(top);
  return box;
}

async function searchRegistry(more) {
  const search = $('registrySearch'), moreButton = $('registryMore');
  search.disabled = moreButton.disabled = true;
  try {
    if (!more) {
      registry = { query: $('registryQuery').value, cursor: null, shown: 0, hidden: 0 };
      $('registryResults').textContent = '';
    }
    $('registryNote').textContent = 'Searching…';
    const params = new URLSearchParams({ q: registry.query });
    if (more && registry.cursor) params.set('cursor', registry.cursor);
    const r = await fetch('/api/registry?' + params);
    const page = await r.json();
    if (!r.ok) throw new Error(page.error || 'The registry did not answer.');
    for (const s of page.servers) $('registryResults').append(resultRow(s));
    registry.shown += page.servers.length;
    registry.hidden += page.hidden;
    registry.cursor = page.nextCursor;
    moreButton.hidden = !registry.cursor;
    $('registryNote').textContent = registry.shown === 0 && !registry.cursor ? 'Nothing found.'
      : `${registry.shown} found` + (registry.hidden > 0 ? `; ${registry.hidden} more can't be used here (they run on your own PC, or need a kind of sign-in this app can't do).` : '.');
  } catch (e) {
    $('registryNote').textContent = e.message;
  }
  search.disabled = moreButton.disabled = false;
}

$('registrySearch').onclick = () => searchRegistry(false);
$('registryMore').onclick = () => searchRegistry(true);
$('registryQuery').addEventListener('keydown', e => { if (e.key === 'Enter') searchRegistry(false); });
$('appRedirect').textContent = location.origin + '/oauth/callback';
$('appPreset').onchange = e => {
  const [name, url] = e.target.value.split('|');
  if (name) { $('appName').value = name; $('appUrl').value = url; }
};
$('appAdd').onclick = async () => {
  const add = $('appAdd');
  add.disabled = true;
  const client = $('appClientId').value.trim() ? { clientId: $('appClientId').value.trim(), clientSecret: $('appClientSecret').value.trim(), scope: $('appScope').value.trim() } : {};
  if (await addApp($('appName').value, $('appUrl').value.trim(), false, client)) {
    $('appName').value = $('appUrl').value = $('appClientId').value = $('appClientSecret').value = $('appScope').value = '';
    $('appPreset').value = '';
    $('appClient').open = false;
  }
  add.disabled = false;
};
$('appsButton').onclick = async () => {
  tokenFor = null;
  appsSay('');
  await loadApps();
  $('apps').showModal();
};
$('appsClose').onclick = () => $('apps').close();
$('apps').addEventListener('close', () => { watching++; });

// ---------- start ----------

if (calendarMode) {
  document.title = 'Longhand Calendar';
  $('title').textContent = 'CALENDAR';
  $('date').hidden = true;
  $('daybar').hidden = false;
  $('keyboard').hidden = true;
  $('pullTab').hidden = $('contents').hidden = true;
  $('askLabel').textContent = 'Add';
  $('ask').title = 'Add the events drawn on the day (Ctrl+Enter)';
  $('dayPrev').onclick = () => send({ t: 'day', delta: -1 });
  $('dayNext').onclick = () => send({ t: 'day', delta: 1 });
  $('dayToday').onclick = () => send({ t: 'day', today: true });
  // Coming back to the tab reads the day again: it may have changed elsewhere.
  document.addEventListener('visibilitychange', () => { if (!document.hidden) send({ t: 'day' }); });
}
$('date').textContent = new Date().toLocaleDateString('en-US', { month: 'short', day: 'numeric', year: 'numeric' }).toUpperCase();
let resizeTimer = 0;
// Pinching changes how large the page is drawn, not its layout: only the ink's sharpness follows.
if (window.visualViewport) {
  let zoomTimer = 0;
  visualViewport.addEventListener('resize', () => {
    clearTimeout(zoomTimer);
    zoomTimer = setTimeout(() => { if (Math.abs(inkRatio() - ratioUsed) > 0.05) layout(); }, 120);
  });
}
addEventListener('resize', () => {
  clearTimeout(resizeTimer);
  resizeTimer = setTimeout(() => { if (layout()) send({ t: 'width', width: sheetWidth }); }, 150);
});
matchMedia('(prefers-color-scheme: dark)').addEventListener('change', () => { colorDrawings(); redraw(); renderPens(); if (!$('penPicker').hidden) openPenPicker(); });
placeContents();
layout();
connect();
