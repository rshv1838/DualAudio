/* DualAudio UI. Talks to the C# host through WebView2 messages; when opened in a
   plain browser it runs against a built-in mock so the design can be previewed. */
'use strict';

(() => {
  const $ = (s, root = document) => root.querySelector(s);
  const $$ = (s, root = document) => [...root.querySelectorAll(s)];
  const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const svg = (id, cls = '') => `<svg class="${cls}"><use href="#i-${id}"/></svg>`;
  const spinner = '<svg class="spinner" viewBox="0 0 24 24"><path d="M21 12a9 9 0 1 1-6.2-8.56"/></svg>';
  const clamp = (v, lo, hi) => Math.min(hi, Math.max(lo, v));

  const ui = {
    state: null,
    status: null,
    apps: null,
    page: 'devices',
    btBusy: new Map(),      // key -> timeout id
    mirrorBusy: false,
    rendered: {},           // section -> json of last render input
    meters: {},             // element id -> { target, value }
  };

  /* ------------------------------------------------------------------ bridge */

  const webview = window.chrome && window.chrome.webview;
  const mock = webview ? null : createMock();
  const send = (type, data = {}) => {
    const msg = { type, ...data };
    if (webview) webview.postMessage(msg);
    else mock.receive(msg);
  };

  function onMessage(msg) {
    if (!msg || typeof msg !== 'object') return;
    switch (msg.type) {
      case 'state': applyState(msg); break;
      case 'status': applyStatus(msg); break;
      case 'apps': applyApps(msg); break;
      case 'toast': toast(msg.text, msg.kind); break;
      case 'btResult': finishBt(msg.key); break;
      case 'wallpaper': applyWallpaper(msg); break;
      case 'geometry': placeWallpaper(msg); break;
      case 'page': showPage(msg.page); break;
    }
  }
  if (webview) webview.addEventListener('message', e => onMessage(e.data));

  /* ------------------------------------------------------------------ helpers */

  function kindOf(d) {
    const n = `${d.title} ${d.sub || ''}`.toLowerCase();
    if (d.capture) return 'mic';
    if (/cable|virtual|voicemeeter|vb-audio/.test(n)) return 'cable';
    if (/hdmi|displayport|display audio|monitor|nvidia high definition|amd high definition|ultragear|\btv\b/.test(n)) return 'monitor';
    if (/speaker|flip|charge|boom|soundlink|soundcore|echo|sonos|homepod|partybox|soundbar|clip/.test(n)) return 'speaker';
    if (d.isBluetooth || /headphone|headset|earbud|buds|pods/.test(n)) return 'headphones';
    return 'speaker';
  }

  function changed(section, value) {
    const json = JSON.stringify(value);
    if (ui.rendered[section] === json) return false;
    ui.rendered[section] = json;
    return true;
  }

  function setSliderFill(input) {
    const p = (input.value - input.min) / (input.max - input.min) * 100;
    input.style.setProperty('--p', `${p}%`);
  }

  function throttle(fn, ms) {
    let last = 0, timer = null, pending = null;
    return (...args) => {
      pending = args;
      const now = performance.now();
      const run = () => { last = performance.now(); timer = null; fn(...pending); };
      if (now - last >= ms) run();
      else if (!timer) timer = setTimeout(run, ms - (now - last));
    };
  }

  /* ------------------------------------------------------------------ navigation */

  function showPage(page) {
    if (!$(`#page-${page}`)) return;
    ui.page = page;
    $$('.nav-item').forEach(b => b.classList.toggle('active', b.dataset.page === page));
    $$('.page').forEach(p => p.classList.toggle('active', p.id === `page-${page}`));
    $('.content').scrollTop = 0;
    closePopover();
    if (page === 'apps') send('apps.refresh', { showAll: $('#show-all-apps').checked });
    send('page', { page });
  }

  $$('.nav-item').forEach(b => b.addEventListener('click', () => showPage(b.dataset.page)));
  document.addEventListener('click', e => {
    const goto = e.target.closest('[data-goto]');
    if (goto) showPage(goto.dataset.goto);
    const open = e.target.closest('[data-open]');
    if (open) send('open', { target: open.dataset.open });
    const action = e.target.closest('[data-action]');
    if (action && action.dataset.action === 'refresh') {
      spinOnce(action);
      send('refresh');
    }
  });

  function spinOnce(button) {
    const s = button.querySelector('svg');
    if (!s) return;
    s.animate([{ transform: 'rotate(0)' }, { transform: 'rotate(360deg)' }], { duration: 650, easing: 'cubic-bezier(.2,.8,.2,1)' });
  }

  /* ------------------------------------------------------------------ state */

  function applyState(s) {
    ui.state = s;
    ui.mirrorBusy = false;
    const root = document.documentElement;
    root.dataset.theme = s.theme || 'dark';
    root.dataset.glass = s.glass || 'solid';
    renderBluetooth();
    renderSource();
    renderOutputs();
    renderMirror();
    renderSettings();
    if (ui.status) applyStatus(ui.status);
  }

  /* ------------------------------------------------------------------ bluetooth */

  function renderBluetooth() {
    const list = ui.state.bluetooth || [];
    const busy = [...ui.btBusy.keys()];
    if (!changed('bt', [list, busy])) return;

    $('#bt-grid').innerHTML = list.map(d => {
      const isBusy = ui.btBusy.has(d.key);
      const k = kindOf({ title: d.name, isBluetooth: true });
      const button = isBusy
        ? `<button class="btn" disabled>${spinner}<span>${d.connected ? 'Disconnecting…' : 'Connecting…'}</span></button>`
        : d.canControl === false
          ? `<button class="btn ghost" data-open="bluetooth"><span>Open Bluetooth settings</span></button>`
        : d.connected
          ? `<button class="btn ghost" data-bt="${esc(d.key)}" data-connect="0"><span>Disconnect</span></button>`
          : `<button class="btn primary" data-bt="${esc(d.key)}" data-connect="1"><svg><use href="#i-bluetooth"/></svg><span>Connect</span></button>`;
      return `
        <article class="device glass ${d.connected ? 'connected' : ''}">
          <div class="device-top">
            <div class="device-icon">${svg(k)}</div>
            ${d.connected ? '<span class="pill good">Connected</span>' : '<span class="pill">Not connected</span>'}
          </div>
          <div>
            <div class="device-name" title="${esc(d.name)}">${esc(d.name)}</div>
            <div class="device-sub">${esc(d.profiles || 'Bluetooth audio')}</div>
          </div>
          ${button}
        </article>`;
    }).join('');

    $('#bt-empty').classList.toggle('hidden', list.length > 0);
    const connected = list.filter(d => d.connected).length;
    const next = $('#bt-next');
    next.classList.toggle('hidden', list.length === 0);
    $('#bt-next-text').textContent =
      connected >= 2 ? `${connected} devices connected — ready to listen together.`
        : connected === 1 ? 'One device connected. Connect a second one to hear the same sound on both.'
          : 'Switch on your headphones or speakers and press Connect.';
  }

  $('#bt-grid').addEventListener('click', e => {
    const b = e.target.closest('[data-bt]');
    if (!b) return;
    const key = b.dataset.bt;
    ui.btBusy.set(key, setTimeout(() => finishBt(key), 20000));
    send('bt', { key, connect: b.dataset.connect === '1' });
    renderBluetooth();
  });

  function finishBt(key) {
    clearTimeout(ui.btBusy.get(key));
    ui.btBusy.delete(key);
    if (ui.state) renderBluetooth();
  }

  /* ------------------------------------------------------------------ source picker */

  function currentSource() {
    const s = ui.state;
    if (!s || !s.source) return null;
    return (s.sources || []).find(x => x.id === s.source.id && !!x.loopback === !!s.source.loopback) || null;
  }

  function sourceSub(x) {
    const bits = [x.connected === false ? 'Not connected' : x.loopback ? 'Sound playing on this device' : 'Recording input'];
    if (x.isDefault) bits.push('Windows default');
    if (x.isBluetooth) bits.push('Bluetooth');
    return bits.join(' · ');
  }

  function renderSource() {
    const cur = currentSource();
    const sel = $('#source-select');
    if (!changed('source', [cur, ui.state.sources])) return;
    sel.setAttribute('role', 'button');
    sel.tabIndex = 0;
    sel.innerHTML = cur
      ? `<div class="s-icon">${svg(kindOf({ ...cur, capture: !cur.loopback }))}</div>
         <div class="s-text"><div class="s-title">${esc(cur.title)}</div><div class="s-sub">${esc(sourceSub(cur))}</div></div>
         ${svg('chevron', 'chev')}`
      : `<div class="s-icon">${svg('speaker')}</div>
         <div class="s-text"><div class="s-title">Choose a device</div><div class="s-sub">Pick the device Windows plays your sound on</div></div>
         ${svg('chevron', 'chev')}`;
    $('#make-default').classList.toggle('hidden', !cur || !cur.loopback || cur.isDefault);
  }

  function openSourcePicker() {
    const sources = ui.state.sources || [];
    const cur = currentSource();
    const option = x => ({
      key: `${x.id}|${x.loopback ? 1 : 0}`,
      icon: kindOf({ ...x, capture: !x.loopback }),
      title: x.title,
      sub: [x.sub, x.isDefault ? 'Windows default' : '', x.connected === false ? 'not connected' : ''].filter(Boolean).join(' · '),
      value: x,
    });
    openPopover($('#source-select'), [
      { label: 'Copy what a device plays', options: sources.filter(x => x.loopback).map(option) },
      { label: 'Copy a recording input', options: sources.filter(x => !x.loopback).map(option) },
    ], cur ? `${cur.id}|${cur.loopback ? 1 : 0}` : null, opt => {
      send('source', { id: opt.value.id, loopback: !!opt.value.loopback });
    });
  }
  $('#source-select').addEventListener('click', openSourcePicker);
  $('#source-select').addEventListener('keydown', e => {
    if (popover) return; // the open list handles the keys
    if (e.key === 'Enter' || e.key === ' ' || e.key === 'ArrowDown') { e.preventDefault(); openSourcePicker(); }
  });
  $('#make-default').addEventListener('click', () => send('makeDefault'));

  /* ------------------------------------------------------------------ outputs */

  const sendVolume = throttle((id, volume) => send('output', { id, volume }), 60);

  function renderOutputs() {
    const list = ui.state.outputs || [];
    const box = $('#outputs');
    $$('.empty', box).forEach(el => el.remove());
    const existing = new Map($$('.output', box).map(el => [el.dataset.id, el]));
    const seen = new Set();

    list.forEach(o => {
      seen.add(o.id);
      let row = existing.get(o.id);
      if (!row) {
        row = document.createElement('div');
        row.className = 'output glass';
        row.dataset.id = o.id;
        row.innerHTML = `
          <label title="Play on this device"><input type="checkbox" class="o-enable"><span class="switch"></span></label>
          <div class="o-icon"></div>
          <div class="o-name"><div class="o-title"></div><div class="o-sub"></div></div>
          <div class="o-vol">${svg('volume')}<input type="range" class="slider o-volume" min="0" max="150" step="1"><span class="val"></span></div>
          <div class="stepper" title="Delay this device to line it up with the others">
            <button class="o-dec" aria-label="Less delay">−</button><input type="number" class="o-delay" min="0" max="1500" step="10"><span>ms</span><button class="o-inc" aria-label="More delay">+</button>
          </div>
          <div class="o-status"><span class="pill">Off</span></div>`;
        wireOutput(row);
      }
      box.appendChild(row); // keeps order
      updateOutput(row, o);
    });
    existing.forEach((el, id) => { if (!seen.has(id)) el.remove(); });

    const on = list.filter(o => o.enabled && !o.isSource).length;
    $('#outputs-count').textContent = list.length ? `${on} of ${list.filter(o => !o.isSource).length} on` : '';
    if (!list.length) box.innerHTML = '<div class="empty glass"><div class="empty-icon">' + svg('speaker') + '</div><h3>No playback devices</h3><p>Connect a Bluetooth device or plug in speakers.</p></div>';
  }

  function updateOutput(row, o) {
    const active = document.activeElement;
    row.classList.toggle('on', !!o.enabled && !o.isSource);
    row.classList.toggle('off', !o.enabled && !o.isSource);
    row.classList.toggle('source', !!o.isSource);
    const k = kindOf(o);
    if (row.dataset.kind !== k) { row.dataset.kind = k; $('.o-icon', row).innerHTML = svg(k); }
    $('.o-title', row).textContent = o.title;
    $('.o-title', row).title = o.title;
    const tags = [];
    if (o.isSource) tags.push('<span class="tag">Source</span>');
    else if (o.isDefault) tags.push('<span class="tag">Windows default</span>');
    if (o.isBluetooth) tags.push('<span class="tag">Bluetooth</span>');
    $('.o-sub', row).innerHTML = `<span>${esc(o.sub || '')}</span>${tags.join('')}`;

    const en = $('.o-enable', row);
    en.checked = !!o.enabled || !!o.isSource;
    en.disabled = !!o.isSource;
    const vol = $('.o-volume', row);
    if (active !== vol && !row.dragging) { vol.value = o.volume; setSliderFill(vol); $('.val', row).textContent = `${o.volume}%`; }
    const delay = $('.o-delay', row);
    if (active !== delay) delay.value = o.delay;
    row.dataset.enabled = o.enabled ? '1' : '0';
    updateOutputStatus(row);
  }

  function wireOutput(row) {
    const id = row.dataset.id;
    $('.o-enable', row).addEventListener('change', e => send('output', { id, enabled: e.target.checked }));
    const vol = $('.o-volume', row);
    vol.addEventListener('pointerdown', () => { row.dragging = true; });
    vol.addEventListener('pointerup', () => { row.dragging = false; });
    vol.addEventListener('input', () => {
      setSliderFill(vol);
      $('.val', row).textContent = `${vol.value}%`;
      sendVolume(id, +vol.value);
    });
    vol.addEventListener('change', () => { row.dragging = false; send('output', { id, volume: +vol.value }); });
    const delay = $('.o-delay', row);
    const commit = v => {
      v = clamp(Math.round(+v || 0), 0, 1500);
      delay.value = v;
      send('output', { id, delay: v });
    };
    delay.addEventListener('change', () => commit(delay.value));
    delay.addEventListener('keydown', e => { if (e.key === 'Enter') delay.blur(); });
    $('.o-dec', row).addEventListener('click', () => commit(+delay.value - 10));
    $('.o-inc', row).addEventListener('click', () => commit(+delay.value + 10));
  }

  function updateOutputStatus(row) {
    const pill = $('.o-status .pill', row);
    const id = row.dataset.id;
    const o = (ui.state.outputs || []).find(x => x.id === id);
    if (!o) return;
    const running = ui.status ? ui.status.running : ui.state.mirror && ui.state.mirror.running;
    const st = ui.status && (ui.status.outputs || []).find(x => x.id === id);
    let cls = '', text = 'Off', title = '';
    if (o.isSource) { cls = 'accent'; text = 'Plays directly'; title = 'This device is the source — it plays the sound itself.'; }
    else if (!o.enabled) { cls = ''; text = 'Off'; }
    else if (!running) { cls = o.connected === false ? 'warn' : ''; text = o.connected === false ? 'Not connected' : 'Ready'; }
    else if (!st) { cls = 'accent'; text = 'Starting…'; }
    else if (st.state === 'Playing' && st.buffering) {
      const silent = ui.status.source && ui.status.source.silent;
      cls = 'accent'; text = silent ? 'Waiting for sound' : 'Buffering…';
    }
    else if (st.state === 'Playing') { cls = 'good'; text = 'Playing'; title = `${st.message || 'Playing'} · ${Math.round(st.bufferedMs)} ms buffered`; }
    else if (st.state === 'Starting') { cls = 'accent'; text = 'Starting…'; }
    else if (st.state === 'Waiting') { cls = 'warn'; text = st.message || 'Waiting for device'; }
    else { cls = 'bad'; text = st.message || 'Problem'; }
    pill.className = `pill ${cls}`;
    pill.textContent = text;
    pill.title = title || text;
  }

  /* ------------------------------------------------------------------ mirroring */

  function renderMirror() {
    const s = ui.state;
    const running = !!(s.mirror && s.mirror.running);
    const power = $('#power');
    power.classList.toggle('on', running);
    power.classList.toggle('busy', ui.mirrorBusy);
    power.setAttribute('aria-label', running ? 'Stop sharing' : 'Start sharing');
    $('#power-label').textContent = running ? 'Sharing' : 'Start sharing';
    $('.hero').classList.toggle('running', running);

    const mini = $('#mini-toggle');
    mini.className = running ? 'btn block' : 'btn primary block';
    mini.innerHTML = running ? `${svg('stop')}<span>Stop sharing</span>` : `${svg('play')}<span>Start sharing</span>`;
    mini.disabled = ui.mirrorBusy;

    const buffer = $('#buffer');
    if (document.activeElement !== buffer && s.mirror) {
      buffer.value = s.mirror.bufferMs;
      setSliderFill(buffer);
      $('#buffer-pill').textContent = `${s.mirror.bufferMs} ms`;
    }
    updateMiniAndSource();
  }

  function toggleMirror() {
    if (ui.mirrorBusy) return;
    ui.mirrorBusy = true;
    $('#power').classList.add('busy');
    $('#mini-toggle').disabled = true;
    send('mirror.toggle');
    setTimeout(() => { if (ui.mirrorBusy) { ui.mirrorBusy = false; renderMirror(); } }, 8000);
  }
  $('#power').addEventListener('click', toggleMirror);
  $('#mini-toggle').addEventListener('click', toggleMirror);

  const buffer = $('#buffer');
  buffer.addEventListener('input', () => { setSliderFill(buffer); $('#buffer-pill').textContent = `${buffer.value} ms`; });
  buffer.addEventListener('change', () => send('buffer', { ms: +buffer.value }));

  function updateMiniAndSource() {
    const s = ui.state;
    if (!s) return;
    const st = ui.status;
    const running = st ? st.running : !!(s.mirror && s.mirror.running);
    const cur = currentSource();
    const outs = (s.outputs || []).filter(o => o.enabled && !o.isSource);
    const playing = st ? (st.outputs || []).filter(o => o.state === 'Playing').length : 0;

    const dot = $('#mini-dot');
    let title, sub, dotCls = '';
    if (!running) {
      title = 'Not sharing';
      sub = outs.length ? `Ready for ${outs.length} device${outs.length > 1 ? 's' : ''}` : 'Same sound on several devices';
    } else {
      const silent = st && st.source && st.source.silent;
      title = `Sharing to ${playing} device${playing === 1 ? '' : 's'}`;
      sub = st && st.summary ? st.summary : cur ? `From ${cur.title}` : '';
      dotCls = st && st.source && !st.source.active ? 'warn' : playing < outs.length ? 'warn' : silent ? '' : 'good';
    }
    dot.className = `dot ${dotCls}`;
    $('#mini-title').textContent = title;
    $('#mini-sub').textContent = sub;

    let text;
    if (st && st.source && st.source.message) text = st.source.message;
    else if (!cur) text = 'Choose the device Windows is playing to.';
    else if (!running) text = outs.length ? `Ready to copy to ${outs.length} device${outs.length > 1 ? 's' : ''}.` : 'Switch on at least one device below.';
    else if (st && st.source && st.source.silent) text = 'Waiting for sound — play something.';
    else text = `Copying the sound of ${cur.title}.`;
    $('#source-status').textContent = text;
  }

  /* ------------------------------------------------------------------ status & meters */

  function applyStatus(st) {
    ui.status = st;
    if (!ui.state) return;
    if (ui.state.mirror && st.running !== ui.state.mirror.running) {
      ui.state.mirror.running = st.running;
      renderMirror();
    }
    $$('.output').forEach(updateOutputStatus);
    updateMiniAndSource();
    const level = toLevel(st.peak);
    setMeter('source-meter', level);
    setMeter('mini-meter', level);
  }

  function toLevel(peak) {
    if (!peak || peak <= 0) return 0;
    const db = 20 * Math.log10(peak);
    return clamp((db + 54) / 54, 0, 1);
  }

  let meterFrame = 0;
  function setMeter(id, target) {
    const m = ui.meters[id] || (ui.meters[id] = { value: 0, target: 0, el: document.getElementById(id) });
    m.target = target;
    if (!meterFrame) meterFrame = requestAnimationFrame(tickMeters);
  }
  function tickMeters() {
    meterFrame = 0;
    let moving = false;
    for (const m of Object.values(ui.meters)) {
      const k = m.target > m.value ? 0.45 : 0.08; // fast attack, slow release
      m.value += (m.target - m.value) * k;
      if (Math.abs(m.target - m.value) < 0.002) m.value = m.target;
      else moving = true;
      m.el.style.width = `${(m.value * 100).toFixed(1)}%`;
    }
    if (moving) meterFrame = requestAnimationFrame(tickMeters);
  }

  /* ------------------------------------------------------------------ apps */

  function applyApps(msg) {
    ui.apps = msg;
    const list = $('#app-list');
    const items = msg.items || [];
    const available = !ui.state || !ui.state.apps || ui.state.apps.available !== false;
    $('#apps-empty').classList.toggle('hidden', items.length > 0);
    list.classList.toggle('hidden', items.length === 0);
    $('#apps-reset').disabled = !available;
    const note = $('#apps-note');
    note.textContent = available
      ? 'If an app keeps using its old device, pause and play again — some apps need a restart.'
      : `Per-app devices aren't available on this PC: ${ui.state.apps.error || 'Windows refused the request.'}`;

    if (!changed('apps', [items, msg.choices, available])) return;
    list.innerHTML = items.map(a => {
      const choice = (msg.choices || []).find(c => c.id === a.deviceId);
      const label = a.deviceId ? (choice ? choice.title : 'Another device') : 'Windows default';
      return `
        <div class="app-row" data-pid="${a.pid}">
          <div class="app-icon">${a.icon ? `<img src="${esc(a.icon)}" alt="">` : svg('app')}</div>
          <div style="min-width:0"><div class="app-name">${esc(a.name)}</div><div class="app-exe">${esc(a.exe || '')}</div></div>
          <div class="app-state ${a.playing ? 'playing' : ''}">${a.playing ? '<span class="eq"><i></i><i></i><i></i><i></i></span>Playing' : 'Quiet'}</div>
          <button class="select compact" data-app="${a.pid}" ${available ? '' : 'disabled'}>
            <div class="s-icon">${svg(a.deviceId ? kindOf(choice || { title: '' }) : 'star')}</div>
            <div class="s-text"><div class="s-title">${esc(label)}</div></div>
            ${svg('chevron', 'chev')}
          </button>
        </div>`;
    }).join('');
  }

  $('#app-list').addEventListener('click', e => {
    const b = e.target.closest('[data-app]');
    if (!b || !ui.apps) return;
    const pid = +b.dataset.app;
    const app = (ui.apps.items || []).find(a => a.pid === pid);
    const options = [{ key: '', icon: 'star', title: 'Windows default', sub: 'Follow the default device', value: null }]
      .concat((ui.apps.choices || []).map(c => ({ key: c.id, icon: kindOf(c), title: c.title, sub: c.sub, value: c.id })));
    openPopover(b, [{ label: `Play ${app ? app.name : 'this app'} on`, options }], app && app.deviceId ? app.deviceId : '', opt => {
      send('apps.set', { pid, deviceId: opt.value });
    });
  });
  $('#show-all-apps').addEventListener('change', e => send('apps.refresh', { showAll: e.target.checked }));
  $('#apps-refresh').addEventListener('click', e => { spinOnce(e.currentTarget); send('apps.refresh', { showAll: $('#show-all-apps').checked }); });
  let resetArmed = null;
  $('#apps-reset').addEventListener('click', e => {
    const b = e.currentTarget;
    if (resetArmed) {
      clearTimeout(resetArmed); resetArmed = null;
      b.classList.remove('danger'); b.querySelector('span').textContent = 'Reset all';
      send('apps.reset');
      return;
    }
    b.classList.add('danger');
    b.querySelector('span').textContent = 'Click again to reset';
    resetArmed = setTimeout(() => { resetArmed = null; b.classList.remove('danger'); b.querySelector('span').textContent = 'Reset all'; }, 3500);
  });

  /* ------------------------------------------------------------------ settings */

  const glassNotes = {
    acrylic: 'Acrylic shows a frosted, blurred view of whatever is behind the window.',
    mica: 'Mica tints the window with a soft blur of your desktop wallpaper.',
    solid: 'Solid uses a plain background — lightest on battery.',
  };

  function renderSettings() {
    const s = ui.state;
    $$('[data-option]').forEach(cb => { cb.checked = !!(s.options && s.options[cb.dataset.option]); });
    const setting = s.glassSetting || 'auto';
    $$('#glass-mode button').forEach(b => {
      b.classList.toggle('active', b.dataset.glass === setting);
      b.disabled = b.dataset.glass === 'acrylic' && !s.acrylicSupported;
      b.title = b.disabled ? 'Needs Windows 11 (22H2 or later) with transparency effects switched on' : '';
    });
    let note = glassNotes[s.glass] || '';
    if (setting === 'auto') note = `Auto picked ${s.glass[0].toUpperCase()}${s.glass.slice(1)}. ${note}`;
    if (!s.acrylicSupported) note += ' Acrylic needs Windows 11 22H2 or later.';
    else if (s.transparency === false) note += ' Transparency effects are off in Windows settings, so glass looks solid.';
    $('#glass-note').textContent = note;
    $('#about').textContent = `DualAudio ${s.version || ''} · Settings and log in %APPDATA%\\DualAudio`;
  }

  $$('[data-option]').forEach(cb => cb.addEventListener('change', () => send('option', { name: cb.dataset.option, value: cb.checked })));
  $$('#glass-mode button').forEach(b => b.addEventListener('click', () => send('glass', { mode: b.dataset.glass })));

  /* ------------------------------------------------------------------ wallpaper (Mica emulation) */

  // The host sends physical pixels: the window's offset inside its monitor and the monitor size.
  let wallpaperGeo = { x: 0, y: 0, w: 1920, h: 1080 };
  function applyWallpaper(w) {
    const wp = $('#wallpaper');
    wp.style.backgroundImage = w.url ? `url("${w.url}")` : 'none';
    placeWallpaper(w);
  }
  function placeWallpaper(g) {
    if (g.monitor) wallpaperGeo = { ...wallpaperGeo, w: g.monitor.w, h: g.monitor.h };
    if ('x' in g) wallpaperGeo = { ...wallpaperGeo, x: g.x, y: g.y };
    const k = window.devicePixelRatio || 1;
    const wp = $('#wallpaper');
    wp.style.width = `${wallpaperGeo.w / k}px`;
    wp.style.height = `${wallpaperGeo.h / k}px`;
    wp.style.transform = `translate(${-wallpaperGeo.x / k}px, ${-wallpaperGeo.y / k}px)`;
  }

  /* ------------------------------------------------------------------ popover (custom dropdown) */

  let popover = null;
  function openPopover(anchor, groups, selectedKey, onPick) {
    closePopover();
    const el = $('#popover');
    const flat = [];
    el.innerHTML = groups.filter(g => g.options.length).map(g => `
      <div class="group">${esc(g.label)}</div>
      ${g.options.map(o => {
        flat.push(o);
        return `<button class="opt ${o.key === selectedKey ? 'selected' : ''}" data-i="${flat.length - 1}" role="option">
          ${svg(o.icon)}<span class="o-t">${esc(o.title)}${o.sub ? `<div class="o-s">${esc(o.sub)}</div>` : ''}</span>${svg('check', 'check')}
        </button>`;
      }).join('')}`).join('') || '<div class="group">Nothing to choose</div>';
    el.hidden = false;

    const r = anchor.getBoundingClientRect();
    const width = Math.max(r.width, 280);
    el.style.width = `${width}px`;
    el.style.left = `${clamp(r.left, 8, innerWidth - width - 8)}px`;
    const below = innerHeight - r.bottom - 12;
    const h = Math.min(el.scrollHeight, 360);
    if (below >= h || below >= r.top) { el.style.top = `${r.bottom + 6}px`; el.style.maxHeight = `${Math.min(360, below)}px`; }
    else { el.style.top = `${Math.max(8, r.top - 6 - h)}px`; el.style.maxHeight = `${Math.min(360, r.top - 14)}px`; }
    anchor.setAttribute('aria-expanded', 'true');

    const opts = $$('.opt', el);
    let focus = Math.max(0, opts.findIndex(o => o.classList.contains('selected')));
    const setFocus = i => { opts.forEach(o => o.classList.remove('focus')); focus = i; if (opts[i]) { opts[i].classList.add('focus'); opts[i].scrollIntoView({ block: 'nearest' }); } };
    setFocus(focus);
    const pick = i => { const o = flat[i]; closePopover(); if (o) onPick(o); };

    const onClick = e => {
      const opt = e.target.closest('.opt');
      if (opt) { pick(+opt.dataset.i); return; }
      if (!el.contains(e.target) && !anchor.contains(e.target)) closePopover();
    };
    const onKey = e => {
      if (e.key === 'Escape') { closePopover(); anchor.focus(); }
      else if (e.key === 'ArrowDown') { e.preventDefault(); setFocus(Math.min(opts.length - 1, focus + 1)); }
      else if (e.key === 'ArrowUp') { e.preventDefault(); setFocus(Math.max(0, focus - 1)); }
      else if (e.key === 'Enter') { e.preventDefault(); pick(focus); }
    };
    const onScroll = e => { if (!el.contains(e.target)) closePopover(); };
    const self = { anchor, cleanup: null };
    // Listen for outside clicks from the next tick, so the click that opened the list doesn't close it.
    setTimeout(() => { if (popover === self) document.addEventListener('click', onClick); }, 0);
    document.addEventListener('keydown', onKey);
    document.addEventListener('scroll', onScroll, true);
    window.addEventListener('resize', closePopover);
    popover = self;
    self.cleanup = () => {
      document.removeEventListener('click', onClick);
      document.removeEventListener('keydown', onKey);
      document.removeEventListener('scroll', onScroll, true);
      window.removeEventListener('resize', closePopover);
    };
  }
  function closePopover() {
    if (!popover) return;
    popover.cleanup();
    popover.anchor.setAttribute('aria-expanded', 'false');
    popover = null;
    $('#popover').hidden = true;
  }

  /* ------------------------------------------------------------------ toasts */

  function toast(text, kind = 'info') {
    if (!text) return;
    const icons = { good: 'check', warn: 'alert', bad: 'alert', info: 'info' };
    const el = document.createElement('div');
    el.className = `toast ${kind}`;
    el.innerHTML = `${svg(icons[kind] || 'info')}<span>${esc(text)}</span>`;
    $('#toasts').appendChild(el);
    while ($('#toasts').children.length > 3) $('#toasts').firstChild.remove();
    setTimeout(() => { el.classList.add('out'); setTimeout(() => el.remove(), 320); }, kind === 'bad' ? 7000 : 4200);
  }

  // Keyboard: Ctrl+1..4 switch pages.
  document.addEventListener('keydown', e => {
    if (e.ctrlKey && e.key >= '1' && e.key <= '4') {
      showPage(['devices', 'share', 'apps', 'settings'][+e.key - 1]);
      e.preventDefault();
    }
  });
  document.addEventListener('contextmenu', e => { if (!e.target.closest('input[type=number]')) e.preventDefault(); });

  const setIdle = idle => document.documentElement.classList.toggle('idle', idle);
  window.addEventListener('blur', () => setIdle(true));
  window.addEventListener('focus', () => setIdle(false));
  document.addEventListener('visibilitychange', () => setIdle(document.hidden));

  send('ready');

  /* ================================================================== mock backend
     Used only outside DualAudio (a normal browser), to preview the design. */

  function createMock() {
    const q = new URLSearchParams(location.search);
    const prefersLight = matchMedia('(prefers-color-scheme: light)').matches;
    const theme = q.get('theme') || (prefersLight ? 'light' : 'dark');
    const glassSetting = q.get('glass') || 'auto';

    const out = (id, title, sub, extra = {}) => ({ id, title, sub, isBluetooth: false, isDefault: false, enabled: false, volume: 100, delay: 0, isSource: false, ...extra });
    const st = {
      type: 'state', theme, glassSetting, acrylicSupported: true, version: '1.1.0 (preview)',
      glass: glassSetting === 'auto' ? 'acrylic' : glassSetting,
      bluetooth: [
        { key: 'a', name: 'WH-1000XM5', connected: true, profiles: 'Stereo audio + Hands-free (calls)' },
        { key: 'b', name: 'JBL Flip 6', connected: true, profiles: 'Stereo audio' },
        { key: 'c', name: 'AirPods Pro', connected: false, profiles: 'Stereo audio + Hands-free (calls)' },
      ],
      sources: [
        { id: 'bt1', title: 'WH-1000XM5', sub: 'Headphones', loopback: true, isDefault: true, isBluetooth: true },
        { id: 'bt2', title: 'JBL Flip 6', sub: 'Speakers', loopback: true, isBluetooth: true },
        { id: 'rt', title: 'Speakers', sub: 'Realtek(R) Audio', loopback: true },
        { id: 'hdmi', title: 'LG ULTRAGEAR', sub: 'NVIDIA High Definition Audio', loopback: true },
        { id: 'cable', title: 'CABLE Input', sub: 'VB-Audio Virtual Cable', loopback: true },
        { id: 'mic', title: 'Microphone', sub: 'Realtek(R) Audio', loopback: false },
      ],
      source: { id: 'bt1', loopback: true },
      outputs: [
        out('bt1', 'WH-1000XM5', 'Headphones', { isBluetooth: true, isDefault: true, isSource: true, enabled: false }),
        out('bt2', 'JBL Flip 6', 'Speakers', { isBluetooth: true, enabled: true, volume: 80, delay: 120 }),
        out('rt', 'Speakers', 'Realtek(R) Audio', { enabled: false, volume: 65 }),
        out('hdmi', 'LG ULTRAGEAR', 'NVIDIA High Definition Audio'),
        out('cable', 'CABLE Input', 'VB-Audio Virtual Cable'),
      ],
      mirror: { running: q.get('running') === '1', bufferMs: 60 },
      options: { closeToTray: true, startWithWindows: false, autoStart: true, showHandsFree: false },
      apps: { available: true },
    };
    if (q.get('empty') === '1') st.bluetooth = [];

    const apps = {
      type: 'apps',
      items: [
        { pid: 1, name: 'Spotify', exe: 'Spotify.exe', playing: true, deviceId: 'bt2', icon: appIcon('#1ed760', '♪') },
        { pid: 2, name: 'Google Chrome', exe: 'chrome.exe', playing: true, deviceId: null, icon: appIcon('#4285f4', '◉') },
        { pid: 3, name: 'Discord', exe: 'Discord.exe', playing: false, deviceId: 'bt1', icon: appIcon('#5865f2', '◆') },
        { pid: 4, name: 'Microsoft Teams', exe: 'ms-teams.exe', playing: false, deviceId: null, icon: null },
      ],
      choices: st.outputs.map(o => ({ id: o.id, title: o.title, sub: o.sub, isBluetooth: o.isBluetooth })),
    };

    const emit = m => setTimeout(() => onMessage(JSON.parse(JSON.stringify(m))), 30);
    const refreshSourceFlags = () => st.outputs.forEach(o => { o.isSource = st.source.loopback && o.id === st.source.id; });
    let t = 0;
    setInterval(() => {
      t += 0.1;
      const peak = st.mirror.running ? 0.25 + 0.55 * Math.abs(Math.sin(t * 2.3) * Math.sin(t * 0.7 + 1)) : 0;
      onMessage({
        type: 'status', running: st.mirror.running, peak,
        source: { active: true, silent: false, message: null },
        outputs: st.outputs.filter(o => o.enabled && !o.isSource).map(o => ({
          id: o.id, state: o.id === 'rt' ? 'Waiting' : 'Playing', message: o.id === 'rt' ? 'Waiting for device' : null, bufferedMs: 61 + Math.sin(t) * 2,
        })),
        summary: null,
      });
    }, 100);

    if (q.get('page')) setTimeout(() => showPage(q.get('page')), 0);
    if (q.get('popover') === 'source') setTimeout(openSourcePicker, 200);
    if (q.get('toast')) setTimeout(() => onMessage({ type: 'toast', text: 'JBL Flip 6 connected.', kind: 'good' }), 100);

    if (glassSetting !== 'solid') {
      // Stand-in for what Windows shows behind an acrylic window.
      const style = document.createElement('style');
      style.textContent = `html[data-glass="acrylic"] .wallpaper{display:block;filter:blur(34px) saturate(1.6)}`;
      document.head.appendChild(style);
    }

    return {
      receive(m) {
        switch (m.type) {
          case 'ready': emit(st); emit({ type: 'wallpaper', url: makeWallpaper(theme === 'light'), monitor: { w: 1920, h: 1080 }, x: 220, y: 140 }); break;
          case 'refresh': emit(st); break;
          case 'bt': setTimeout(() => {
            const d = st.bluetooth.find(x => x.key === m.key); d.connected = m.connect;
            emit({ type: 'btResult', key: m.key, ok: true }); emit(st);
            emit({ type: 'toast', text: `${d.name} ${m.connect ? 'connected' : 'disconnected'}.`, kind: 'good' });
          }, 1200); break;
          case 'mirror.toggle': st.mirror.running = !st.mirror.running; setTimeout(() => emit(st), 500); break;
          case 'source': st.source = { id: m.id, loopback: m.loopback }; refreshSourceFlags(); emit(st); break;
          case 'makeDefault': st.sources.forEach(s => { s.isDefault = s.id === st.source.id; }); st.outputs.forEach(o => { o.isDefault = o.id === st.source.id; });
            emit(st); emit({ type: 'toast', text: 'Windows now plays to this device.', kind: 'good' }); break;
          case 'output': { const o = st.outputs.find(x => x.id === m.id); if ('enabled' in m) o.enabled = m.enabled; if ('volume' in m) o.volume = m.volume; if ('delay' in m) o.delay = m.delay; emit(st); break; }
          case 'buffer': st.mirror.bufferMs = m.ms; emit(st); break;
          case 'apps.refresh': emit(apps); break;
          case 'apps.set': apps.items.find(a => a.pid === m.pid).deviceId = m.deviceId; emit(apps); break;
          case 'apps.reset': apps.items.forEach(a => { a.deviceId = null; }); emit(apps); emit({ type: 'toast', text: 'All apps follow the Windows default again.', kind: 'info' }); break;
          case 'option': st.options[m.name] = m.value; emit(st); break;
          case 'glass': st.glassSetting = m.mode; st.glass = m.mode === 'auto' ? 'acrylic' : m.mode; emit(st); break;
          case 'open': emit({ type: 'toast', text: `Would open: ${m.target}`, kind: 'info' }); break;
        }
      },
    };
  }

  function appIcon(color, glyph) {
    const c = document.createElement('canvas');
    c.width = c.height = 64;
    const g = c.getContext('2d');
    g.fillStyle = color;
    g.beginPath(); g.roundRect(4, 4, 56, 56, 16); g.fill();
    g.fillStyle = '#fff'; g.font = 'bold 32px sans-serif'; g.textAlign = 'center'; g.textBaseline = 'middle';
    g.fillText(glyph, 32, 34);
    return c.toDataURL();
  }

  function makeWallpaper(light) {
    // A colourful abstract "desktop wallpaper" for previews.
    const c = document.createElement('canvas');
    c.width = 480; c.height = 270;
    const g = c.getContext('2d');
    const bg = g.createLinearGradient(0, 0, 480, 270);
    const stops = light ? ['#dfe8ff', '#efe3ff', '#d9f3f7'] : ['#0b1f4d', '#3b1d6e', '#0d3b52'];
    bg.addColorStop(0, stops[0]); bg.addColorStop(.5, stops[1]); bg.addColorStop(1, stops[2]);
    g.fillStyle = bg; g.fillRect(0, 0, 480, 270);
    const blobs = light
      ? [['#ffc2dc', 120, 80, 120], ['#a8e6ff', 360, 60, 110], ['#c9b8ff', 260, 200, 140], ['#ffe0b8', 60, 230, 90]]
      : [['#ff7ab6', 120, 80, 120], ['#4cc9f0', 360, 60, 110], ['#7b61ff', 260, 200, 140], ['#ffb86b', 60, 230, 90]];
    blobs.forEach(([col, x, y, r]) => {
      const rg = g.createRadialGradient(x, y, 0, x, y, r);
      rg.addColorStop(0, col); rg.addColorStop(1, 'transparent');
      g.fillStyle = rg; g.fillRect(0, 0, 480, 270);
    });
    return c.toDataURL('image/jpeg', .9);
  }
})();
