// 司令用管理画面の欄の切り替えと画面分割。
// 欄（main 直下の section。data-title・data-group を持つ）を、型（1面・左右・上下・左1右2・4面）の枠に割り付けて出す。
// 割り付けていない欄は隠すだけ（display:none）。欄の要素は動かさない（iframe を動かすと読み込み直しになるため）ので、
// 1秒ごとの読み込み・知らせ・チャイムは、出していない欄の分も今までどおり動き続ける。
// 枠の右上の帯: 固定（📌。固定した枠の欄は、メニューや知らせで入れ替わらない）と、拡大・縮小（50〜200%。拡大率は欄についてまわる）。
// 枠を全部固定しているときに、枠に出ていない欄を押すと、ポップ（画面の上に浮かぶ小窓）で出す。ポップは帯をつかんで動かし、右下で大きさを変える。メニューでもう一度押すか ✕ で閉じる。
//   ポップも欄の要素そのもの（position:fixed にするだけ）なので、iframe は読み込み直さない。
// 型・枠ごとの欄・境目の比率・選んでいる枠・固定・ポップの位置・メニューの開閉・拡大率は、このブラウザに覚える（localStorage）。
window.GokkoLayout = (() => {
  const STORE = "gokkoDiaLayout1";
  const main = document.getElementById("dlMain");
  const menu = document.getElementById("dlMenu");
  const sections = [...main.querySelectorAll(":scope > section[data-title]")];
  const byId = Object.fromEntries(sections.map((s) => [s.id, s]));

  // 型: 枠の数・境目（どの向きの比率を動かすか）
  const LAYOUTS = {
    "1":  { slots: 1, label: "1面", guts: [] },
    "lr": { slots: 2, label: "左右", guts: [["gv", "c"]] },
    "tb": { slots: 2, label: "上下", guts: [["gh", "r"]] },
    "l12": { slots: 3, label: "左1・右2", guts: [["gv", "c"], ["gh", "r"]] },
    "t2": { slots: 3, label: "上1・下2", guts: [["gh", "r"], ["gv", "c"]] },
    "q":  { slots: 4, label: "4面", guts: [["gv", "c"], ["gv2", "c"], ["gh", "r"]] },
  };
  // 型のボタンの小さな絵（グリッドの並び）
  const ICONS = {
    "1": ["1fr", "1fr", ["'a'"]],
    "lr": ["1fr 1fr", "1fr", ["'a b'"]],
    "tb": ["1fr", "1fr 1fr", ["'a'", "'b'"]],
    "l12": ["1fr 1fr", "1fr 1fr", ["'a b'", "'a c'"]],
    "t2": ["1fr 1fr", "1fr 1fr", ["'a a'", "'b c'"]],
    "q": ["1fr 1fr", "1fr 1fr", ["'a b'", "'c d'"]],
  };
  // メニューのグループの並び（ここにないグループは後ろに）
  const GROUP_ORDER = ["運行", "進路・信号", "ログ", "サーバー設定"];
  const DEFAULT = { layout: "lr", slots: ["diagramSec", "suggestSection", "queueSec", "manualSec"], c: 0.5, r: 0.5, active: 0, menuOff: false, closed: ["サーバー設定"], zoom: {}, locks: [false, false, false, false], pops: {} };
  const ZMIN = 50, ZMAX = 200;

  let st = load();
  function load() {
    let v = null;
    try { v = JSON.parse(localStorage.getItem(STORE) || "null"); } catch (e) {}
    const s = Object.assign({}, DEFAULT, v || {});
    if (!LAYOUTS[s.layout]) s.layout = DEFAULT.layout;
    if (!s.zoom || typeof s.zoom !== "object") s.zoom = {};
    s.locks = [0, 1, 2, 3].map((i) => !!(Array.isArray(s.locks) && s.locks[i]));
    s.pops = Object.fromEntries(Object.entries(s.pops && typeof s.pops === "object" ? s.pops : {}).filter(([id]) => byId[id]));
    s.slots = [0, 1, 2, 3].map((i) => (byId[s.slots[i]] ? s.slots[i] : null));
    // 欠けた枠は、まだ出していない欄で埋める
    for (let i = 0; i < 4; i++) if (!s.slots[i]) s.slots[i] = sections.map((x) => x.id).find((id) => !s.slots.includes(id));
    return s;
  }
  function save() { try { localStorage.setItem(STORE, JSON.stringify(st)); } catch (e) {} }

  const narrow = matchMedia("(max-width: 800px) and (pointer: coarse)"); // スマホだけ。パソコンでは、ウィンドウを細くしても並びを変えない（縮める）
  const count = () => (narrow.matches ? 1 : LAYOUTS[st.layout].slots);

  // ---- メニュー ----
  const groups = [];
  for (const s of sections) {
    const g = s.dataset.group || "その他";
    let grp = groups.find((x) => x.name === g);
    if (!grp) groups.push(grp = { name: g, items: [] });
    grp.items.push(s);
  }
  const rank = (g) => { const i = GROUP_ORDER.indexOf(g.name); return i < 0 ? 99 : i; };
  groups.sort((a, b) => rank(a) - rank(b));
  // グループの中の並び（ここにない欄は、画面に書いた順で後ろに）
  const ITEM_ORDER = ["diagramSec", "tidSec", "trainSec", "orderSec", "connSection", "rinjiSection", "speedSection", "eventStopSection", "noticeSection", "incidentSec",
    "manualSec", "blockSec", "stationModeSec", "loadSec", "queueSec", "occLogSec", "tokuLogSec", "suggestSection", "continueSec",
    "clockSec", "randomSec", "triggerSec", "tempTrainSection", "passingSec", "aiTrainSec"];
  const irank = (s) => { const i = ITEM_ORDER.indexOf(s.id); return i < 0 ? 99 : i; };
  for (const g of groups) g.items.sort((a, b) => irank(a) - irank(b));
  const esc = (t) => String(t).replace(/[&<>"]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));
  const icon = (k) => { const [c, r, a] = ICONS[k]; const n = new Set(a.join("").match(/[a-d]/g)).size;
    return `<span class="dl-icon" style="grid-template-columns:${c};grid-template-rows:${r};grid-template-areas:${a.join(" ")}">${"abcd".slice(0, n).split("").map((x) => `<i style="grid-area:${x}"></i>`).join("")}</span>`; };
  menu.innerHTML = `<div class="dl-layouts">${Object.keys(LAYOUTS).map((k) =>
      `<button type="button" data-layout="${k}" title="${LAYOUTS[k].label}">${icon(k)}</button>`).join("")}</div>
    ${groups.map((g) => `<details class="dl-group" data-group="${esc(g.name)}"${st.closed.includes(g.name) ? "" : " open"}><summary>${esc(g.name)}</summary>
      ${g.items.map((s) => `<button type="button" class="dl-item" data-sec="${s.id}"><span class="dl-name">${esc(s.dataset.title)}</span></button>`).join("")}</details>`).join("")}
    <button type="button" class="dl-reset">配置を最初に戻す</button>`;
  const items = Object.fromEntries([...menu.querySelectorAll(".dl-item")].map((b) => [b.dataset.sec, b]));

  menu.addEventListener("click", (ev) => {
    const lb = ev.target.closest("button[data-layout]");
    if (lb) { st.layout = lb.dataset.layout; if (st.active >= count()) st.active = 0; apply(); return; }
    const it = ev.target.closest(".dl-item");
    if (it) {
      const id = it.dataset.sec;
      if (st.pops[id]) { delete st.pops[id]; apply(); return; } // ポップで開いている欄は、もう一度押すと閉じる
      show(byId[id]); return;
    }
    if (ev.target.closest(".dl-reset")) {
      if (!confirm("欄の配置（型・枠・比率）を最初に戻しますか？")) return;
      st = Object.assign({}, DEFAULT, { slots: DEFAULT.slots.slice(), closed: DEFAULT.closed.slice(), zoom: {}, locks: [false, false, false, false], pops: {} }); apply();
      menu.querySelectorAll(".dl-group").forEach((d) => { d.open = !st.closed.includes(d.dataset.group); });
    }
  });
  menu.addEventListener("toggle", (ev) => {
    const d = ev.target; if (!d.matches || !d.matches(".dl-group")) return;
    st.closed = st.closed.filter((x) => x !== d.dataset.group).concat(d.open ? [] : [d.dataset.group]); save();
  }, true);
  document.getElementById("dlMenuToggle").onclick = () => { st.menuOff = !st.menuOff; apply(); };

  // ---- 枠への割り付け ----
  let guts = [], bars = [];
  // 欄の縮小: data-fit（中身に要る幅 px）を持つ欄は、枠がそれより細いと、並びを変えずに中身を縮める。
  // 下限（75%）より細い枠では、縮小を止めて欄の中を横に送る。人が決めた拡大率（帯の％）は、これに掛ける
  const FIT_MIN = 0.75;
  function setZoom(sec, pct) {
    const f = sec.gokkoFit || 1;
    sec.style.setProperty("--z", String((pct / 100) * f)); sec.style.setProperty("--fit", String(f)); sec.style.setProperty("--u", String(pct / 100));
  }
  function fit(sec) {
    const cs = getComputedStyle(sec), w = sec.clientWidth - parseFloat(cs.paddingLeft) - parseFloat(cs.paddingRight);
    if (w <= 0) return; // 隠している欄
    const f = Math.min(1, Math.max(FIT_MIN, w / Number((sec.classList.contains("dl-wide") && sec.dataset.fitWide) || sec.dataset.fit)));
    if (f === sec.gokkoFit) return;
    sec.gokkoFit = f; setZoom(sec, st.zoom[sec.id] || 100);
  }
  const fitRo = new ResizeObserver((list) => { for (const e of list) fit(e.target); });
  // ヘッダーとメニューは、ウィンドウの幅で同じように縮める（SHELL: ヘッダーに要る幅 px）
  const SHELL = 1360;
  const fitShell = () => document.documentElement.style.setProperty("--shell", String(narrow.matches ? 1 : Math.min(1, Math.max(FIT_MIN, innerWidth / SHELL))));
  const fitAll = () => { fitShell(); for (const s of sections) if (s.dataset.fit) fit(s); };
  for (const s of sections) if (s.dataset.fit) fitRo.observe(s);
  window.addEventListener("resize", fitAll);
  // 帯（枠の右上の帯・ポップの帯）。data-sec に欄の id、枠の帯は data-slot に枠の番号
  function zoomHtml(id) {
    const pct = st.zoom[id] || 100;
    return `<span class="dl-zoom"><button type="button" data-z="-10" title="縮小">−</button>
      <input type="range" min="${ZMIN}" max="${ZMAX}" step="5" value="${pct}" aria-label="${esc(byId[id].dataset.title)}の拡大率">
      <button type="button" data-z="10" title="拡大">＋</button>
      <button type="button" data-z="0" class="dl-zpct" title="100%に戻す">${pct}%</button></span>`;
  }
  function zoomTo(bar, pct) {
    pct = Math.min(ZMAX, Math.max(ZMIN, Math.round(pct / 5) * 5));
    const id = bar.dataset.sec;
    if (pct === 100) delete st.zoom[id]; else st.zoom[id] = pct;
    setZoom(byId[id], pct);
    bar.querySelector(".dl-zoom input").value = pct; bar.querySelector(".dl-zpct").textContent = `${pct}%`;
    save();
  }
  // 欄 sec の拡大率を d（%）だけ変える（埋め込みの TID の Ctrl＋ホイールから。tid.html）。その欄の帯があれば帯の表示もそろえる
  function zoomBy(sec, d) {
    const bar = bars.find((b) => b.dataset.sec === sec.id);
    if (bar) { zoomTo(bar, (st.zoom[sec.id] || 100) + d); return; }
    const pct = Math.min(ZMAX, Math.max(ZMIN, (st.zoom[sec.id] || 100) + d));
    if (pct === 100) delete st.zoom[sec.id]; else st.zoom[sec.id] = pct;
    setZoom(sec, pct); save();
  }
  for (const root of [document.body]) {
    root.addEventListener("input", (ev) => { const bar = ev.target.closest(".dl-bar"); if (bar && ev.target.matches(".dl-zoom input")) zoomTo(bar, +ev.target.value); });
  }
  document.body.addEventListener("click", (ev) => {
    const bar = ev.target.closest(".dl-bar");
    if (!bar) return;
    const b = ev.target.closest("button");
    if (!b) return;
    if (b.dataset.z !== undefined) { const d = +b.dataset.z; zoomTo(bar, d === 0 ? 100 : (st.zoom[bar.dataset.sec] || 100) + d); return; }
    if (b.dataset.lock !== undefined) { const i = +bar.dataset.slot; st.locks[i] = !st.locks[i]; apply(); return; }
    if (b.dataset.close !== undefined) { delete st.pops[bar.dataset.sec]; apply(); }
  });

  // ---- ポップ ----
  let popZ = 40;
  function popGeom(k) {
    const w = Math.min(640, innerWidth - 80), h = Math.min(460, innerHeight - 120);
    return { x: Math.min(innerWidth - w - 20, 120 + 32 * k), y: Math.min(innerHeight - h - 20, 90 + 32 * k), w, h };
  }
  function front(id) {
    const s = byId[id], bar = bars.find((b) => b.dataset.sec === id && b.classList.contains("dl-popbar"));
    s.style.zIndex = ++popZ; if (bar) bar.style.zIndex = ++popZ;
  }
  const BARH = 32;
  function placePop(id) {
    const g = st.pops[id], s = byId[id];
    g.x = Math.max(0, Math.min(innerWidth - 120, g.x)); g.y = Math.max(0, Math.min(innerHeight - BARH, g.y));
    Object.assign(s.style, { left: `${g.x}px`, top: `${g.y + BARH}px`, width: `${g.w}px`, height: `${g.h - BARH}px` });
    const bar = bars.find((b) => b.dataset.sec === id && b.classList.contains("dl-popbar"));
    if (bar) Object.assign(bar.style, { left: `${g.x}px`, top: `${g.y}px`, width: `${g.w}px` });
  }
  // ポップの大きさを右下でつかんで変えたら、帯の幅もそろえて覚える
  const ro = new ResizeObserver((list) => {
    for (const e of list) {
      const s = e.target, g = st.pops[s.id];
      if (!g || !s.classList.contains("dl-pop")) continue;
      const w = Math.round(s.offsetWidth), h = Math.round(s.offsetHeight) + BARH;
      if (w === g.w && h === g.h) continue;
      g.w = w; g.h = h;
      const bar = bars.find((b) => b.dataset.sec === s.id && b.classList.contains("dl-popbar"));
      if (bar) bar.style.width = `${w}px`;
      save();
    }
  });
  // 帯をつかんで動かす
  document.body.addEventListener("pointerdown", (ev) => {
    const bar = ev.target.closest(".dl-popbar");
    if (bar) front(bar.dataset.sec);
    const sec = ev.target.closest("section.dl-pop");
    if (sec) front(sec.id);
    if (!bar || ev.target.closest("button, input")) return;
    ev.preventDefault();
    const id = bar.dataset.sec, g = st.pops[id], sx = ev.clientX - g.x, sy = ev.clientY - g.y;
    bar.setPointerCapture(ev.pointerId); document.body.classList.add("dl-dragging");
    const move = (e) => { g.x = e.clientX - sx; g.y = e.clientY - sy; placePop(id); };
    const up = () => { bar.removeEventListener("pointermove", move); document.body.classList.remove("dl-dragging"); save(); };
    bar.addEventListener("pointermove", move);
    bar.addEventListener("pointerup", up, { once: true });
    bar.addEventListener("pointercancel", up, { once: true });
  }, true);
  function apply() {
    const n = count();
    main.dataset.layout = narrow.matches ? "1" : st.layout;
    main.style.setProperty("--c0", `${st.c}fr`); main.style.setProperty("--c1", `${1 - st.c}fr`);
    main.style.setProperty("--r0", `${st.r}fr`); main.style.setProperty("--r1", `${1 - st.r}fr`);
    document.body.classList.toggle("dl-menu-off", !!st.menuOff);
    const shown = st.slots.slice(0, n);
    for (const id of shown) delete st.pops[id]; // 枠に出た欄は、ポップを閉じる
    if (narrow.matches) st.pops = {};
    for (const s of sections) {
      const i = shown.indexOf(s.id), pop = !!st.pops[s.id];
      s.classList.toggle("dl-on", i >= 0); s.classList.toggle("dl-off", i < 0 && !pop); s.classList.toggle("dl-pop", pop);
      // 横いっぱいの枠（1面・上下・上1下2の上）では、対になる表を左右に、ほかは上下に並べる。並びは型だけで決まり、幅では変わらない
      s.classList.toggle("dl-wide", i >= 0 && (narrow.matches ? false : st.layout === "1" || st.layout === "tb" || (st.layout === "t2" && i === 0)));
      s.classList.toggle("dl-active", i >= 0 && i === st.active && n > 1);
      s.classList.toggle("dl-locked", i >= 0 && n > 1 && st.locks[i]);
      s.style.gridArea = i >= 0 ? `p${i}` : "";
      if (pop) { if (!s.style.zIndex) s.style.zIndex = ++popZ; ro.observe(s); }
      else { ro.unobserve(s); for (const k of ["left", "top", "width", "height", "zIndex"]) s.style[k] = ""; }
      setZoom(s, st.zoom[s.id] || 100);
    }
    for (const [id, b] of Object.entries(items)) {
      const i = shown.indexOf(id);
      b.classList.toggle("shown", i >= 0); b.classList.toggle("act", i === st.active);
      let tag = b.querySelector(".dl-slot");
      if (i >= 0 && n > 1) { if (!tag) { tag = document.createElement("span"); tag.className = "dl-slot"; b.append(tag); } tag.textContent = i + 1; }
      else if (tag) tag.remove();
    }
    menu.querySelectorAll("button[data-layout]").forEach((b) => b.classList.toggle("on", b.dataset.layout === st.layout));
    guts.forEach((g) => g.remove());
    guts = narrow.matches ? [] : LAYOUTS[st.layout].guts.map(([area, axis]) => {
      const g = document.createElement("div");
      g.className = "dl-gut"; g.dataset.axis = axis; g.style.gridArea = area;
      g.title = "ドラッグで大きさを変える（ダブルクリックで半分ずつ）";
      main.append(g); return g;
    });
    // 枠の右上の帯（欄とは別の部品を、同じ枠に重ねる。欄の中身は触らない）と、ポップの帯
    bars.forEach((b) => b.remove());
    bars = narrow.matches ? [] : shown.map((id, i) => {
      const b = document.createElement("div");
      b.className = "dl-bar dl-framebar"; b.style.gridArea = `p${i}`; b.dataset.sec = id; b.dataset.slot = i;
      const locked = n > 1 && st.locks[i];
      b.innerHTML = (n > 1 ? `<button type="button" data-lock class="dl-pin${locked ? " on" : ""}" title="${locked ? "固定を外す" : "この枠を固定（メニューや知らせで入れ替わらない）"}">📌</button>` : "") + zoomHtml(id);
      main.append(b); return b;
    });
    for (const id of Object.keys(st.pops)) {
      const b = document.createElement("div");
      b.className = "dl-bar dl-popbar"; b.dataset.sec = id;
      b.innerHTML = `<b class="dl-poptitle">${esc(byId[id].dataset.title)}</b>${zoomHtml(id)}<button type="button" data-close title="閉じる">✕</button>`;
      main.append(b); bars.push(b); // main の中に置く（ポップを確認の窓より下に重ねる。diasettings.html の main の z-index）
      if (!st.pops[id].w) Object.assign(st.pops[id], popGeom(Object.keys(st.pops).indexOf(id)));
      placePop(id); b.style.zIndex = (+byId[id].style.zIndex || popZ) + 1;
    }
    for (const [id, b] of Object.entries(items)) b.classList.toggle("popped", !!st.pops[id]);
    fitAll();
    save();
    // 隠していた欄を出したとき: canvas・iframe が大きさを測り直せるように
    requestAnimationFrame(() => window.dispatchEvent(new Event("resize")));
  }

  // 境目のドラッグ
  main.addEventListener("pointerdown", (ev) => {
    const g = ev.target.closest(".dl-gut");
    if (!g) return;
    ev.preventDefault();
    const axis = g.dataset.axis, r = main.getBoundingClientRect();
    g.setPointerCapture(ev.pointerId); g.classList.add("drag"); document.body.classList.add("dl-dragging");
    const move = (e) => {
      const f = axis === "c" ? (e.clientX - r.left) / r.width : (e.clientY - r.top) / r.height;
      st[axis] = Math.min(0.85, Math.max(0.15, f));
      main.style.setProperty(`--${axis}0`, `${st[axis]}fr`); main.style.setProperty(`--${axis}1`, `${1 - st[axis]}fr`);
    };
    const up = () => { g.removeEventListener("pointermove", move); g.classList.remove("drag"); document.body.classList.remove("dl-dragging"); apply(); };
    g.addEventListener("pointermove", move);
    g.addEventListener("pointerup", up, { once: true });
    g.addEventListener("pointercancel", up, { once: true });
  });
  main.addEventListener("dblclick", (ev) => { const g = ev.target.closest(".dl-gut"); if (g) { st[g.dataset.axis] = 0.5; apply(); } });

  // 枠を押すと、その枠を選ぶ（次にメニューで押した欄がそこに出る）
  const pick = (sec) => { const i = st.slots.slice(0, count()).indexOf(sec && sec.id); if (i >= 0 && i !== st.active) { st.active = i; apply(); } };
  main.addEventListener("pointerdown", (ev) => pick(ev.target.closest("main > section")), true);
  // iframe の中を押したときは親に届かないので、フォーカスが iframe に移ったことで知る
  window.addEventListener("blur", () => setTimeout(() => {
    const a = document.activeElement;
    if (a && a.tagName === "IFRAME") pick(a.closest("main > section"));
  }, 0));
  narrow.addEventListener("change", apply);

  // 欄を出す。el は欄そのもの・欄の中の要素のどちらでもよい。
  // もう出ていればその枠（ポップ）を前に出して光らせる。出ていなければ選んでいる枠に出す（固定していれば、固定していない枠に）。
  // 入れ替えた欄は、出したい欄がいた所（型より後ろの見えない枠）へ回す。枠が全部固定なら、ポップで出す
  // from: 押した要素。その欄が選んでいる枠にあるときは、ほかの枠（なければポップ）に出して、押した欄を残す
  function show(el, from) {
    const sec = el && el.closest("main > section");
    if (!sec) return;
    const n = count(), shown = st.slots.slice(0, n);
    const at = shown.indexOf(sec.id);
    if (st.pops[sec.id]) front(sec.id);
    else if (at >= 0) st.active = at;
    else {
      const src = from && n > 1 && !narrow.matches ? shown.indexOf(from.closest("main > section")?.id) : -1;
      const free = (i) => narrow.matches || n === 1 || (!st.locks[i] && i !== src);
      const to = free(st.active) ? st.active : [...Array(n).keys()].find(free);
      if (to == null) { st.pops[sec.id] = {}; }
      else {
        const from = st.slots.indexOf(sec.id);
        if (from >= 0) st.slots[from] = st.slots[to];
        st.slots[to] = sec.id; st.active = to;
      }
    }
    apply();
    if (st.pops[sec.id]) front(sec.id);
    sec.classList.remove("dl-flash");
    if (!st.pops[sec.id]) { void sec.offsetWidth; sec.classList.add("dl-flash"); } // ポップは光らせない
    if (el !== sec) el.scrollIntoView({ behavior: "smooth", block: "nearest" });
  }

  // メニューの赤い点: 知らせが出ている欄（ヘッダーの知らせと同じもの）
  const alerts = {
    queueSec: () => visible("jamAlert"),
    aiTrainSec: () => visible("lateAlert"),
    connSection: () => visible("connAlert"),
    noticeSection: () => visible("noticeAlert"),
    suggestSection: () => byId.suggestSection.classList.contains("suggest-on"),
    incidentSec: () => !!document.querySelector("#incidents table"),
  };
  function visible(id) { const e = document.getElementById(id); return !!e && e.style.display !== "none" && e.style.display !== ""; }
  function drawDots() {
    const on = new Set();
    for (const [id, f] of Object.entries(alerts)) {
      const b = items[id]; if (!b) continue;
      let hit = false; try { hit = f(); } catch (e) {}
      let dot = b.querySelector(".dl-dot");
      if (hit && !dot) { dot = document.createElement("span"); dot.className = "dl-dot"; b.querySelector(".dl-name").after(dot); }
      else if (!hit && dot) dot.remove();
      if (hit) on.add(byId[id].dataset.group);
    }
    menu.querySelectorAll(".dl-group").forEach((d) => { if (on.has(d.dataset.group)) d.dataset.alert = "1"; else delete d.dataset.alert; });
  }
  setInterval(drawDots, 1000);

  apply();
  return { show, zoomBy };
})();
