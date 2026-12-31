// Drives headless Chromium over the DevTools protocol: opens the notebook, writes with the pointer, waits for the answer, takes pictures.
import fs from 'node:fs';
// Usage: node drive.mjs <output folder> <page url> <chrome debugging port>
const [, , outDir, pageUrl, port] = process.argv;
const targets = await (await fetch(`http://127.0.0.1:${port}/json`)).json();
const target = targets.find(t => t.type === 'page');
const ws = new WebSocket(target.webSocketDebuggerUrl);
await new Promise(r => ws.onopen = r);
let seq = 0; const pending = new Map(); const logs = [];
ws.onmessage = e => {
  const m = JSON.parse(e.data);
  if (m.id && pending.has(m.id)) { pending.get(m.id)(m); pending.delete(m.id); }
  else if (m.method === 'Runtime.consoleAPICalled') logs.push(m.params.args.map(a => a.value ?? a.description).join(' '));
  else if (m.method === 'Runtime.exceptionThrown') logs.push('EXCEPTION ' + JSON.stringify(m.params.exceptionDetails.exception?.description ?? m.params.exceptionDetails.text));
};
const call = (method, params = {}) => new Promise(res => { const id = ++seq; pending.set(id, res); ws.send(JSON.stringify({ id, method, params })); });
const evaluate = async expr => (await call('Runtime.evaluate', { expression: expr, returnByValue: true, awaitPromise: true })).result?.result?.value;
const sleep = ms => new Promise(r => setTimeout(r, ms));
const shot = async name => fs.writeFileSync(`${outDir}/${name}.png`, Buffer.from((await call('Page.captureScreenshot', { format: 'png' })).result.data, 'base64'));
const until = async (expr, ms = 15000) => { for (let t = 0; t < ms; t += 100) { if (await evaluate(expr)) return true; await sleep(100); } return false; };
const mouse = (type, x, y, pointerType = 'mouse') => call('Input.dispatchMouseEvent', { type, x, y, button: 'left', buttons: type === 'mouseReleased' ? 0 : 1, clickCount: 1, pointerType });
// The barrel button of a pen, or the right button of a mouse: the lasso.
const barrel = (type, x, y) => call('Input.dispatchMouseEvent', { type, x, y, button: 'right', buttons: type === 'mouseReleased' ? 0 : 2, clickCount: 1, pointerType: 'mouse' });
const key = async (k, code, vk) => { await call('Input.dispatchKeyEvent', { type: 'keyDown', key: k, code, windowsVirtualKeyCode: vk }); await call('Input.dispatchKeyEvent', { type: 'keyUp', key: k, code, windowsVirtualKeyCode: vk }); };
// A part of the first block, where it is on the screen as [left, top, right, bottom] (scrolled into view first).
const rectOnScreen = async (selector) => JSON.parse(await evaluate(`(() => {
  const d = firstDrawing(), el = frameDoc(d).querySelector(${JSON.stringify(selector)});
  scroller.scrollTop = Math.max(0, d.top - 80);
  const q = pageRect(d, el), r = inkCanvas.getBoundingClientRect();
  return JSON.stringify([r.left + q.left, r.top + q.top - scroller.scrollTop, r.left + q.right, r.top + q.bottom - scroller.scrollTop]);
})()`));
const onScreen = async (selector) => { const [l, t, r, b] = await rectOnScreen(selector); return [(l + r) / 2, (t + b) / 2]; };
// The selection's frame on the screen: its knobs and its centre.
const selFrame = async () => JSON.parse(await evaluate(`(() => { const f = selectionFrame(), r = inkCanvas.getBoundingClientRect(), y = r.top - scroller.scrollTop; return JSON.stringify({ cx: r.left + f.cx, cy: y + f.cy, rotate: [r.left + f.cx, y + f.top - 30], remove: [r.left + f.right, y + f.top] }); })()`));
async function stroke(points) {
  await mouse('mousePressed', ...points[0]);
  for (const p of points.slice(1)) { await mouse('mouseMoved', ...p); await sleep(8); }
  await mouse('mouseReleased', ...points[points.length - 1]);
}
const results = [];
const check = (name, ok) => { results.push(ok); console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}`); };

await call('Runtime.enable'); await call('Page.enable');
await call('Emulation.setDeviceMetricsOverride', { width: 1000, height: 700, deviceScaleFactor: 1, mobile: false });
await call('Page.navigate', { url: pageUrl });
check('a new page has no hint, but an empty title box', await until(`typeof conversationState !== 'undefined' && conversationState.current && !document.querySelector('.note') && !document.getElementById('pageTitle').hidden && document.getElementById('pageTitle').value === ''`));
check('the contents arrive, docked beside the page on a wide window', await until(`conversationState.outline.length === 1 && !document.getElementById('contents').hidden && document.body.classList.contains('docked') && document.getElementById('scroller').getBoundingClientRect().left >= 299`));
await sleep(500);
await shot('1-empty');

// Write a few strokes on the first lines, offset by where the centred sheet starts.
const ox = await evaluate(`document.getElementById('sheet').getBoundingClientRect().left`);
await stroke([[ox + 100, 170], [ox + 100, 200], [ox + 100, 230]]);
await stroke([[ox + 100, 200], [ox + 130, 195], [ox + 140, 230]]);
await stroke([[ox + 160, 210], [ox + 175, 200], [ox + 190, 215], [ox + 175, 230], [ox + 160, 215]]);
check('writing enables Ask', await until(`!document.getElementById('ask').disabled`));
await shot('2-written');
await sleep(2600);
check('nothing is asked by itself', await evaluate(`![...document.querySelectorAll('.note')].some(n => !n.classList.contains('hint') && !n.classList.contains('typed'))`));
// A five-point star drawn beside the writing asks, instead of the Ask button (which the later steps use).
const tips = [0, 1, 2, 3, 4].map(k => [ox + 420 + 25 * Math.cos((-90 + 72 * k) * Math.PI / 180), 200 + 25 * Math.sin((-90 + 72 * k) * Math.PI / 180)]);
const starPath = [];
for (let i = 0; i < 5; i++) { const a = tips[(i * 2) % 5], b = tips[((i + 1) * 2) % 5]; for (let k = 0; k < 8; k++) starPath.push([a[0] + (b[0] - a[0]) * k / 8, a[1] + (b[1] - a[1]) * k / 8]); }
starPath.push(tips[0]);
await stroke(starPath);
check('a star drawn beside the writing gets a reply', await until(`[...document.querySelectorAll('.note')].some(n => !n.classList.contains('hint') && n.textContent.includes('model answering'))`, 20000));
await sleep(800);
check('and the star is gone from the page', await evaluate(`strokes.size === 3`));
check('the reply sits below the ink on a rule line', await evaluate(`(() => { const n = [...document.querySelectorAll('.note')].find(n => !n.classList.contains('hint')); return parseFloat(n.style.top) - 3 === 280 || parseFloat(n.style.top) - 3 >= 240; })()`));
check('the reply is back to idle (Ask disabled, label Ask)', await until(`document.getElementById('ask').disabled && document.getElementById('askLabel').textContent === 'Ask'`));
await shot('3-answered');

// Annotate the reply: write over it.
const replyTop = await evaluate(`parseFloat([...document.querySelectorAll('.note')].find(n => !n.classList.contains('hint')).style.top)`);
await stroke([[ox + 90, replyTop + 20], [ox + 400, replyTop + 24], [ox + 500, replyTop + 20]]);
await until(`!document.getElementById('ask').disabled`);
await evaluate(`document.getElementById('ask').click()`);
check('a layout arrives with the second reply', await until(`document.querySelectorAll('iframe.drawing').length === 1`, 20000));
await evaluate(`window.firstDrawing = () => [...notes.values()].flatMap(n => [...n.drawings.values()])[0]`);
await sleep(1500);
check('the layout is rendered by the browser, sized to its content, with its parts', await evaluate(`(() => { const f = document.querySelector('iframe.drawing'); const d = f.contentDocument; return parseFloat(f.style.width) > 300 && parseFloat(f.style.height) > 100 && d.querySelectorAll('[data-edit]').length === 3 && d.querySelectorAll('[data-drop]').length === 2 && d.querySelector('#todo .title').textContent === 'To do' && d.querySelector('#todo').getBoundingClientRect().width > 100; })()`));
check('nothing in the layout ran, and it runs nothing', await evaluate(`window.hacked === undefined && !document.querySelector('iframe.drawing').contentDocument.querySelector('script') && document.querySelector('iframe.drawing').getAttribute('sandbox') === 'allow-same-origin' && !firstDrawing().doc.includes('<script')`));
check('a part the model coloured is shown in that colour, with a tinted background, and the rest stays in the ink colour', await evaluate(`(() => { const d = document.querySelector('iframe.drawing').contentDocument; const c = getComputedStyle(d.getElementById('c3')), g = getComputedStyle(d.getElementById('c2')); return c.color === 'rgb(198, 40, 40)' && c.borderTopColor === 'rgb(198, 40, 40)' && c.backgroundColor !== 'rgba(0, 0, 0, 0)' && g.color === 'rgb(44, 79, 196)' && g.backgroundColor === 'rgba(0, 0, 0, 0)'; })()`));
check('the layout is in the ink colour, on a clear background', await evaluate(`(() => { const d = document.querySelector('iframe.drawing').contentDocument; return getComputedStyle(d.body).color === 'rgb(44, 79, 196)' && getComputedStyle(d.body).backgroundColor === 'rgba(0, 0, 0, 0)'; })()`));
check('the words above the block are only the words', await evaluate(`[...document.querySelectorAll('.note')].some(n => n.textContent === 'Here is your week, with a board.')`));
await shot('4-block');

// ----- editing the board: tap to select, drag into a column, turn, delete, lasso -----
// What the server last sent as the layout (not the optimistic change on the page): is this part in that container?
const inDoc = (container, id) => `!!new DOMParser().parseFromString(firstDrawing().doc, 'text/html').querySelector('#${container} #${id}')`;
await sleep(1200); // a tap right after writing is part of the writing; wait it out
const strokesBefore = await evaluate(`strokes.size`);
let [cx, cy] = await onScreen('#c1');
await mouse('mousePressed', cx, cy, 'pen'); await mouse('mouseReleased', cx, cy, 'pen');
check('tapping a part with the pen selects it, with no dot of ink', await until(`selection && selection.els.length === 1 && selection.els[0].id === 'c1' && !document.getElementById('selection').hidden`) && await evaluate(`strokes.size`) === strokesBefore);
await shot('4b-selected');
const [tx, ty] = await onScreen('#doing');
await mouse('mousePressed', cx, cy); for (let i = 1; i <= 10; i++) { await mouse('mouseMoved', cx + ((tx - cx) * i) / 10, cy + ((ty - cy) * i) / 10); await sleep(15); }
check('while dragging, the part follows the pointer and the column it would land in is marked', await evaluate(`(() => { const doc = frameDoc(firstDrawing()); const m = doc.getElementById('dropmark'); return !!m && doc.getElementById('c1').style.opacity === '0.55'; })()`));
await shot('4b2-dragging');
await mouse('mouseReleased', tx, ty);
check('dropping it into the other column moves it there, in the layout the server sends back', await until(inDoc('doing', 'c1'), 8000));
check('the move makes the page askable, though nothing was written', await until(`!document.getElementById('ask').disabled`, 5000));
await sleep(800);
check('the moved part is still selected', await evaluate(`selection && selection.els.length === 1 && selection.els[0].id === 'c1'`));
let f = await selFrame();
await mouse('mousePressed', ...f.rotate); for (let i = 1; i <= 8; i++) { const a = -Math.PI / 2 + (i * 5 * Math.PI) / 180, R = Math.hypot(f.rotate[0] - f.cx, f.rotate[1] - f.cy); await mouse('mouseMoved', f.cx + R * Math.cos(a), f.cy + R * Math.sin(a)); await sleep(10); } await mouse('mouseReleased', f.rotate[0], f.rotate[1]);
check('dragging the knob turns the part', await until(`/data-rot="(3\\d|4\\d)(\\.\\d)?"/.test(firstDrawing().doc)`, 8000));
await sleep(600);
await shot('4c-moved-and-turned');
[cx, cy] = await onScreen('#c3');
await mouse('mousePressed', cx, cy, 'pen'); await mouse('mouseReleased', cx, cy, 'pen');
await until(`selection && selection.els[0].id === 'c3'`);
f = await selFrame();
await mouse('mousePressed', ...f.remove); await mouse('mouseReleased', ...f.remove);
check('the cross deletes the part', await until(`!firstDrawing().doc.includes('Pay rent') && !selection`, 8000));
await evaluate(`document.getElementById('undo').click()`);
check('undo brings the part back (the server shows the layout again)', await until(`firstDrawing().doc.includes('Pay rent')`, 8000));
await sleep(800);
// The lasso: the pen's barrel button held, circling the whole board.
const [bl, bt, br, bb] = await rectOnScreen('.layout');
const loop = [[bl - 20, bt - 20], [br + 20, bt - 20], [br + 20, bb + 20], [bl - 20, bb + 20]];
await barrel('mousePressed', ...loop[0]);
for (let i = 1; i <= 4; i++) for (let k = 1; k <= 5; k++) { const p = loop[i - 1], q = loop[i % 4]; await barrel('mouseMoved', p[0] + (q[0] - p[0]) * k / 5, p[1] + (q[1] - p[1]) * k / 5); await sleep(8); }
await barrel('mouseReleased', ...loop[0]);
check('circling with the barrel button selects what is inside', await until(`selection && selection.els.length === 3`));
await shot('4d-lasso');
await key('Escape', 'Escape', 27);
check('Escape puts the selection away', await until(`!selection && document.getElementById('selection').hidden`));
// Writing, then a dot at once beside it, is writing: the dot is not a tap on the part under it.
[cx, cy] = await onScreen('#c2');
const inkBefore = await evaluate(`strokes.size`);
await stroke([[cx - 40, cy - 6], [cx - 20, cy + 4], [cx, cy - 4]]);
await mouse('mousePressed', cx + 14, cy, 'pen'); await mouse('mouseReleased', cx + 14, cy, 'pen');
check('a dot right after other ink stays ink', await until(`strokes.size === ${inkBefore + 2}`) && await evaluate(`!selection`));
await sleep(1200);
await evaluate(`clearSelection()`);
await until(`!document.getElementById('ask').disabled`);
// Ask: what was moved and turned goes to the model with the writing over it; the layout it sends back replaces this one.
await evaluate(`document.getElementById('ask').click()`);
check('the model answers the edits', await until(`[...document.querySelectorAll('.note')].some(n => n.textContent === 'Moved it.')`, 20000));
const sentEdits = fs.existsSync(`${outDir}/request-3.json`) ? JSON.parse(fs.readFileSync(`${outDir}/request-3.json`, 'utf8')).input.flatMap(m => (m.content || []).map(c => c.text || '')).join('\n') : '';
check('the request told it what changed, by id', sentEdits.includes('I changed your layouts by hand') && sentEdits.includes('- c1 "Call Anna": moved from #todo (position 1) to #doing (position 1 of 1), turned') && !sentEdits.includes('c3 "Pay rent"') && !sentEdits.includes('Its source now') && sentEdits.includes('<box id="c1" edit rot='));
check('and the layout was replaced where it was, by the one with the same id', await until(`document.querySelectorAll('iframe.drawing').length === 1 && firstDrawing().doc.includes('Updated by the model.') && ${inDoc('doing', 'c3')}`, 8000));
await shot('4e-replaced');
check('the picture sent with the edits showed the layout', fs.readdirSync(outDir).some(f => f.startsWith('sent-3-')));

// Annotate the drawing: the picture sent to the model shows it.
const block = await evaluate(`(() => { const f = document.querySelector('iframe.drawing'); return { top: parseFloat(f.style.top), h: parseFloat(f.style.height) }; })()`);
await stroke([[ox + 120, block.top + 30], [ox + 200, block.top + block.h / 2], [ox + 260, block.top + 40]]);
await until(`!document.getElementById('ask').disabled`);
await evaluate(`document.getElementById('ask').click()`);
check('annotating the drawing gets a reply', await until(`document.querySelectorAll('iframe.drawing').length === 2`, 20000));
// The page is saved a moment after the reply; the server then sends the conversation list again. Reload only after that.
await evaluate(`window.listBeforeSave = conversationState`);
check('the page is saved after the reply', await until(`conversationState !== window.listBeforeSave`, 5000));
await sleep(300);

// Reload: the conversation comes back.
const inkAtReload = await evaluate(`strokes.size`);
await call('Page.navigate', { url: pageUrl });
check('reloading restores the replies and the drawings', await until(`document.querySelectorAll('.note:not(.hint)').length === 4 && document.querySelectorAll('iframe.drawing').length === 2`));
check('and the ink', await until(`typeof strokes !== 'undefined' && strokes.size === ${inkAtReload}`));
await sleep(800);
await shot('5-reloaded');

// The contents + settings dialog.
await sleep(300);
await shot('6-contents');
await evaluate(`document.getElementById('newConversation').click()`);
check('a new page is empty, its title box too', await until(`document.querySelectorAll('.note').length === 0 && document.getElementById('pageTitle').value === '' && document.getElementById('pageTitle').placeholder === 'Title'`));
// Name it in the title box: the contents follow.
await evaluate(`document.getElementById('pageTitle').focus()`);
await call('Input.insertText', { text: 'Geography' });
await key('Enter', 'Enter', 13);
check('a title typed at the top names the page in the contents', await until(`conversationState.name === 'Geography' && [...document.querySelectorAll('#conversationList .entry.current .t')].some(t => t.textContent === 'Geography') && document.activeElement !== document.getElementById('pageTitle')`));
await shot('6b-titled');
// Type a note with the real keyboard path: the bar opens, text goes in, Enter sends.
await evaluate(`document.getElementById('keyboard').click()`);
check('the typing bar opens with the box focused', await evaluate(`!document.getElementById('typebar').hidden && document.activeElement === document.getElementById('typeInput')`));
await call('Input.insertText', { text: 'What is the capital of France?' });
await call('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13, text: '\r' });
await call('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13 });
check('Enter sends it and empties the box', await until(`document.getElementById('typeInput').value === ''`));
check('the typed note appears in the user\'s ink', await until(`[...document.querySelectorAll('.note.typed')].some(n => n.textContent === 'What is the capital of France?')`));
check('the typed note is on the first rule', await evaluate(`parseFloat(document.querySelector('.note.typed').style.top) === 123`));
check('and Claude answers below it', await until(`[...document.querySelectorAll('.note:not(.hint):not(.typed)')].some(n => n.textContent.includes('Here is a sketch'))`, 20000));
await sleep(800);
await shot('6b-typed');

// ----- a timeline: drag an item to another day and time, drag its end, and ask -----
await evaluate(`window.firstDrawing = () => [...notes.values()].flatMap(n => [...n.drawings.values()]).find(d => d.kind === 'layout')`);
await until(`state && !state.busy`, 20000); // the last answer is still being written until then
if (await evaluate(`document.getElementById('typebar').hidden`)) await evaluate(`document.getElementById('keyboard').click()`);
await evaluate(`document.getElementById('typeInput').focus()`);
await call('Input.insertText', { text: 'show my day timeline' });
await call('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13, text: '\r' });
await call('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13 });
check('a timeline arrives: two days, each a grid of hours, as tall as its range', await until(`(() => { const d = window.firstDrawing(); const doc = d && frameDoc(d); return !!doc && doc.querySelectorAll('.tl').length === 2 && Math.round(doc.querySelector('.tl').getBoundingClientRect().height) === 640; })()`, 20000));
await sleep(1200);
check('the standup sits at nine, as tall as its hour, and the hours are written once', await evaluate(`(() => { const doc = frameDoc(firstDrawing()), tl = doc.querySelector('.tl'), e = doc.getElementById('e1').getBoundingClientRect(), t = tl.getBoundingClientRect(); return Math.round(e.top - t.top) === 64 && Math.round(e.height) === 62 && doc.querySelectorAll('.tl-label').length === 11 && doc.querySelector('.tl-label').textContent === '08:00'; })()`));
check('overlapping items share the width side by side, and the hours line up between the days', await evaluate(`(() => { const doc = frameDoc(firstDrawing()), a = doc.getElementById('e2').getBoundingClientRect(), b = doc.getElementById('e3').getBoundingClientRect(), t = doc.querySelectorAll('.tl'); return a.right <= b.left + 1 && Math.abs(a.width - b.width) < 2 && a.top < b.bottom && b.top < a.bottom && Math.abs(t[0].getBoundingClientRect().top - t[1].getBoundingClientRect().top) < 1 && Math.abs(t[0].getBoundingClientRect().height - t[1].getBoundingClientRect().height) < 1; })()`));
await shot('4f-timeline');
// A tap that takes more than 400ms is ink, and a screenshot can leave the page busy for a while on a slow machine: let it settle,
// and tap again (after the dot of ink it would have left stops counting as writing) if the first tap didn't take.
await sleep(1200);
let [tcx, tcy] = await onScreen('#e1');
for (let attempt = 0; attempt < 3 && !(await evaluate(`!!selection`)); attempt++) {
  if (attempt > 0) { await sleep(1300); [tcx, tcy] = await onScreen('#e1'); }
  await mouse('mousePressed', tcx, tcy, 'pen'); await mouse('mouseReleased', tcx, tcy, 'pen');
  await until(`!!selection`, 1500);
}
check('tapping an item selects it, offering its end but no turning', await until(`selection && selection.els[0].id === 'e1'`) && await evaluate(`getComputedStyle(selEl.querySelector('.rotate')).display === 'none' && getComputedStyle(selEl.querySelector('.resize')).display !== 'none'`));
// To eleven on Friday: where its top edge lands is what counts, so the pointer moves by as much as the edge has to.
const [, fTop, , fBottom] = await rectOnScreen('#fri .tl'), [, eTop] = await rectOnScreen('#e1'), [fl, , fr] = await rectOnScreen('#fri .tl');
const pxHour = (fBottom - fTop) / 10, dyTarget = fTop + 3 * pxHour - eTop;
await mouse('mousePressed', tcx, tcy);
for (let i = 1; i <= 10; i++) { await mouse('mouseMoved', tcx + (((fl + fr) / 2 - tcx) * i) / 10, tcy + (dyTarget * i) / 10); await sleep(15); }
check('while dragging, a line shows the time it would start at', await evaluate(`(() => { const m = frameDoc(firstDrawing()).getElementById('dropmark'); return !!m && m.firstChild.textContent === '11:00' && !m.firstChild.hidden; })()`));
await shot('4g-timeline-dragging');
await mouse('mouseReleased', (fl + fr) / 2, tcy + dyTarget);
check('dropping it on Friday at eleven moves it there, keeping its hour, in the layout the server sends back', await until(`(() => { const doc = new DOMParser().parseFromString(firstDrawing().doc, 'text/html'); const e = doc.querySelector('#fri #e1'); return !!e && e.dataset.start === '660' && e.dataset.end === '720'; })()`, 8000));
check('the move makes the page askable', await until(`!document.getElementById('ask').disabled`, 5000));
check('the moved item is still selected', await until(`selection && selection.els.length === 1 && selection.els[0].id === 'e1' && inTimeline(selection.els[0])`, 8000));
await sleep(500);
const knob = JSON.parse(await evaluate(`(() => { const f = selectionFrame(), r = inkCanvas.getBoundingClientRect(); return JSON.stringify([r.left + f.cx, r.top + f.bottom - scroller.scrollTop]); })()`));
await mouse('mousePressed', knob[0], knob[1]);
for (let i = 1; i <= 8; i++) { await mouse('mouseMoved', knob[0], knob[1] + (2 * pxHour * i) / 8); await sleep(15); }
check('dragging the end knob down two hours stretches the item as it goes', await evaluate(`Math.round(frameDoc(firstDrawing()).getElementById('e1').getBoundingClientRect().height) === ${Math.round(3 * pxHour - 2)}`));
await mouse('mouseReleased', knob[0], knob[1] + 2 * pxHour);
check('and sets its end to two o\'clock', await until(`(() => { const doc = new DOMParser().parseFromString(firstDrawing().doc, 'text/html'); const e = doc.querySelector('#fri #e1'); return !!e && e.dataset.start === '660' && e.dataset.end === '840'; })()`, 8000));
await key('Escape', 'Escape', 27);
await evaluate(`document.getElementById('ask').click()`);
check('asking tells the model what changed, in times', await until(`[...document.querySelectorAll('.note')].some(n => n.textContent === 'Rescheduled.')`, 20000));
const newest = fs.readdirSync(outDir).filter(f => /^request-\d+\.json$/.test(f)).map(f => [+f.match(/\d+/)[0], f]).sort((x, y) => y[0] - x[0]).map(x => x[1]);
const dayAsk = newest.map(f => JSON.parse(fs.readFileSync(`${outDir}/${f}`, 'utf8')).input.flatMap(m => (m.content || []).map(c => c.text || '')).join('\n')).find(t => t.includes('Layout "day":')) || '';
check('the request lists the move and the new end, as times', dayAsk.includes('- e1 "Standup": moved from #thu 09:00–10:00 to #fri 11:00–14:00') && !dayAsk.includes('e2 "Dentist"'));
check('and the layout the model sends back replaces the day where it is', await until(`document.querySelectorAll('iframe.drawing').length === 2 && firstDrawing().doc.includes('Updated by the model.')`, 8000));
await shot('4h-timeline-replaced');
// Connected apps: in the settings now, not in the tray. The dialog opens, the registry can be searched, and an app added by address shows up.
check('the tray has no contents or apps button, and the settings have Connected apps', await evaluate(`!document.querySelector('#tray #conversations, #tray #appsButton') && !!document.querySelector('#settings #appsButton')`));
await evaluate(`document.getElementById('settingsButton').click()`);
await until(`document.getElementById('settings').open`);
await evaluate(`document.getElementById('appsButton').click()`);
check('the connected apps dialog opens over the settings, empty, with Nextcloud ready to connect', await until(`document.getElementById('apps').open && document.getElementById('appList').textContent.includes('No apps yet') && document.querySelector('#nextcloud input') !== null`));
await evaluate(`document.getElementById('registryQuery').value = 'todo'; document.getElementById('registrySearch').click()`);
check('registry results list a usable server and count the others', await until(`document.querySelectorAll('#registryResults .hit').length === 1 && document.getElementById('registryNote').textContent.includes('1 more can\\'t be used')`));
await sleep(300);
await shot('6c-apps');
check('the Google Calendar section asks for the user\'s own client, shows the redirect address, and offers to let the model change events', await evaluate(`(() => { const g = document.getElementById('google'); const inputs = [...g.querySelectorAll('input')]; return g.textContent.includes('Redirect address') && g.querySelector('code').textContent === location.origin + '/oauth/callback' && inputs.some(i => i.placeholder.startsWith('Client ID')) && inputs.some(i => i.type === 'password') && inputs.some(i => i.type === 'checkbox' && !i.checked) && [...g.querySelectorAll('button')].some(b => b.textContent === 'Connect'); })()`));
check('the checkbox sits beside its words, which are plain', await evaluate(`(() => { const l = document.querySelector('#google label'), c = getComputedStyle(l); return c.display === 'flex' && c.fontWeight === '400'; })()`));
await evaluate(`document.getElementById('google').scrollIntoView({ block: 'center' })`);
await sleep(200);
await shot('6d-google-section');
check('connecting without a client ID says what to paste, and opens nothing', await (async () => { await evaluate(`[...document.querySelectorAll('#google button')].find(b => b.textContent === 'Connect').click()`); return await until(`document.getElementById('appsMessage').textContent.includes('client ID')`, 5000); })());
check('the old MCP sign-in client section is still there, without a Google preset', await evaluate(`!!document.getElementById('appClient') && ![...document.getElementById('appPreset').options].some(o => /google/i.test(o.text))`));
// A connected account can't be signed in to here, so the connected state is drawn from stubbed answers: the calendars are ticks, and a tick is saved at once.
await evaluate(`(() => {
  window.__puts = [];
  window.__realFetch = window.fetch;
  let used = { personal: true, team: true };
  window.fetch = async (path, opts = {}) => {
    if (path !== '/api/nextcloud/calendars') return window.__realFetch(path, opts);
    if (opts.method === 'PUT') { const ids = JSON.parse(opts.body).ids; window.__puts.push(ids); used = { personal: ids.includes('personal'), team: ids.includes('team') }; }
    return new Response(JSON.stringify({ custom: window.__puts.length > 0, calendars: [{ id: 'personal', name: 'Personal', writable: true, used: used.personal }, { id: 'team', name: 'Team', writable: false, used: used.team }] }), { headers: { 'content-type': 'application/json' } });
  };
  appsData.nextcloud = { connected: true, user: 'alice', host: 'cloud.example.com' };
  renderNextcloud();
})()`);
check('a connected Nextcloud lists its calendars as ticks, the ones in use ticked and the read-only one marked', await until(`(() => { const rows = [...document.querySelectorAll('#nextcloud .calendars label')]; return rows.length === 2 && rows.every(r => r.querySelector('input').checked) && rows[1].textContent.trim() === 'Team (read only)' && getComputedStyle(rows[0]).display === 'flex' && getComputedStyle(rows[0]).fontWeight === '400'; })()`, 5000));
await evaluate(`document.getElementById('nextcloud').scrollIntoView({ block: 'center' })`);
await sleep(200);
await shot('6e-calendars');
await evaluate(`document.querySelectorAll('#nextcloud .calendars input')[1].click()`);
check('unticking one saves the ticked ones at once, and the list shows it', await until(`JSON.stringify(window.__puts) === '[["personal"]]' && document.getElementById('appsMessage').textContent === 'Saved.' && [...document.querySelectorAll('#nextcloud .calendars input')].map(i => i.checked).join() === 'true,false'`, 5000));
await evaluate(`document.querySelectorAll('#nextcloud .calendars input')[0].click()`);
check('unticking the last one says that nothing is available to the model then', await until(`JSON.stringify(window.__puts) === '[["personal"],[]]' && document.getElementById('appsMessage').textContent.includes('can\\'t use any')`, 5000));
await evaluate(`window.fetch = window.__realFetch; appsData.nextcloud = { connected: false }; renderNextcloud(); document.getElementById('appsMessage').textContent = ''`);
await evaluate(`document.getElementById('appName').value = 'Local Notes'; document.getElementById('appUrl').value = 'http://127.0.0.1:18081/open'; document.getElementById('appAdd').click()`);
check('an app added by address appears as needing no sign-in', await until(`document.getElementById('appList').textContent.includes('local-notes') && document.getElementById('appList').textContent.includes('No sign-in needed')`));
await evaluate(`document.getElementById('appsClose').click()`);
check('the dialog closes, back to the settings', await until(`!document.getElementById('apps').open && document.getElementById('settings').open`));


check('the settings dialog opens with the models, OpenAI\'s and Mistral\'s in their own groups, and a box for the Mistral key', await until(`document.getElementById('settings').open && document.getElementById('modelSelect').options.length === 4 && document.querySelectorAll('#modelSelect optgroup').length === 2 && document.querySelector('#modelSelect optgroup:last-child option').value.startsWith('mistral') && document.getElementById('mistralKeyInput').type === 'password'`));
check('the picker shows this conversation\'s model', await evaluate(`document.getElementById('modelSelect').value === conversationState.model`));
await sleep(300);
await shot('7-settings');
await evaluate(`(() => { document.getElementById('modelSelect').value = 'gpt-6.1-terra'; document.getElementById('settingsSave').click(); })()`);
check('choosing a model there changes this conversation\'s', await until(`!document.getElementById('settings').open && conversationState.model === 'gpt-6.1-terra'`));

// ----- The contents: pages under pages, the path in the header, folding, dragging, and the panel folded away -----
const rows = `[...document.querySelectorAll('#conversationList .entry')].map(r => r.dataset.depth).join()`;
await evaluate(`document.querySelector('#conversationList .entry.current .acts button').click()`);
check('"+" on a page starts a page under it', await until(`conversationState.path.length === 2 && ${rows} === '0,0,1'`));
check('the header shows the path, the page above tappable', await until(`!document.getElementById('crumbs').hidden && document.querySelectorAll('#crumbs button').length === 1`));
await sleep(300);
await shot('9-subpage');
await evaluate(`document.querySelector('#crumbs button').click()`);
check('tapping it opens that page, and the blank sub-page goes away', await until(`conversationState.path.length === 1 && ${rows} === '0,0'`));
await evaluate(`document.querySelector('#conversationList .entry.current .acts button').click()`);
await until(`conversationState.path.length === 2`);
await evaluate(`showTypeBar(true)`);
await call('Input.insertText', { text: 'A sub-page' });
await call('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13, text: '\r' });
await call('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13 });
await until(`document.querySelectorAll('.note.typed').length === 1 && document.querySelectorAll('.note:not(.typed):not(.hint)').length > 0 && !state.busy`, 20000);
await evaluate(`showTypeBar(false)`);
await evaluate(`document.querySelector('#crumbs button').click()`);
check('a sub-page that was written in stays', await until(`conversationState.path.length === 1 && ${rows} === '0,0,1'`));
await evaluate(`document.querySelector('#conversationList .entry.current .fold').click()`);
check('folding a page hides the pages under it', await until(`${rows} === '0,0' && document.querySelector('#conversationList .entry.current .when').textContent === '1 more'`));
await evaluate(`document.querySelector('#conversationList .entry.current .fold').click()`);
await until(`${rows} === '0,0,1'`);
// Drag the sub-page onto the middle of the first page: it goes under that one instead.
const rowAt = async i => JSON.parse(await evaluate(`(() => { const r = document.querySelectorAll('#conversationList .entry .open')[${i}].getBoundingClientRect(); return JSON.stringify([r.left + 40, r.top + r.height / 2]); })()`));
const lastId = await evaluate(`document.querySelectorAll('#conversationList .entry')[2].dataset.id`);
const [fx, fy] = await rowAt(2), [dx, dy] = await rowAt(0);
await mouse('mousePressed', fx, fy);
for (let i = 1; i <= 8; i++) { await mouse('mouseMoved', fx, fy + (dy - fy) * i / 8); await sleep(16); }
check('dragging shows where it would land', await evaluate(`document.querySelector('#conversationList .entry.drop-inside') !== null`));
await mouse("mouseReleased", dx, dy);
check('dropping a page on another puts it under that one', await until(`${rows} === '0,1,0' && document.querySelectorAll('#conversationList .entry')[1].dataset.id === '${lastId}'`));
await evaluate(`document.getElementById('swapSide').click()`);
check('the contents can move to the right, the page making room on that side', await until(`document.body.classList.contains('right') && document.getElementById('contents').getBoundingClientRect().right === innerWidth && document.getElementById('scroller').getBoundingClientRect().left === 0 && document.getElementById('scroller').getBoundingClientRect().right <= innerWidth - 300`));
await sleep(300);
await shot('9a-right');
check('on the right, the pull tab sits on their left edge', await evaluate(`Math.round(document.getElementById('pullTab').getBoundingClientRect().right) === Math.round(document.getElementById('contents').getBoundingClientRect().left)`));
await evaluate(`document.getElementById('swapSide').click()`);
check('and back to the left', await until(`!document.body.classList.contains('right') && document.getElementById('contents').getBoundingClientRect().left === 0`));
check('while open, the pull tab sits on the edge of the contents', await evaluate(`!document.getElementById('pullTab').hidden && Math.round(document.getElementById('pullTab').getBoundingClientRect().left) === Math.round(document.getElementById('contents').getBoundingClientRect().right)`));
// Pulling the tab sets how wide the contents are, and the page makes room.
const tab = JSON.parse(await evaluate(`(() => { const r = document.getElementById('pullTab').getBoundingClientRect(); return JSON.stringify([r.left + r.width / 2, r.top + r.height / 2]); })()`));
await mouse('mousePressed', tab[0], tab[1]);
for (let i = 1; i <= 6; i++) { await mouse('mouseMoved', tab[0] + 20 * i, tab[1]); await sleep(16); }
await mouse('mouseReleased', tab[0] + 120, tab[1]);
check('pulling the tab widens the contents, and the page moves over', await until(`Math.abs(document.getElementById('contents').getBoundingClientRect().width - 420) < 3 && Math.abs(document.getElementById('scroller').getBoundingClientRect().left - 420) < 3 && !document.getElementById('contents').hidden`));
check('a pull is not a tap: they stay open, at that width after a reload too', await evaluate(`localStorage.getItem('longhand.contentsWidth') === '420'`));
await mouse('mousePressed', tab[0] + 120, tab[1]);
for (let i = 1; i <= 6; i++) { await mouse('mouseMoved', tab[0] + 120 - 20 * i, tab[1]); await sleep(16); }
await mouse('mouseReleased', tab[0], tab[1]);
await until(`Math.abs(document.getElementById('contents').getBoundingClientRect().width - 300) < 3`);
await sleep(300);
await evaluate(`document.getElementById('pullTab').click()`);
check('the pull tab folds them away: the page takes the width back and the tab moves to the window\'s edge', await until(`document.getElementById('contents').hidden && !document.getElementById('pullTab').hidden && document.getElementById('pullTab').getBoundingClientRect().left === 0 && !document.body.classList.contains('docked') && document.getElementById('scroller').getBoundingClientRect().left === 0`));
await sleep(300);
await shot('9b-folded');
// The old page is marked, so the checks wait for the reloaded one (the reload returns before the old page is gone).
await evaluate(`window.beforeReload = true`);
await call('Page.reload');
check('it stays folded after a reload', await until(`!window.beforeReload && typeof conversationState !== 'undefined' && conversationState.outline.length === 3 && document.getElementById('contents').hidden && !document.getElementById('pullTab').hidden`));
await evaluate(`document.getElementById('pullTab').click()`);
check('the pull tab brings it back', await until(`!document.getElementById('contents').hidden && document.body.classList.contains('docked')`));
await call('Emulation.setDeviceMetricsOverride', { width: 600, height: 800, deviceScaleFactor: 1, mobile: false });
check('on a narrow window it folds away rather than squeeze the page', await until(`document.getElementById('contents').hidden && !document.body.classList.contains('docked')`));
await evaluate(`document.getElementById('pullTab').click()`);
check('and comes over the page when pulled out', await until(`!document.getElementById('contents').hidden && !document.getElementById('scrim').hidden && document.getElementById('scroller').getBoundingClientRect().left === 0`));
await sleep(300);
await shot('9c-narrow');
await evaluate(`document.querySelectorAll('#conversationList .entry .open')[1].click()`);
check('picking a page there opens it and puts the contents away', await until(`document.getElementById('contents').hidden && conversationState.path.length === 2`));
await call('Emulation.setDeviceMetricsOverride', { width: 1000, height: 700, deviceScaleFactor: 1, mobile: false });

// ----- The clipboard: your own ink, lassoed, copied, deleted and pasted back; text pasted becomes a typed note -----
await evaluate(`document.getElementById('newConversation').click()`);
await until(`document.querySelectorAll('.note').length === 0 && strokes.size === 0`);
const ix = await evaluate(`document.getElementById('sheet').getBoundingClientRect().left`);
await stroke([[ix + 120, 200], [ix + 160, 230], [ix + 200, 200]]);
await stroke([[ix + 220, 200], [ix + 220, 240]]);
await until(`strokes.size === 2`);
const inkLoop = [[ix + 90, 170], [ix + 260, 170], [ix + 260, 260], [ix + 90, 260], [ix + 90, 172]];
await barrel('mousePressed', ...inkLoop[0]);
for (const q of inkLoop.slice(1)) { await barrel('mouseMoved', ...q); await sleep(16); }
await barrel('mouseReleased', ...inkLoop[inkLoop.length - 1]);
check('the lasso around your own writing selects it', await until(`inkSel && inkSel.size === 2`));
await shot('10-ink-selected');
// Dragging inside the frame moves the strokes; undo brings them back, Escape during a drag too, and a drag stops at the edge.
const inkSpot = () => evaluate(`(() => { const b = inkBox(strokes.keys()); return [b.left, b.top].map(v => Math.round(v)).join(','); })()`);
const spotBefore = await inkSpot();
const moveOf = (dx, dy) => spotBefore.split(',').map((v, i) => +v + [dx, dy][i]).join(',');
await stroke([[ix + 170, 210], [ix + 200, 240], [ix + 230, 270]]);
check('dragging inside the frame moves the selected ink, and writes nothing', await inkSpot() === moveOf(60, 60) && await evaluate(`strokes.size === 2 && inkSel.size === 2`));
await shot('10a-ink-moved');
await evaluate(`send({ t: 'undo' })`);
check('undo puts moved ink back, still selected', await until(`Math.round(inkBox(strokes.keys()).left) === ${spotBefore.split(',')[0]}`) && await inkSpot() === spotBefore && await evaluate(`inkSel.size === 2`));
await mouse('mousePressed', ix + 170, 210); await mouse('mouseMoved', ix + 210, 250);
const midDrag = await inkSpot();
await key('Escape', 'Escape', 27);
await mouse('mouseReleased', ix + 210, 250);
check('Escape during a drag puts the ink back and lets go', midDrag === moveOf(40, 40) && await inkSpot() === spotBefore && await evaluate(`!inkSel && strokes.size === 2`));
// The same with the page scrolled: the loop and the drag are where the pointer is.
await evaluate(`scroller.scrollTop = 60`);
await barrel('mousePressed', inkLoop[0][0], inkLoop[0][1] - 60);
for (const q of inkLoop.slice(1)) { await barrel('mouseMoved', q[0], q[1] - 60); await sleep(16); }
await barrel('mouseReleased', inkLoop[4][0], inkLoop[4][1] - 60);
check('the lasso takes what it circles on a scrolled page', await evaluate(`scroller.scrollTop === 60 && !!inkSel && inkSel.size === 2`));
await stroke([[ix + 170, 150], [ix + 200, 170], [ix + 210, 180]]);
check('and dragging moves it with the pointer there too', await inkSpot() === moveOf(40, 30));
await evaluate(`send({ t: 'undo' }); scroller.scrollTop = 0`);
await until(`Math.round(inkBox(strokes.keys()).left) === ${spotBefore.split(',')[0]}`);
await evaluate(`selectInk([...strokes.keys()])`);
await stroke([[ix + 170, 210], [ix + 100, 210], [ix - 200, 210]]);
check('ink dragged past the edge of the sheet stops at it', (await inkSpot()).split(',')[0] === '0');
await evaluate(`send({ t: 'undo' })`);
await until(`Math.round(inkBox(strokes.keys()).left) === ${spotBefore.split(',')[0]}`);
const inkCopied = await evaluate(`(() => { const dt = new DataTransfer(); document.dispatchEvent(new ClipboardEvent('copy', { clipboardData: dt, bubbles: true, cancelable: true })); return dt.getData('text/plain'); })()`);
check('copying puts the ink on the clipboard', inkCopied.startsWith('longhand-ink:') && JSON.parse(inkCopied.slice(13)).strokes.length === 2);
await key('Delete', 'Delete', 46);
check('Delete takes the selected ink off the page', await until(`strokes.size === 0 && !inkSel`));
const pasteOnPage = text => evaluate(`(() => { const dt = new DataTransfer(); dt.setData('text/plain', ${JSON.stringify(text)}); document.dispatchEvent(new ClipboardEvent('paste', { clipboardData: dt, bubbles: true, cancelable: true })); })()`);
await pasteOnPage(inkCopied);
check('pasting brings it back, selected, as writing to ask about', await until(`strokes.size === 2 && inkSel && inkSel.size === 2 && state.canAsk`));
await pasteOnPage(inkCopied);
check('pasting again adds a copy beside it', await until(`strokes.size === 4`) && await evaluate(`Math.min(...[...strokes.values()].slice(2).map(s => bounds(s).left)) > Math.min(...[...strokes.values()].slice(0, 2).map(s => bounds(s).left))`));
await shot('10b-ink-pasted');
await pasteOnPage('Bread, milk, eggs');
check('pasted text becomes a typed note', await until(`[...document.querySelectorAll('.note.typed')].some(n => n.textContent === 'Bread, milk, eggs')`));

// ----- The pens: pick one in the tray, change it with the picker, and it writes (and is read by the model) in its colour -----
await evaluate(`document.getElementById('newConversation').click()`);
await until(`document.querySelectorAll('.note').length === 0 && strokes.size === 0`);
const slot = i => evaluate(`document.querySelectorAll('#pens button')[${i}].click()`);
check('the tray has three pens and a highlighter, the first in use', await evaluate(`document.querySelectorAll('#pens button').length === 4 && document.querySelectorAll('#pens button.on').length === 1 && document.querySelector('#pens button').classList.contains('on')`));
await slot(1);
check('tapping another pen writes with it, with no picker', await evaluate(`penIndex === 1 && document.getElementById('penPicker').hidden && document.querySelectorAll('#pens button')[1].classList.contains('on')`));
await slot(1);
check('tapping the pen in use again opens its picker: five colours, four widths', await evaluate(`!document.getElementById('penPicker').hidden && document.querySelectorAll('#penPicker .swatch').length === 5 && document.querySelectorAll('#penPicker .size').length === 4`));
await evaluate(`document.querySelectorAll('#penPicker .size')[2].click()`);
check('picking a width changes the pen, and the picker stays open', await evaluate(`pens[1].pen === 'red' && pens[1].w === 3.6 && !document.getElementById('penPicker').hidden && JSON.parse(localStorage.getItem('longhand.pens'))[1].w === 3.6`));
await shot('11-pen-picker');
await key('Escape', 'Escape', 27);
check('Escape puts the picker away', await evaluate(`document.getElementById('penPicker').hidden`));
const px = await evaluate(`document.getElementById('sheet').getBoundingClientRect().left`);
await stroke([[px + 120, 200], [px + 180, 230], [px + 240, 200]]);
check('the stroke is written with the pen: red, bold', await until(`strokes.size === 1 && [...strokes.values()][0].pen === 'red' && [...strokes.values()][0].w === 3.6`));
await slot(3);
await slot(3);
check('the highlighter\'s picker has its own colours and no widths', await evaluate(`document.querySelectorAll('#penPicker .swatch').length === 4 && document.querySelectorAll('#penPicker .size').length === 0`));
await evaluate(`document.querySelectorAll('#penPicker .swatch')[2].click()`);
await stroke([[px + 100, 215], [px + 260, 215]]);
check('the highlighter marks see-through, in the colour picked', await until(`strokes.size === 2 && [...strokes.values()][1].hl === true && [...strokes.values()][1].pen === 'pink'`));
await shot('11b-pens-written');
// The picture the model reads: the red stroke in red, the highlighter in pink, on white.
const colours = await evaluate(`(async () => {
  const b64 = await makeSnapshot({ ids: [...strokes.keys()], earlier: [], replies: [] });
  const img = await loadImage('data:image/png;base64,' + b64), c = document.createElement('canvas');
  c.width = img.width; c.height = img.height;
  const g = c.getContext('2d'); g.drawImage(img, 0, 0);
  const d = g.getImageData(0, 0, c.width, c.height).data; let red = 0, pink = 0, black = 0;
  for (let i = 0; i < d.length; i += 4) {
    if (d[i] > 150 && d[i + 1] < 80 && d[i + 2] < 80) red++;
    else if (d[i] > 240 && d[i + 1] > 180 && d[i + 1] < 235 && d[i + 2] > 205 && d[i + 2] < 240) pink++;
    else if (d[i] < 40 && d[i + 1] < 40 && d[i + 2] < 40) black++;
  }
  return JSON.stringify({ red, pink, black });
})()`);
const seen = JSON.parse(colours);
check('the model sees the pens\' colours: red ink and a pink highlight, no black', seen.red > 50 && seen.pink > 50 && seen.black === 0);
const lasso2 = [[px + 90, 170], [px + 280, 170], [px + 280, 260], [px + 90, 260], [px + 90, 172]];
await barrel('mousePressed', ...lasso2[0]);
for (const q of lasso2.slice(1)) { await barrel('mouseMoved', ...q); await sleep(16); }
await barrel('mouseReleased', ...lasso2[lasso2.length - 1]);
await until(`inkSel && inkSel.size === 2`);
const penCopied = await evaluate(`(() => { const dt = new DataTransfer(); document.dispatchEvent(new ClipboardEvent('copy', { clipboardData: dt, bubbles: true, cancelable: true })); return dt.getData('text/plain'); })()`);
await pasteOnPage(penCopied);
check('copied and pasted ink keeps its pens', await until(`strokes.size === 4`) && await evaluate(`[...strokes.values()].slice(2).map(s => (s.pen || '') + (s.hl ? '/hl' : '') + (s.w || '')).join(',') === 'red3.6,pink/hl'`));
await slot(0);
check('back to the first pen', await evaluate(`penIndex === 0 && !erasing`));
// ----- Saving the page as a PDF: the whole page's ink goes on the paper as vectors, and the tray stays off it -----
await evaluate(`preparePrint()`);
check('for printing, every stroke is drawn in the SVG over the sheet', await evaluate(`document.querySelectorAll('#printInk path').length === strokes.size && document.querySelector('#printInk path[stroke-opacity]') !== null`));
const pdf = await call('Page.printToPDF', { preferCSSPageSize: true, printBackground: true });
const pdfBytes = Buffer.from(pdf.result?.data ?? '', 'base64');
fs.writeFileSync(`${outDir}/12-page.pdf`, pdfBytes);
const mediaBox = pdfBytes.toString('latin1').match(/\/MediaBox\s*\[\s*0 0 ([\d.]+) ([\d.]+)\s*\]/);
const sheetPx = await evaluate(`sheetWidth`);
check('the PDF has one page as wide as the sheet, an A4 page tall', pdfBytes.subarray(0, 5).toString() === '%PDF-' && (pdfBytes.toString('latin1').match(/\/Type\s*\/Page\b/g) || []).length === 1
  && mediaBox && Math.abs(+mediaBox[1] - sheetPx * 0.75) < 1 && Math.abs(+mediaBox[2] / +mediaBox[1] - Math.SQRT2) < 0.05);
await evaluate(`finishPrint()`);
check('after printing the page is as it was', await evaluate(`!document.getElementById('printInk') && !printing`));

// ----- Longhand Score: a head and its stem written on the staff become a quarter note, the ink comes off, undo takes it back -----
await call('Page.navigate', { url: pageUrl.replace(/\/?$/, '/') + 'score' });
check('the score app opens on empty staves', await until(`document.querySelector('#engraving svg') !== null && typeof pending !== 'undefined'`));
const notesDrawn = `document.querySelectorAll('#engraving svg path').length`;
const before = await evaluate(notesDrawn);
const page = JSON.parse(await evaluate(`(() => { const r = document.getElementById('scoreInk').getBoundingClientRect(); return JSON.stringify({ x: r.left, y: r.top, k: r.width / 1000 }); })()`));
const at = (x, y) => [page.x + x * page.k, page.y + y * page.k];
const g = 96 + 3 * 24; // the treble staff's G line
await stroke(Array.from({ length: 121 }, (_, i) => { const a = 3.2 * 2 * Math.PI * i / 120, f = 1 - 0.75 * i / 120; return at(300 + 14.4 * f * Math.cos(a), g + 10 * f * Math.sin(a)); }));
await stroke(Array.from({ length: 21 }, (_, i) => at(314.4, g - 82 * i / 20)));
check('the pen\'s ink shows while it is written', await evaluate(`pending.length === 2`));
check('when the pen rests it is read: engraved, and the ink taken off', await until(`pending.length === 0 && ${notesDrawn} > ${before}`, 5000));
await shot('8-score');
await evaluate(`document.getElementById('undo').click()`);
check('undo takes the note back', await until(`${notesDrawn} === ${before}`, 5000));
console.log('console:', JSON.stringify(logs.slice(0, 10)));
check('no script errors', !logs.some(l => l.startsWith('EXCEPTION')));
ws.close();
process.exit(results.every(Boolean) ? 0 : 1);
