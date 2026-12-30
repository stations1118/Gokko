// 手動進路構成の配線図（在線位置の画面 tid.html?manual=1&embed=1。司令用管理画面に埋め込む）。
// ・人間卒業モード（ctc.js）と同じ置き方（routebtn.js で共通）で、区間「館浜〜三郷」の駅を小さく描き、信号機ごとにボタンを1つ重ねる
// ・ボタンは信号機（てこと向き。31L など）ごとに1つ。行き先が2つ以上あれば、押すと行き先の小窓が出て、そこで進路（31LA など）を選ぶ
//   小窓では、選んだ列車のゲームに入っている進路と、列車の番線に行く進路に印を付ける
// ・この画面はサーバーに何も送らない。押した列車の札・進路を親の画面（司令用管理画面）へ知らせ、開通・取消は親が送る（合言葉・「通告は完了したか？」の確認は親）
// ・親からは、選んでいる列車・その列車のゲームに入っている進路・番線・取消を押したか・駅の連動装置の名前・進路の行き先を受け取る
// ・ボタンの色は紫（人間卒業モードの赤・白と見分ける）。選んだ列車のゲームに入っている進路がある信号機は紫で塗る
// ・駅扱い（信号制御盤の解放の鍵が R）・人間卒業モードで扱っている駅は、押せない見た目にする（サーバーも開通を断る）
// ・総括制御のまとめた進路は出さない（手動進路は1つずつ送る）
(() => {
  if (new URLSearchParams(location.search).get("manual") !== "1") return;
  const SECTION = "TH76-TH57";
  // 人間卒業モードより小さく描く（司令用管理画面の欄に収めるため）: ボタンの大きさと、配線の目の大きさ（ctc-layout.json の unit・unitY に掛ける）
  const SIZE = { COLW: 28, COMBOW: 48, ROWH: 18, GAP: 2, TIP: 4 }, SCALE = { x: 0.58, y: 0.48 };
  const { COLW, ROWH, TIP } = SIZE;
  let stations = [];
  let conf = null, section = null, place = null;
  const data = {};     // 駅 → 盤の駅データ（進路・てこ）
  const sigData = {};  // 駅 → 信号機ごとに1つにまとめた駅データ（ボタンの置き場を決める用。進路の名前を信号機の名前 31L にしたもの）
  const members = {};  // 駅 → 信号機の名前 → その信号機の進路の名前（データの順）
  const state = {};    // 駅 → 盤の状態（駅扱い・人間卒業モード）
  let view = { train: "", routes: [], tracks: {}, armed: false, interlocks: {}, trackOpts: {}, trackCircuits: {} };   // 親から受け取る（trackOpts: 駅 → 選べる番線、trackCircuits: 駅 → 番線 → 軌道回路）
  let info = {};       // 駅 → 進路の名前 → 「1番線→藤江方」（親から、配線図を読んだときに1回）
  let overlay = null, placed = [], lastKey = null;
  let occ = new Map();   // 在線のある回路 → 列番（在線位置の画面が描くたびに入れ直す）
  const esc = (s) => Gokko.esc(s);

  const css = document.createElement("style");
  css.textContent = `
    #mrOverlay { position: absolute; left: 0; top: 0; pointer-events: none; }
    .mrb { position: absolute; width: ${COLW}px; height: ${ROWH}px; pointer-events: auto; cursor: pointer; isolation: isolate;
           display: flex; align-items: center; justify-content: center; padding: 0; border: none; border-radius: 0;
           font: 700 10px/1 "Yu Gothic UI", "Hiragino Sans", system-ui, sans-serif; white-space: nowrap;
           background: var(--edge); color: var(--ink); clip-path: var(--outer); transition: transform .06s;
           --edge: #7c3aed; --fill: #f6f0ff; --ink: #5b21b6; }
    .mrb::before { content: ""; position: absolute; inset: 0; z-index: -1; background: var(--fill); clip-path: var(--inner); }
    .mrb.dr { --outer: polygon(0 0, calc(100% - ${TIP}px) 0, 100% 50%, calc(100% - ${TIP}px) 100%, 0 100%);
              --inner: polygon(1.5px 1.5px, calc(100% - ${TIP + 1.2}px) 1.5px, calc(100% - 2px) 50%, calc(100% - ${TIP + 1.2}px) calc(100% - 1.5px), 1.5px calc(100% - 1.5px)); padding: 0 ${TIP}px 0 1px; }
    .mrb.dl { --outer: polygon(${TIP}px 0, 100% 0, 100% 100%, ${TIP}px 100%, 0 50%);
              --inner: polygon(${TIP + 1.2}px 1.5px, calc(100% - 1.5px) 1.5px, calc(100% - 1.5px) calc(100% - 1.5px), ${TIP + 1.2}px calc(100% - 1.5px), 2px 50%); padding: 0 1px 0 ${TIP}px; }
    .mrb:active { transform: translateY(1px); }
    .mrb.shunt { --edge: #a78bfa; --fill: #ffffff; --ink: #6d28d9; }
    .mrb.mine { --edge: #5b21b6; --fill: #7c3aed; --ink: #fff; }
    .mrb.idle { opacity: .5; }
    .mrb.lock { --edge: #c3c8d0 !important; --fill: #f1f3f6 !important; --ink: #9aa1ab !important; cursor: not-allowed; opacity: 1; }
    #mrOverlay.armed .mrb.mine { --edge: #e07000; --fill: #e07000; animation: mrBlink .8s steps(2, start) infinite; }
    #mrOverlay.armed .mrb:not(.mine) { opacity: .3; }
    @keyframes mrBlink { to { opacity: .55; } }
    .chipg.mrSel rect { stroke: #7c3aed; stroke-width: 3.5; }
    .mrb.multi::after { content: ""; position: absolute; right: 7px; bottom: 2px; border: 2.5px solid transparent; border-top-color: currentColor; }
    .mrb.dl.multi::after { right: 3px; }
    /* 行き先の小窓 */
    #mrPop { position: absolute; z-index: 5; pointer-events: auto; background: #fff; color: #1d2330; border: 1px solid #c4b5fd; border-radius: 8px;
             box-shadow: 0 6px 20px rgba(30, 20, 60, .22); padding: 6px; min-width: 240px; font: 12px/1.4 "Yu Gothic UI", "Hiragino Sans", system-ui, sans-serif; }
    #mrPop .hd { display: flex; align-items: center; gap: 6px; white-space: nowrap; font-weight: 700; color: #5b21b6; padding: 0 2px 4px; }
    #mrPop .hd.armed { color: #b85c00; }
    #mrPop .hd button { margin-left: auto; border: none; background: none; cursor: pointer; color: #6b7280; font-size: 14px; padding: 0 4px; }
    #mrPop .it { display: flex; align-items: center; gap: 8px; width: 100%; text-align: left; border: 1px solid #e9e3fb; background: #faf7ff; border-radius: 6px;
                 padding: 4px 8px; margin-top: 3px; cursor: pointer; font: inherit; color: inherit; }
    #mrPop .it:hover { background: #efe7ff; border-color: #c4b5fd; }
    #mrPop .it b { min-width: 3.4em; color: #5b21b6; }
    #mrPop .it .to { color: #4b5563; }
    #mrPop .it .tag { margin-left: auto; font-size: 11px; border-radius: 999px; padding: 0 7px; white-space: nowrap; }
    #mrPop .it .tag.game { background: #7c3aed; color: #fff; }
    #mrPop .it .tag.plan { background: #e8f0ff; color: #1f4fb0; }
    #mrPop .it.game { border-color: #7c3aed; }
    #mrPop .it.plan:not(.game) { border-color: #9db7f5; }
    #mrPop.armed .it:not(.game) { opacity: .45; }
    #mrPop.armed .it.game { border-color: #e07000; background: #fff4e6; }
    /* 着発線変更: 選んだ列車がこれから通る駅の番線に置くボタン（緑）。いまの番線は塗る */
    .mrt { position: absolute; box-sizing: border-box; height: 15px; width: 30px; padding: 0; pointer-events: auto; cursor: pointer; border-radius: 8px;
           border: 1.5px solid #0f766e; background: #fff; color: #0f766e; font: 700 10px/12px "Yu Gothic UI", "Hiragino Sans", system-ui, sans-serif;
           white-space: nowrap; box-shadow: 0 1px 3px rgba(0, 0, 0, .18); }
    .mrt:hover { background: #e6f6f3; }
    .mrt.cur { background: #0f766e; color: #fff; cursor: default; }
    /* 抑止中の列車のいまの番線: 押すと抑止解除+開通 */
    .mrt.cur.held { background: #c2410c; border-color: #c2410c; cursor: pointer; }
    /* 手動介入（全員に送る。標準）は青。手動強制（この列車だけ）は紫のまま */
    .mrAll .mrb { --edge: #2563eb; --fill: #eef4ff; --ink: #1d4ed8; }
    .mrAll .mrb.shunt { --edge: #93b4f5; --fill: #ffffff; --ink: #1d4ed8; }
    .mrAll .mrb.mine { --edge: #1e40af; --fill: #2563eb; --ink: #fff; }
    .mrAll .chipg.mrSel rect { stroke: #2563eb; }
    .mrAll #mrPop { border-color: #bcd0f7; }
    .mrAll #mrPop .hd { color: #1d4ed8; }
    .mrAll #mrPop .it { border-color: #dde7fb; background: #f6f9ff; }
    .mrAll #mrPop .it:hover { background: #e8f0ff; border-color: #bcd0f7; }
    .mrAll #mrPop .it b { color: #1d4ed8; }
    .mrAll #mrPop .it .tag.game { background: #2563eb; }
    .mrAll #mrPop .it.game { border-color: #2563eb; }
    .mrAll #mrPop .hd.armed { color: #b85c00; }
    .mrAll #mrPop.armed .it.game { border-color: #e07000; background: #fff4e6; }
  `;
  document.head.appendChild(css);

  const send = (msg) => { if (window.parent !== window) window.parent.postMessage(msg, location.origin); };

  // ---- 親（司令用管理画面）から ----
  addEventListener("message", (ev) => {
    if (ev.origin !== location.origin || !ev.data) return;
    if (ev.data.gokkoManualGo) go(ev.data.gokkoManualGo);
    if (ev.data.gokkoManualFocus) focusTrain(ev.data.gokkoManualFocus);
    if (ev.data.gokkoManualInfo) { info = ev.data.gokkoManualInfo; popRefresh(); }
    if (!ev.data.gokkoManual) return;
    const before = view.train;
    view = { ...view, ...ev.data.gokkoManual };
    if (before !== view.train) closePop();
    paint();
    popRefresh();
  });

  // 駅の所まで横に送る（図が横に長いので、親の駅の並びのボタンから）
  let geo = null;   // { X, layout }（最後に描いたとき）
  function go(st) {
    if (!geo) return;
    const stn = geo.layout.stations.find((x) => x.id === st), sc = document.getElementById("scroll");
    if (stn && sc) sc.scrollTo({ left: Math.max(0, geo.X(stn.x0) - 40), behavior: "smooth" });
  }
  // 選んだ列車の札を見える所へ（横に送る）
  function focusTrain(train) {
    const g = [...document.querySelectorAll(".chipg")].find((x) => x.dataset.train === train), sc = document.getElementById("scroll");
    if (!g || !sc) return;
    const r = g.getBoundingClientRect();
    if (r.left < 0 || r.right > sc.clientWidth) sc.scrollTo({ left: sc.scrollLeft + r.left + r.width / 2 - sc.clientWidth / 2, behavior: "smooth" });
  }

  // 列番の札を押したら、その列車を選ぶ（在線位置の画面の時刻表は出さない）
  addEventListener("click", (ev) => {
    const g = ev.target.closest && ev.target.closest("[data-train]");
    if (!g) return;
    ev.stopPropagation();
    send({ gokkoManualPick: g.dataset.train });
  }, true);

  // ---- 盤の状態（駅扱い・人間卒業モード）を受け取る ----
  function listen(stations) {
    const es = new EventSource(`/api/relay/events?st=${stations.map(encodeURIComponent).join(",")}`);
    es.onmessage = (ev) => {
      try { const m = JSON.parse(ev.data); state[m.st] = m.d.state; } catch (e) { return; }
      paint();
    };
  }
  const nameOf = (st) => (data[st] && data[st].name) || st;
  // 押せない駅の訳（サーバーの CentralControl.PanelControlReason と同じ）。押せるなら null
  function lockOf(st) {
    const s = state[st];
    if (!s) return null;
    if (s.adminLocal && s.key && s.key.inserted && s.key.pos === "R") return "駅扱いで、信号制御盤で扱っています";
    const g = s.graduate || {};
    if (g.on && g.allowed) return "人間卒業モードで扱っています";
    return null;
  }

  // 信号機の名前（てこと向き。31LA → 31L）。b.id はボタンの信号機の名前
  const sigOf = (r) => `${r.lever}${r.side}`;
  function routeOf(st, name) { return data[st] && data[st].routes.find((r) => r.name === name); }
  const firstOf = (st, sig) => routeOf(st, ((members[st] || {})[sig] || [])[0]);
  function kindOf(st, sig) {
    const r = firstOf(st, sig), l = r && data[st].signalLevers.find((x) => x.n === r.lever);
    return l && l.kind === "shunt" ? "shunt" : "main";
  }
  const dirOf = (st, sig) => { const r = firstOf(st, sig); return r && r.side === "L" ? "dl" : "dr"; };
  const inGame = (st, id) => view.routes.some((g) => g.route === id && g.interlock === view.interlocks[st]);
  // 自動進路構成が取っている進路（手動介入で［取消］を押している間は、これも取り消せる進路として出す）
  const autoOf = (st, id) => (view.autoRoutes || []).find((g) => g.route === id && g.interlock === view.interlocks[st]);
  const taken = (st, id) => inGame(st, id) || !!(view.armed && autoOf(st, id));
  // 列車の番線に行く進路（行き先 dest が、その駅で列車が使う番線）
  const toPlan = (st, id) => { const r = routeOf(st, id), t = view.tracks[st]; return !!(r && t != null && String(r.dest) === String(t)); };
  const routesOf = (st, sig) => (members[st] || {})[sig] || [];

  // 駅の到着・出発の順序の表は出さない（図が縦に長くなるため。順序は「出発順序・単線区間の走行順」の欄で見る）
  async function prepare(raw) {
    await ready;
    const r = GokkoRouteButtons.prepare(raw, conf, stations);
    return { ...r, boxPad: 0, sequence: r.sequence.map((e) => e.yard ? roomy(widen({ ...e, orders: [] })) : e) };
  }
  // 番線の線の上に、列番の札と番線のボタンを並べて置ける空きを作る（高見沢の 12R と 14L の間など）。
  // 駅だけの座標でボタンの置き場を見積もり、同じ段のボタンの間のいちばん広い空きが ROOM px に足りない駅は、
  // その空きの中ほどで駅を横に広げる（中ほどより右の点を右へずらす。端のボタンは信号機に付いたまま離れる）
  const ROOM = 108;   // 列番の札（長いもので 52px）＋番線のボタン（30px）＋すき間
  function roomy(e) {
    const spots = place.rowSpots(e.yard, { circuits: e.circuits }, { x0: 0, x1: e.width });
    const w = COLW / conf.unit, need = ROOM / conf.unit, step = 4 / conf.unit, pad = 2 / conf.unit, levels = new Map();
    // 重なったボタンを信号機から離れる向きへずらす（routebtn.js の buttons と同じ）。ずらしたあとの位置で空きを測る
    const put = [];
    for (const s of spots) {
      let x = s.at[0];
      for (let i = 0; i < 200 && put.some((p) => p.y === s.at[1] && x < p.x + w + pad && x + w + pad > p.x); i++) x += s.away * step;
      put.push({ x, y: s.at[1] });
      const k = Math.round(s.at[1] * 20);
      if (!levels.has(k)) levels.set(k, []);
      levels.get(k).push(x);
    }
    let cut = null, extra = 0;
    for (const xs of levels.values()) {
      if (xs.length < 2) continue;
      xs.sort((a, b) => a - b);
      let gap = null;
      for (let i = 0; i + 1 < xs.length; i++) {
        const g = xs[i + 1] - (xs[i] + w);
        if (!gap || g > gap.g) gap = { g, mid: (xs[i] + w + xs[i + 1]) / 2 };
      }
      if (gap && need - gap.g > extra) { extra = need - gap.g; cut = gap.mid; }
    }
    if (cut == null) return e;
    const sx = (p) => [p[0] > cut ? p[0] + extra : p[0], ...p.slice(1)];
    return {
      ...e, width: e.width + extra, nameAt: [e.nameAt[0] + extra / 2, ...e.nameAt.slice(1)],
      circuits: Object.fromEntries(Object.entries(e.circuits).map(([n, lines]) => [n, lines.map((l) => l.map(sx))])),
      platforms: (e.platforms || []).map((f) => f[0] >= cut ? [f[0] + extra, f[1], f[2]] : f[0] + f[2] > cut ? [f[0], f[1], f[2] + extra] : f),
      labels: (e.labels || []).map(sx)
    };
  }
  // 狭い駅（単線区間の行き違いの駅など）は横に伸ばす。番線の両端に出発・場内のボタンを2つずつ並べられるように（MIN_W は配線の目）
  const MIN_W = 36;
  function widen(e) {
    if (!(e.width < MIN_W)) return e;
    const k = MIN_W / e.width, sx = (p) => [p[0] * k, ...p.slice(1)];
    return {
      ...e, width: MIN_W, nameAt: sx(e.nameAt),
      circuits: Object.fromEntries(Object.entries(e.circuits).map(([n, lines]) => [n, lines.map((l) => l.map(sx))])),
      platforms: (e.platforms || []).map((f) => [f[0] * k, f[1], f[2] * k]),
      labels: (e.labels || []).map(sx)
    };
  }
  const labelAt = (...a) => place.labelAt(...a);

  function draw({ X, Y, layout, map }) {
    const scroll = map.parentElement;
    geo = { X, Y, layout };
    if (!overlay) {
      scroll.style.position = "relative";
      overlay = document.createElement("div");
      overlay.id = "mrOverlay";
      scroll.appendChild(overlay);
      overlay.addEventListener("click", onClick);
    }
    overlay.style.left = map.offsetLeft + "px";
    overlay.style.top = map.offsetTop + "px";
    const key = `${X(0)},${Y(0)},${X(10)},${Y(10)}`;
    if (key !== lastKey) {
      lastKey = key;
      closePop();
      placed = place.buttons(X, Y, layout);
      overlay.innerHTML = placed.map((b, i) => `<button class="mrb" data-i="${i}" style="left:${b.left}px;top:${b.top}px">${esc(b.id)}</button>`).join("");
    }
    paint();
  }

  function paint() {
    // 選んだ列車の札を紫の枠で囲む（札は毎回描き直されるので、そのたびに付け直す）
    document.documentElement.classList.toggle("mrAll", !!view.all);
    document.querySelectorAll(".chipg").forEach((g) => g.classList.toggle("mrSel", !!view.train && g.dataset.train === view.train));
    if (!overlay) return;
    overlay.classList.toggle("armed", !!view.armed);
    overlay.querySelectorAll(".mrb").forEach((el) => {
      const b = placed[+el.dataset.i], rs = routesOf(b.st, b.id);
      const lock = lockOf(b.st), mine = !lock && rs.some((id) => taken(b.st, id));
      // 手動介入は列車を選ばなくても押せる（薄くしない）
      const cls = `mrb ${kindOf(b.st, b.id)} ${dirOf(b.st, b.id)}${rs.length > 1 ? " multi" : ""}${lock ? " lock" : mine ? " mine" : !view.train && !view.all ? " idle" : ""}`;
      const tip = lock ? lockText(b.st, lock)
        : `${nameOf(b.st)} ${b.id}\n` + rs.map((id) => `${id}${(info[b.st] || {})[id] ? ` ${info[b.st][id]}` : ""}${inGame(b.st, id) ? (view.all ? "（全員に送っています）" : `（${view.train} のゲームに入っています）`) : view.all && autoOf(b.st, id) ? `（${autoOf(b.st, id).train} の自動の進路）` : ""}`).join("\n");
      if (el.className !== cls) el.className = cls;
      if (el.title !== tip) el.title = tip;
    });
    paintTracks();
  }

  // ---- 着発線変更: 選んだ列車がこれから通る駅の番線に、番線のボタンを置く ----
  // 置き場は番線の軌道回路の線のうち、いちばん長い水平な線の中ほど。進路のボタンに重なれば、線に沿って左右へずらす
  function trackSpot(circuit) {
    const lines = (geo && geo.layout.circuits[circuit]) || [];
    let best = null;
    for (const l of lines) for (let i = 0; i + 1 < l.length; i++) {
      const [a, b] = [l[i], l[i + 1]];
      if (Math.abs(a[1] - b[1]) > 0.01) continue;
      const len = Math.abs(b[0] - a[0]);
      if (!best || len > best.len) best = { len, x0: Math.min(a[0], b[0]), x1: Math.max(a[0], b[0]), y: a[1] };
    }
    return best;
  }
  function paintTracks() {
    if (!overlay || !geo) return;
    let box = overlay.querySelector("#mrTracks");
    if (!box) { box = document.createElement("div"); box.id = "mrTracks"; overlay.appendChild(box); }
    const items = [], W = 30, H = 15;
    // 列番の札（在線位置の画面が先に置いた）の場所。札にもかからない所に置く
    const ob = overlay.getBoundingClientRect();
    const labels = [...document.querySelectorAll(".chipg")].map((g) => g.getBoundingClientRect())
      .map((r) => ({ left: r.left - ob.left - 2, top: r.top - ob.top - 2, w: r.width + 4, h: r.height + 4 }));
    const hit = (l, t) => placed.some((b) => l < b.left + COLW && l + W > b.left && t < b.top + ROWH && t + H > b.top)
      || labels.some((b) => l < b.left + b.w && l + W > b.left && t < b.top + b.h && t + H > b.top)
      || items.some((x) => l < x.left + W && l + W > x.left && t < x.top + H && t + H > x.top);
    for (const [st, o] of Object.entries(view.train ? view.trackOpts || {} : {})) {
      if (lockOf(st) || !o.options) continue;
      // 番線（数）と、本線を通り抜けられる駅なら「通過」（0。本線通過。o.through はその進路の回路）
      const choices = [...o.options, ...(o.through ? [0] : [])];
      if (choices.length < 2) continue;
      for (const n of choices) {
        const pass = n === 0;
        const cs = pass ? o.through : [((view.trackCircuits || {})[st] || {})[n]].filter(Boolean);
        // 置き場は、回路のいちばん長い水平な線（通過は、本線の進路の回路のうち、いちばん長いもの）
        const s = cs.map(trackSpot).filter(Boolean).reduce((a, b) => (!a || b.len > a.len ? b : a), null);
        if (!s) continue;
        // ほかの列車がいる番線には入れない（進路が取れない）ので出さない。選んだ列車が使う番線（いまの番線）は、ほかの列車がいても出す
        // （取消+抑止で止めた列車の番線を、押して抑止解除+開通できるように。2026-12-07 ユーザーの頼み）
        const cur = pass ? o.track == null : String(o.track) === String(n);
        if (!cur && cs.some((c) => occ.has(c) && occ.get(c) !== view.train)) continue;
        const x0 = geo.X(s.x0), x1 = geo.X(s.x1), mid = (x0 + x1) / 2 - W / 2, y = geo.Y(s.y) - H / 2;
        // 線の上の中ほどから左右へ 4px ずつ探す（線の外へは出さない）。線の上に空きがなければ、線のすぐ上・すぐ下で同じように探す
        let spot = null;
        const cy = y + H / 2;   // 線の高さ。すぐ上・すぐ下は、線に乗った進路のボタン（高さ ROWH）にかからない所
        for (const top of [y, cy - ROWH / 2 - H - 1, cy + ROWH / 2 + 1]) {
          for (let i = 0; i < 120 && !spot; i++) {
            const left = mid + (i % 2 ? 1 : -1) * Math.ceil(i / 2) * 4;
            if (left < x0 - W / 2 || left > x1 - W / 2) continue;
            if (!hit(left, top)) spot = { left, top };
          }
          if (spot) break;
        }
        items.push({ st, n, ...(spot || { left: mid, top: y }), cur, held: cur && !!o.held });
      }
    }
    const label = (x) => x.n === 0 ? "本線通過" : `${x.n}番線`;
    const html = items.map((x) => `<button class="mrt${x.cur ? " cur" : ""}${x.held ? " held" : ""}" data-st="${esc(x.st)}" data-track="${esc(x.n)}" style="left:${x.left}px;top:${x.top}px"`
      + ` title="${esc(nameOf(x.st))} ${label(x)}${x.held ? `（${esc(view.train)} はこれで抑止中）：押すと抑止を外す（場内だけ開通か、場内・出発とも開通かを選ぶ）` : x.cur ? `（${esc(view.train)} はこれ）` : `：押すと ${esc(view.train)} をこれに変えます`}">${x.n === 0 ? "通過" : `${esc(x.n)}番`}</button>`).join("");
    if (box.dataset.html !== html) { box.innerHTML = html; box.dataset.html = html; }
  }

  // 親へ、押した進路を知らせる
  function pick(st, id) {
    const lock = lockOf(st);
    send({ gokkoManualRoute: { st, route: id, lock: lock ? lockText(st, lock) : null, inGame: taken(st, id) } });
  }
  const lockText = (st, lock) => `${nameOf(st)}は${lock}。${view.all ? "進路は取れません" : "手動進路は送れません"}`;

  // ---- 行き先の小窓（信号機の進路が2つ以上のとき） ----
  let pop = null;   // { el, b, btn }
  function closePop() { if (pop) { pop.el.remove(); pop = null; } }
  function openPop(b, btn) {
    closePop();
    const el = document.createElement("div");
    el.id = "mrPop";
    overlay.appendChild(el);
    pop = { el, b, btn };
    el.addEventListener("click", (ev) => {
      ev.stopPropagation();
      if (ev.target.closest("[data-close]")) { closePop(); return; }
      const it = ev.target.closest("[data-route]");
      if (!it) return;
      closePop();
      pick(b.st, it.dataset.route);
    });
    popRefresh();
    // ボタンの下に出す（下に入らなければ上に）。右へはみ出すときは左へ寄せる
    const sc = document.getElementById("scroll"), w = el.offsetWidth;
    const left = Math.max(sc.scrollLeft + 4, Math.min(b.left, sc.scrollLeft + sc.clientWidth - w - 8));
    el.style.left = left + "px";
    const h = el.offsetHeight, mapH = document.getElementById("map").offsetHeight;
    el.style.top = (b.top + SIZE.ROWH + 4 + h > mapH ? Math.max(0, b.top - h - 4) : b.top + SIZE.ROWH + 4) + "px";
  }
  function popRefresh() {
    if (!pop) return;
    const { b, el } = pop;
    const rs = routesOf(b.st, b.id);
    el.classList.toggle("armed", !!view.armed);
    const html = `<div class="hd ${view.armed ? "armed" : ""}">${esc(nameOf(b.st))} ${esc(b.id)}　${view.armed ? "取り消す進路を選ぶ" : view.all ? "全員に開通させる進路を選ぶ" : view.train ? `${esc(view.train)} に開通させる進路を選ぶ` : "行き先"}<button data-close title="閉じる">×</button></div>`
      + rs.map((id) => {
        const g = taken(b.st, id), p = toPlan(b.st, id);
        return `<button class="it${g ? " game" : ""}${p ? " plan" : ""}" data-route="${esc(id)}"><b>${esc(id)}</b><span class="to">${esc((info[b.st] || {})[id] || "")}</span>`
          + (g ? `<span class="tag game">${view.armed ? (!inGame(b.st, id) && autoOf(b.st, id) ? `取消（${esc(autoOf(b.st, id).train)}）` : "取消") : view.all ? "取ってある" : "ゲームにある"}</span>` : p ? `<span class="tag plan">${esc(view.tracks[b.st])}番線へ</span>` : "") + `</button>`;
      }).join("");
    if (el.dataset.html !== html) { el.innerHTML = html; el.dataset.html = html; }
  }
  addEventListener("keydown", (ev) => { if (ev.key === "Escape") closePop(); });
  addEventListener("click", (ev) => { if (pop && !ev.target.closest("#mrPop") && !ev.target.closest(".mrb")) closePop(); });

  function onClick(ev) {
    const t = ev.target.closest(".mrt");
    if (t) {
      closePop();
      if (!t.classList.contains("cur") || t.classList.contains("held")) send({ gokkoManualTrack: { st: t.dataset.st, track: Number(t.dataset.track) } });
      return;
    }
    const el = ev.target.closest(".mrb");
    if (!el) return;
    const b = placed[+el.dataset.i], rs = routesOf(b.st, b.id);
    if (lockOf(b.st) || rs.length === 1) { closePop(); pick(b.st, rs[0]); return; }
    if (pop && pop.b === b) { closePop(); return; }
    openPop(b, el);
  }

  // 信号機ごとに1つにまとめる: 進路をてこと向き（31L）で束ね、束の最初の進路の線（回路・接近区間）でボタンの置き場を決める
  function groupSignals(st) {
    const d = data[st], m = {}, routes = [];
    for (const r of d.routes) {
      if (r.callOn) continue;   // 誘導の進路は、信号制御盤と人間卒業モードの画面だけで扱う
      const s = sigOf(r);
      if (!m[s]) { m[s] = []; routes.push({ ...r, name: s, through: {} }); }
      if (!m[s].includes(r.name)) m[s].push(r.name);
    }
    members[st] = m;
    sigData[st] = { ...d, routes };
  }

  const ready = (async () => {
    const raw = await (await fetch("ctc-layout.json", { cache: "no-store" })).json();
    conf = { ...raw, unit: raw.unit * SCALE.x, unitY: raw.unitY * SCALE.y };
    section = conf.sections[SECTION];
    stations = section.stations;
    await Promise.all(stations.map(async (st) => { data[st] = await (await fetch(`/api/relay/${encodeURIComponent(st)}/station`, { cache: "no-store" })).json(); groupSignals(st); }));
    place = GokkoRouteButtons.create({ conf, data: sigData, stations, kindOf, size: SIZE, row: true });
    listen(stations);
    send({ gokkoManualReady: true });
  })();
  ready.catch((e) => { const er = document.getElementById("error"); if (er) er.textContent = e.message; });

  // fake: 在線位置の画面が、描くたびに状態を渡してくる（そのまま返す）。在線の回路を覚えて、在線のある番線には番線のボタンを出さない
  window.GokkoCtc = { on: true, prepare, draw, fake: (s) => { occ = new Map(((s.tid && s.tid.trains) || []).flatMap((t) => (t.circuits || []).map((c) => [c, t.train]))); return s; }, labelAt };
})();
