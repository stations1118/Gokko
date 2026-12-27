// 信号制御盤（relaypanel.html）と電子連動装置（denshirendo.html。画面の駅の全部を GokkoFaxStations で渡す）の FAX。その駅あての運転通告書（運転整理の通告。司令用管理画面で入れた運転整理から、サーバーが発行する）が届くと、
// 盤の上に FAX が出てきて、呼び出し音のあと口から紙が押し出されて生えてくる（音は sounds/fax-receive.wav）。
// ・FAX の機械の絵は、紙が出てくる間だけ。出終わると機械は消え、紙だけが同じ場所に残る（× で閉じる）
// ・出てきた紙は「手元の運転通告書」（別の窓。右上の「FAX」で出し入れする）にたまる。押すと、その紙だけを出して読み返せる
//   手元の窓は、紙が届いても位置・大きさが変わらない
// ・確認ボタンはない（FAX なので、出てくるだけ）
// ・取り消された通告書には「取消」の印が付く（あとから取消の通告が届いたときも、手元の紙に印が付く）
// ・どちらの窓も盤の上のどこにでも置ける（上の帯を引っぱる）。大きさは窓の外枠（四辺・四隅）を引っぱって変える。拡大はせず、中身は切り取って見える範囲だけが変わる。それぞれ覚えておく
// ・紙は /api/relay/<駅>/fax/events（届くたびにその駅の今日の一覧が来る）。開いたときの一覧は手元に入れるだけで、印字はしない
(() => {
  const params = new URLSearchParams(location.search);
  const STATIONS = (window.GokkoFaxStations || [params.get('st') || '']).map(s => s.replace(/[^A-Za-z0-9]/g, '')).filter(Boolean);
  const ST = STATIONS.join('・');
  const button = document.getElementById('faxBtn');
  if (!ST || !button) return;

  const store = {
    get(k, d) { try { const v = localStorage.getItem(k); return v == null ? d : (JSON.parse(v) ?? d); } catch (e) { return d; } },
    set(k, v) { try { localStorage.setItem(k, JSON.stringify(v)); } catch (e) {} },
  };
  const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

  const style = document.createElement('style');
  style.textContent = `
    .fx-win { position: fixed; z-index: 44; display: none; filter: drop-shadow(0 8px 20px rgba(0,0,0,.55)); }
    .fx-win.open { display: block; }
    .fx-win .grab { display: flex; align-items: center; gap: 6px; background: #2a3330; color: #e6ece8; font-size: 12px; padding: 3px 6px 3px 10px;
                    border-radius: 8px 8px 0 0; cursor: move; touch-action: none; }
    .fx-win .grab span { flex: 1; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
    .fx-win .grab button { background: none; border: none; color: #e6ece8; font-size: 15px; cursor: pointer; padding: 0 4px; }
    /* 大きさは外枠を引っぱって変える（四辺・四隅）。中身は拡大せず、切り取って見える範囲を変える */
    .fx-win .body { overflow: hidden; max-height: calc(100vh - 60px); }
    .fx-win.sized { background: #2a3330; border-radius: 8px; }
    .fx-win .rz { position: absolute; z-index: 3; touch-action: none; }
    .fx-win .rz[data-e="n"] { left: 8px; right: 8px; top: -3px; height: 6px; cursor: ns-resize; }
    .fx-win .rz[data-e="s"] { left: 8px; right: 8px; bottom: -3px; height: 6px; cursor: ns-resize; }
    .fx-win .rz[data-e="w"] { top: 8px; bottom: 8px; left: -3px; width: 6px; cursor: ew-resize; }
    .fx-win .rz[data-e="e"] { top: 8px; bottom: 8px; right: -3px; width: 6px; cursor: ew-resize; }
    .fx-win .rz[data-e="nw"] { left: -4px; top: -4px; width: 12px; height: 12px; cursor: nwse-resize; }
    .fx-win .rz[data-e="se"] { right: -4px; bottom: -4px; width: 12px; height: 12px; cursor: nwse-resize; }
    .fx-win .rz[data-e="ne"] { right: -4px; top: -4px; width: 12px; height: 12px; cursor: nesw-resize; }
    .fx-win .rz[data-e="sw"] { left: -4px; bottom: -4px; width: 12px; height: 12px; cursor: nesw-resize; }

    /* 紙の窓。受信中（.receiving）だけ FAX の機械を出し、ふだんは紙だけ */
    #faxBox .body { width: 420px; }
    #faxBox.receiving .body { width: 470px !important; height: auto !important; background: #3b4441; border-radius: 0 0 10px 10px; padding: 18px 0 10px; }
    #faxBox:not(.receiving) .fx-machine { display: none; }
    #faxBox:not(.receiving) .fx-out { margin: 0; }
    #faxBox:not(.receiving) .grab { border-radius: 6px 6px 0 0; }

    /* FAX の本体（上から見た卓上の機械）。紙は前の口から出てくる */
    .fx-machine { position: relative; margin: 0 10px; height: 118px; border-radius: 14px 14px 6px 6px;
                  background: linear-gradient(#efeee9, #d6d4cd 70%, #c2c0b8); box-shadow: inset 0 -4px 0 #a9a69e, 0 4px 8px rgba(0,0,0,.35); }
    .fx-machine .tray-in { position: absolute; left: 70px; right: 70px; top: -14px; height: 22px; border-radius: 4px 4px 0 0;
                           background: linear-gradient(#c9c7c0, #e2e0da); box-shadow: inset 0 2px 3px rgba(0,0,0,.25); }
    .fx-machine .tray-in::after { content: ""; position: absolute; left: 14px; right: 14px; top: 5px; height: 10px; background: #fbfbf8; box-shadow: 0 1px 2px rgba(0,0,0,.2); }
    .fx-machine .lcd { position: absolute; left: 18px; top: 22px; width: 196px; height: 40px; border: 3px solid #4a4944; border-radius: 4px;
                       background: linear-gradient(#c9cec4, #b3b9ad); color: #1d221a; font-family: Consolas, "MS Gothic", monospace; font-size: 13px;
                       font-weight: bold; padding: 2px 6px; box-sizing: border-box; line-height: 16px; overflow: hidden; white-space: nowrap; }
    .fx-machine .lcd .blink { animation: fx-blink 1s steps(2, start) infinite; }
    .fx-machine .lamps { position: absolute; left: 230px; top: 24px; display: flex; flex-direction: column; gap: 6px; font-size: 10px; color: #5d5952; }
    .fx-machine .lamps i { display: inline-block; width: 9px; height: 9px; border-radius: 50%; background: #6b6a63; margin-right: 4px; vertical-align: -1px;
                           box-shadow: inset 0 1px 2px rgba(0,0,0,.5); }
    .fx-machine .lamps i.on { background: #4fe36a; box-shadow: 0 0 6px #4fe36a; }
    .fx-machine .lamps i.rx.on { animation: fx-blink .5s steps(2, start) infinite; }
    .fx-machine .keys { position: absolute; right: 16px; top: 18px; display: grid; grid-template-columns: repeat(3, 26px); gap: 4px; }
    .fx-machine .keys b { height: 13px; border-radius: 3px; background: linear-gradient(#fbfbf9, #cfccc5); border: 1px solid #8a867e; box-shadow: 0 2px 0 #8a867e; }
    .fx-machine .name { position: absolute; left: 18px; top: 70px; font-size: 10px; letter-spacing: .3em; color: #77736b; }
    .fx-machine .slot { position: absolute; left: 10px; right: 10px; bottom: 8px; height: 9px; border-radius: 4px; background: #262624;
                        box-shadow: inset 0 2px 3px #000; }
    @keyframes fx-blink { 50% { opacity: .15; } }

    /* 紙。受信中は、紙の口（.slot）の真ん中から本体の手前に重ねて出す */
    .fx-out { position: relative; z-index: 2; margin: -13px auto 0; width: 420px; }
    .fx-out .clip { overflow: hidden; }
    .fx-out .clip.printing { filter: drop-shadow(0 3px 3px rgba(0,0,0,.35)); }
    .fx-sheet { position: relative; width: 420px; background: #fbfbf8; padding: 18px 20px 16px; box-sizing: border-box; color: #333;
                font-family: "Yu Mincho", "Hiragino Mincho ProN", "MS Mincho", serif; }
    #faxBox.receiving .fx-sheet { box-shadow: inset 0 8px 8px -8px rgba(0,0,0,.4); }
    .fx-sheet .tx { font-family: "MS Gothic", Consolas, monospace; font-size: 11px; border-bottom: 1px solid #999; padding-bottom: 4px; margin-bottom: 10px;
                    display: flex; justify-content: space-between; }
    .fx-sheet h2 { text-align: center; font-size: 19px; letter-spacing: .8em; padding-left: .8em; margin: 4px 0 12px; font-weight: 600; }
    .fx-sheet .w { font-family: "BIZ UDGothic", "Yu Gothic", Meiryo, sans-serif; color: #111; font-weight: 700; }
    .fx-sheet .blank { display: inline-block; border-bottom: 1px dotted #333; min-width: 2.5em; text-align: center; padding: 0 4px; }
    .fx-sheet .hl { font-size: 13px; margin: 3px 0; }
    .fx-sheet .hg { display: flex; justify-content: space-between; align-items: flex-end; margin: 6px 0 10px; font-size: 13px; }
    .fx-sheet .big { font-size: 17px; }
    .fx-sheet table { width: 100%; border-collapse: collapse; font-size: 12.5px; }
    .fx-sheet th, .fx-sheet td { border: 1px solid #333; padding: 4px 6px; vertical-align: middle; }
    .fx-sheet th { font-weight: 600; letter-spacing: .3em; text-align: center; height: 22px; }
    .fx-sheet td.kind { width: 78px; text-align: center; letter-spacing: .1em; }
    .fx-sheet td.gist { line-height: 1.7; height: 24px; }
    .fx-sheet ul { list-style: none; margin: 0; padding: 0; }
    .fx-sheet li { padding-left: 1.1em; text-indent: -1.1em; }
    .fx-sheet li::before { content: "・"; }
    .fx-sheet td.other { height: 66px; vertical-align: top;
                         background: repeating-linear-gradient(to bottom, transparent 0 21px, rgba(0,0,0,.2) 21px 22px); }
    .fx-sheet td.other ul { margin-top: 2px; }
    .fx-sheet .foot { display: flex; justify-content: space-between; align-items: center; margin-top: 10px; font-size: 13px; }
    .fx-sheet .stamp { position: absolute; right: 22px; top: 34px; width: 74px; height: 74px; border: 4px double #c62828; border-radius: 50%;
                       color: #c62828; font: 700 22px "Yu Mincho", "MS Mincho", serif; letter-spacing: .1em; display: flex; align-items: center; justify-content: center;
                       transform: rotate(-14deg); opacity: .82; mix-blend-mode: multiply; }
    .fx-sheet .stamp small { position: absolute; bottom: 9px; font-size: 8px; letter-spacing: 0; font-family: "MS Gothic", monospace; }
    .fx-sheet .stamp.thunk { animation: fx-thunk .35s ease-out; }
    @keyframes fx-thunk { from { transform: rotate(-14deg) scale(1.8); opacity: 0; } to { transform: rotate(-14deg) scale(1); opacity: .82; } }

    /* 手元の運転通告書（別の窓） */
    #faxTray .body { width: 330px; background: #2a3330; border-radius: 0 0 8px 8px; padding: 6px; box-sizing: border-box; color: #e6ece8; font-size: 12px; }
    #faxTray .body { display: flex; flex-direction: column; }
    #faxTray .list { display: flex; flex-direction: column; gap: 3px; height: 230px; overflow: auto; }
    #faxTray.sized .list { height: auto; flex: 1; min-height: 0; }
    #faxTray .list .none { color: #a9b3af; padding: 2px 4px; }
    #faxTray button.item { display: flex; gap: 8px; align-items: center; text-align: left; font: inherit; background: #f2f1ec; color: #222; border: 1px solid #b7b3ab;
                           border-radius: 2px; padding: 3px 7px; cursor: pointer; box-shadow: 1px 1px 0 #8a867e; flex: none; }
    #faxTray button.item.cur { outline: 2px solid #e6c35c; }
    #faxTray button.item .no { font-family: Consolas, "MS Gothic", monospace; }
    #faxTray button.item .what { flex: 1; overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
    #faxTray button.item .cx { color: #fff; background: #c62828; border-radius: 2px; padding: 0 4px; font-size: 11px; }
    #faxTray button.item.cancelled .what { text-decoration: line-through; color: #777; }
    #faxTray button.item.unread::before { content: "●"; color: #d9442e; font-size: 9px; }
    #faxBtn.ringing { background: #b33a2e !important; animation: fxRing .5s steps(2, start) infinite; }
    #faxBtn .n { display: inline-block; min-width: 14px; margin-left: 4px; padding: 0 3px; border-radius: 7px; background: #d9442e; color: #fff; font-size: 11px; line-height: 14px; }
    @keyframes fxRing { 50% { background: #3a1a17; } }`;
  document.head.appendChild(style);

  // ---- 盤の上に置く窓（電話機と同じ。画面の位置で覚える） ----
  function makeWin(id, key, title, inner, def) {
    const box = document.createElement('div');
    box.id = id; box.className = 'fx-win';
    box.innerHTML = `<div class="grab"><span>${title}</span><button class="hide" title="閉じる">×</button></div>
      <div class="body">${inner}</div>${['n', 's', 'w', 'e', 'nw', 'ne', 'sw', 'se'].map(e => `<div class="rz" data-e="${e}"></div>`).join('')}`;
    document.body.appendChild(box);
    const body = box.querySelector('.body');
    const saved = store.get(key + 'Size', null);
    const w = { box, body, pos: store.get(key + 'Pos', null), size: null, onHide: null };
    // 大きさ（見える範囲）。決めていなければ中身なりの大きさ。拡大はせず、はみ出す分は切り取る
    w.setSize = (sz, save) => {
      w.size = sz;
      box.classList.toggle('sized', !!sz);
      body.style.width = sz ? sz.w + 'px' : '';
      body.style.height = sz ? sz.h + 'px' : '';
      if (save) store.set(key + 'Size', sz);
    };
    // 置く。dy は、置いた場所からずらす分（機械が消えたあと紙を同じ場所に残すため。覚えない）
    w.place = (dy = 0) => {
      const bw = box.offsetWidth || 340;
      const x = Math.min(Math.max(0, w.pos ? w.pos.x : def.x()), Math.max(0, innerWidth - bw));
      const y = Math.min(Math.max(0, (w.pos ? w.pos.y : def.y()) + dy), Math.max(0, innerHeight - 40));
      box.style.left = x + 'px'; box.style.top = y + 'px';
    };
    w.isOpen = () => box.classList.contains('open');
    w.show = open => { box.classList.toggle('open', open); if (open) w.place(); else if (w.onHide) w.onHide(); };
    box.querySelector('.grab .hide').onclick = () => w.show(false);
    if (saved && saved.w > 0 && saved.h > 0) w.setSize({ w: Math.min(saved.w, innerWidth), h: Math.min(saved.h, innerHeight) }, false);
    // 外枠を引っぱって、見える範囲を変える（左・上の辺は窓の位置も動かし、反対側の辺は動かさない）
    const grabH = () => box.querySelector('.grab').offsetHeight;
    box.querySelectorAll('.rz').forEach(h => h.addEventListener('pointerdown', e => {
      e.preventDefault(); e.stopPropagation();
      const dir = h.dataset.e, sx = e.clientX, sy = e.clientY;
      const w0 = body.offsetWidth, h0 = body.offsetHeight, x0 = box.offsetLeft, y0 = box.offsetTop;
      h.setPointerCapture(e.pointerId);
      const move = m => {
        let nw = w0, nh = h0, nx = x0, ny = y0;
        const dx = m.clientX - sx, dy = m.clientY - sy;
        if (dir.includes('e')) nw = Math.min(Math.max(140, w0 + dx), innerWidth - x0);
        if (dir.includes('w')) { nw = Math.min(Math.max(140, w0 - dx), x0 + w0); nx = x0 + w0 - nw; }
        if (dir.includes('s')) nh = Math.min(Math.max(50, h0 + dy), innerHeight - y0 - grabH());
        if (dir.includes('n')) { nh = Math.min(Math.max(50, h0 - dy), y0 + h0); ny = y0 + h0 - nh; }
        w.setSize({ w: Math.round(nw), h: Math.round(nh) }, false);
        w.pos = { x: nx, y: ny }; w.place();
      };
      const up = () => { h.removeEventListener('pointermove', move); h.removeEventListener('pointerup', up); w.setSize(w.size, true); store.set(key + 'Pos', w.pos); };
      h.addEventListener('pointermove', move); h.addEventListener('pointerup', up);
    }));
    const grab = box.querySelector('.grab');
    grab.addEventListener('pointerdown', e => {
      if (e.target.tagName === 'BUTTON') return;
      const sx = e.clientX, sy = e.clientY, ox = box.offsetLeft, oy = box.offsetTop;
      grab.setPointerCapture(e.pointerId);
      const move = m => { w.pos = { x: ox + m.clientX - sx, y: oy + m.clientY - sy }; w.place(); };
      const up = () => { grab.removeEventListener('pointermove', move); grab.removeEventListener('pointerup', up); store.set(key + 'Pos', w.pos); };
      grab.addEventListener('pointermove', move); grab.addEventListener('pointerup', up);
    });
    addEventListener('resize', () => { if (w.isOpen()) w.place(); });
    return w;
  }

  // 紙の窓（受信中は FAX の機械＋紙、ふだんは紙だけ）
  const fax = makeWin('faxBox', 'relayFax', `FAX（${ST}）`, `
      <div class="fx-machine">
        <div class="tray-in"></div>
        <div class="lcd"><div class="l1">待機中</div><div class="l2"></div></div>
        <div class="lamps"><span><i class="rx"></i>受信</span><span><i class="pw on"></i>電源</span></div>
        <div class="keys">${'<b></b>'.repeat(9)}</div>
        <div class="name">FACSIMILE</div>
        <div class="slot"></div>
      </div>
      <div class="fx-out"><div class="clip"></div></div>`,
    { x: () => 16, y: () => 48 });
  // 手元の運転通告書（別の窓。右上の「FAX」で出し入れ）
  const tray = makeWin('faxTray', 'relayFaxTray', '手元の運転通告書', `<div class="list"></div>`,
    { x: () => Math.max(0, innerWidth - 360), y: () => 90 });

  const clip = fax.box.querySelector('.fx-out .clip'), listEl = tray.box.querySelector('.list');
  const faxTitle = fax.box.querySelector('.grab span'), trayTitle = tray.box.querySelector('.grab span');
  const lcd1 = fax.box.querySelector('.lcd .l1'), lcd2 = fax.box.querySelector('.lcd .l2'), rxLamp = fax.box.querySelector('.lamps .rx');

  button.onclick = () => { tray.show(!tray.isOpen()); button.classList.toggle('open', tray.isOpen()); if (tray.isOpen()) { unread.clear(); renderTray(); } badge(); };
  tray.onHide = () => { button.classList.remove('open'); badge(); };
  fax.onHide = () => { current = null; renderTray(); };

  // ---- 音（受信の呼び出し音は Web Audio で作り、紙が出てくる音は録音を鳴らす。音量は盤と同じ） ----
  let actx = null;
  function audio() {
    if (!actx) try { actx = new (window.AudioContext || window.webkitAudioContext)(); } catch (e) { return null; }
    if (actx.state !== 'running') actx.resume().catch(() => {});
    return actx;
  }
  addEventListener('pointerdown', () => audio(), { once: true, capture: true });
  const volume = () => { const v = document.getElementById('vol'); return (v ? +v.value : store.get('relayVolume', 60)) / 100; };
  function tone(f, t0, len, g) {
    const c = audio(); if (!c || volume() <= 0) return;
    const o = c.createOscillator(), a = c.createGain();
    o.type = 'square'; o.frequency.value = f;
    a.gain.setValueAtTime(0, c.currentTime + t0);
    a.gain.linearRampToValueAtTime(g * volume(), c.currentTime + t0 + 0.01);
    a.gain.setValueAtTime(g * volume(), c.currentTime + t0 + len - 0.02);
    a.gain.linearRampToValueAtTime(0, c.currentTime + t0 + len);
    o.connect(a); a.connect(c.destination); o.start(c.currentTime + t0); o.stop(c.currentTime + t0 + len + 0.02);
  }
  function ringSound() { for (let i = 0; i < 2; i++) { tone(1300, i * 0.5, 0.18, 0.05); tone(1300, i * 0.5 + 0.22, 0.18, 0.05); } }
  // 紙が出てくる音（sounds/fax-receive.wav。5秒。0.3秒に送り出しの「カチ」、4.3秒に切り落としの「カチ」。その間が紙送り）。
  // 紙の動きはこの間に合わせる（OUT_AT から OUT_SEC 秒）
  const OUT_AT = 0.3, OUT_SEC = 4.0;
  let outBuf = null, outLoading = null;
  function loadOut() {
    const c = audio(); if (!c) return Promise.resolve(null);
    if (outBuf) return Promise.resolve(outBuf);
    return outLoading ||= fetch('relaypanel/sounds/fax-receive.wav').then(r => r.arrayBuffer())
      .then(b => new Promise((ok, ng) => c.decodeAudioData(b, ok, ng))).then(b => (outBuf = b)).catch(() => { outLoading = null; return null; });
  }
  addEventListener('pointerdown', () => loadOut(), { once: true });
  async function outSound() {
    const c = audio(), b = await loadOut();
    if (!c || !b || volume() <= 0) return;
    const s = c.createBufferSource(), a = c.createGain();
    s.buffer = b; a.gain.value = 1.6 * volume();   // 録音が小さめなので、盤のほかの音とそろうよう少し上げる
    s.connect(a); a.connect(c.destination); s.start();
  }

  // ---- 紙（運転通告書）の絵 ----
  function sheetHtml(f) {
    const [y, m, d] = String(f.day || '').split('-').map(Number);
    const field = name => (f.fields || []).find(x => x.field === name)?.lines || [];
    const ul = lines => lines.length ? `<ul class="w">${lines.map(l => `<li>${esc(l)}</li>`).join('')}</ul>` : '';
    const rows = [['着発線', ['着発線']], ['発車時刻', ['発車時刻']], ['停車・通過', ['停車', '通過']], ['抑　止', ['抑止']], ['運　休', ['運休']],
                  ['打切・折返', ['打切', '折返']], ['出発順序', ['出発順序']]]
      .map(([label, names]) => `<tr><td class="kind">${label}</td><td class="gist">${ul(names.flatMap(field))}</td></tr>`).join('');
    const hm = String(f.gameTime || '').slice(0, 5);
    const ymd = y ? `${y}.${String(m).padStart(2, '0')}.${String(d).padStart(2, '0')}` : '';
    return `<div class="fx-sheet" data-no="${esc(f.number)}">
      <div class="tx"><span>${esc(String(f.fax || '').split(' → ')[0])}</span><span>→ ${esc(f.stationName)}　P.1/1</span></div>
      <h2>運転通告書</h2>
      <div class="hl"><span class="blank w">${y || ''}</span>年 <span class="blank w">${m || ''}</span>月 <span class="blank w">${d || ''}</span>日</div>
      <div class="hg"><div><span class="blank w big">${esc(String(f.stationName || '').replace(/駅$/, ''))}</span> 駅 殿</div><div>発行者　<span class="w">${esc(f.issuer || '館浜司令')}</span></div></div>
      <table><tr><th>種別</th><th>通告要旨</th></tr>${rows}
        <tr><td colspan="2" class="other">その他${ul(field('その他'))}</td></tr></table>
      <div class="foot"><span style="font-size:11px">${ymd} ${esc(hm)} 発令</span><span>司令 第 <span class="blank w">${esc(f.number)}</span> 号</span></div>
      ${f.cancelled ? stampHtml(f) : ''}
    </div>`;
  }
  const stampHtml = (f, thunk) => `<div class="stamp${thunk ? ' thunk' : ''}" title="第${esc(f.cancelledBy)}号で取消">取消<small>${esc(f.cancelledBy || '')}</small></div>`;

  // ---- 手元 ----
  // 同じ番号が画面の2駅あてに出ることがあるので、駅と番号で見分ける
  const keyOf = f => f.station + '/' + f.number;
  const sheets = new Map();     // 駅/番号 → 通告書（届いたもの。読み直すまで消さない）
  const unread = new Set();     // 手元の窓を閉じている間に届いたもの（「FAX」のボタンに数を出す）
  let current = null, printing = false;
  const queue = [];
  const sorted = () => [...sheets.values()].sort((a, b) => (b.day + b.number).localeCompare(a.day + a.number));

  function what(f) {
    const all = (f.fields || []).flatMap(x => x.lines);
    return (f.train ? `${f.train}列車 ` : '') + (all[0] ? all[0].replace(new RegExp('^' + (f.train || '\\0') + '列車 '), '') : '') + (all.length > 1 ? ` ほか${all.length - 1}件` : '');
  }
  // 手元の一覧。窓の大きさは変えず、中だけ書き直す（読んでいた所が動かないよう、スクロールの位置も残す）
  function renderTray() {
    const list = sorted(), top = listEl.scrollTop;
    trayTitle.textContent = `手元の運転通告書（${list.length} 枚）`;
    listEl.innerHTML = list.length ? '' : '<div class="none">まだ届いていません</div>';
    for (const f of list) {
      const b = document.createElement('button');
      b.className = 'item ' + (keyOf(f) === current ? 'cur ' : '') + (f.cancelled ? 'cancelled ' : '') + (unread.has(keyOf(f)) ? 'unread' : '');
      b.innerHTML = `<span class="no">第${esc(f.number)}号</span><span>${esc(String(f.gameTime || '').slice(0, 5))}</span>${STATIONS.length > 1 ? `<span>${esc(f.stationName)}</span>` : ''}<span class="what">${esc(what(f))}</span>${f.cancelled ? '<span class="cx">取消</span>' : ''}`;
      b.onclick = () => { if (!printing) openSheet(f); };
      listEl.appendChild(b);
    }
    listEl.scrollTop = top;
  }
  // 手元の紙を、紙だけで出す
  function openSheet(f) {
    current = keyOf(f); unread.delete(current);
    fax.box.classList.remove('receiving');
    clip.classList.remove('printing');
    clip.style.height = 'auto';
    clip.innerHTML = sheetHtml(f);
    faxTitle.textContent = `運転通告書 第${f.number}号`;
    fax.show(true);
    renderTray(); badge();
  }
  function badge() {
    const n = tray.isOpen() ? 0 : unread.size;
    button.innerHTML = 'FAX' + (n ? `<span class="n">${n}</span>` : '');
    button.classList.toggle('ringing', printing);
  }
  function lcd(a, b, blink) { lcd1.innerHTML = blink ? `<span class="blink">${esc(a)}</span>` : esc(a); lcd2.textContent = b || ''; }

  // 1枚を出す（FAX が出てきて、呼び出し → 紙が口から生えてくる → 機械が消えて紙だけ残る）
  async function print(f) {
    printing = true;
    current = keyOf(f);
    fax.box.classList.add('receiving');
    faxTitle.textContent = `FAX（${ST}） 受信中`;
    clip.classList.remove('printing');
    clip.style.height = '0px';
    clip.innerHTML = '';
    fax.show(true);
    renderTray(); badge();
    rxLamp.classList.add('on');
    lcd('受信中', `${String(f.gameTime || '').slice(0, 5)} ${f.issuer || '館浜司令'}`, true);
    ringSound();
    await new Promise(r => setTimeout(r, 1300));
    // 紙は口の奥から押し出されて生えてくる: 見える丈（clip の高さ）が伸びるのに合わせて、紙そのものも上から下へ送られる
    // （紙の下の端が先に出て、最後に頭の送り状の行が口から抜ける）。紙送りの音に合わせて、少しずつ送る
    await loadOut();
    clip.innerHTML = sheetHtml(sheets.get(keyOf(f)) || f);
    const sheet = clip.firstElementChild, h = sheet.offsetHeight;
    sheet.style.transform = `translateY(${-h}px)`;
    void clip.offsetHeight;
    const tr = `${OUT_SEC}s steps(64, end) ${OUT_AT}s`;
    clip.style.transition = `height ${tr}`;
    sheet.style.transition = `transform ${tr}`;
    clip.classList.add('printing');
    outSound();
    clip.style.height = h + 'px';
    sheet.style.transform = 'translateY(0)';
    await new Promise(r => setTimeout(r, (OUT_AT + OUT_SEC) * 1000 + 150));
    clip.classList.remove('printing');
    clip.style.transition = ''; sheet.style.transition = ''; sheet.style.transform = '';
    clip.style.height = 'auto';
    rxLamp.classList.remove('on');
    lcd('受信しました', `第${f.number}号 P.1/1`);
    await new Promise(r => setTimeout(r, 600));
    // 機械を消して紙だけにする。紙は画面の同じ場所に残す（窓をその分ずらす）
    const before = clip.getBoundingClientRect().top;
    fax.box.classList.remove('receiving');
    faxTitle.textContent = `運転通告書 第${f.number}号`;
    const after = clip.getBoundingClientRect().top;
    fax.box.style.top = (fax.box.offsetTop + before - after) + 'px';
    printing = false;
    renderTray(); badge();
    if (queue.length) print(queue.shift());
  }

  // 一覧を受け取る。初めの一覧は手元に入れるだけ。あとから増えた番号は印字する。取消の印が付いたものは手元の紙に印を押す
  const read = new Set();       // 初めの一覧を受け取った駅
  function receive(st, data) {
    const first = !read.has(st);
    for (const item of data.faxes || []) {
      const f = { ...item, station: st }, key = keyOf(f);
      const old = sheets.get(key);
      sheets.set(key, f);
      if (first) continue;
      if (!old) { if (!tray.isOpen()) unread.add(key); queue.push(f); }
      else if (f.cancelled && !old.cancelled && current === key && fax.isOpen()) {
        const sheet = clip.querySelector('.fx-sheet');
        if (sheet && !sheet.querySelector('.stamp')) sheet.insertAdjacentHTML('beforeend', stampHtml(f, true));
      }
    }
    if (first) {
      read.add(st);
      const last = sorted()[0];
      lcd('待機中', last ? `最終 第${last.number}号` : '');
    }
    renderTray(); badge();
    if (!printing && queue.length) print(queue.shift());
  }

  renderTray(); badge();
  for (const st of STATIONS) {
    const es = new EventSource(`/api/relay/${encodeURIComponent(st)}/fax/events`);
    es.onmessage = ev => { try { receive(st, JSON.parse(ev.data)); } catch (e) {} };
  }
})();
