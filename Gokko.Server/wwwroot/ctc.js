// 人間卒業モード（在線位置の画面 tid.html?ctc=区間ID）。自動進路で取っている進路を、人が1人で、線路の上のボタンから取る。
// ・区間の駅だけを大きく描き（ctc-layout.json の unit・unitY）、線路の上に信号機ごとの進路のボタンを重ねる（同じ信号機の進路は縦に積む）
// ・ボタン1つで進路が取れる（信号制御盤で発点てこを倒して着点ボタンを押すのと同じ。サーバーは同じ盤 RelayStation を扱うので、盤の画面と食い違わない）
// ・取り消すときは、「取消」を押してから進路のボタンを押す（盤でてこを定位へ戻すのと同じ。接近鎖錠の時素も同じ）
// ・動くのは、この画面からの申請と、司令用管理画面の区間の許可の両方がそろったとき（申請は盤の解放の鍵 R と同じ働き。その駅は自動の進路から切り離す）
//   司令員がいないときは申請だけで、区間の自動の進路が全部解けたらサーバーが許可し、許可の運転通告書を出す（見出しの帯から開く）
// ・ボタンの色は信号制御盤のてこの色: 赤＝出発・場内、白＝入換
// ・区間（館浜〜大道寺・藤江〜三郷・館浜〜三郷）の駅のうち、駅扱い（信号制御盤の解放の鍵が R）の駅は信号制御盤だけで扱う。その駅のボタンは押せない見た目にする（サーバーも断る）
// ・ボタンの置き場は ctc-layout.json の stations。書いていない駅は、進路の始まり（信号機の場所）の手前に自動で置く（autoGroups）
// ・三郷は信号制御盤がなく、この画面だけで扱う（サーバーの wwwroot/ctc/stations/TH57.json）
(() => {
  const SECTION = new URLSearchParams(location.search).get("ctc");
  if (!SECTION) { window.GokkoCtc = { on: false }; return; }

  // ボタンの大きさ（px）。名前（てこの名前は4文字まで）を1行で書ける幅の、正方形に近い形。まとめたボタン（総括制御）だけ幅を広く。
  // 進路の向きへ浅く尖った形で、尖りの頂点がボタンの端（幅に含む）
  const COLW = 34, COMBOW = 58, ROWH = 24, GAP = 2, TIP = 5;
  let conf = null;          // ctc-layout.json
  let section = null;       // { name, stations }
  const data = {};          // 駅 → 盤の駅データ（進路・てこ）
  const state = {};         // 駅 → 盤の状態（/api/relay/駅/events）
  let cancelArmed = false;
  let overlay = null, last = { X: null };

  const esc = (s) => Gokko.esc(s);
  const $ = (id) => document.getElementById(id);

  // ---- 見た目 ----
  const css = document.createElement("style");
  css.textContent = `
    #ctcBar { display: flex; gap: 10px; align-items: center; flex-wrap: wrap; }
    #ctcBar button { border-radius: 8px; padding: 5px 14px; font-weight: 700; }
    #ctcApply.on { background: #1f6feb; color: #fff; border-color: #1f6feb; }
    #ctcCancel.armed { background: #e07000; color: #fff; border-color: #e07000; }
    .ctcSt { font-size: 13px; padding: 2px 10px; border-radius: 999px; background: #eef1f5; color: #4b5563; }
    .ctcSt.active { background: #fff1e0; color: #b85c00; font-weight: 700; }
    .ctcSt.wait { background: #e8f0ff; color: #1f4fb0; }
    .ctcSt.panel { background: #ececec; color: #555; }
    /* 駅扱いの開放（司令員がいないときは申請だけで、自動の進路が解けたらサーバーが許可し、許可の運転通告書を出す）の帯 */
    #ctcRelease { display: none; font-size: 13px; padding: 4px 12px; border-radius: 8px; border: 1px solid transparent; }
    #ctcRelease.wait { display: inline-block; background: #e8f0ff; color: #1f4fb0; border-color: #c9d8fb; }
    #ctcRelease.ok { display: inline-block; background: #fff1e0; color: #8a4500; border-color: #f2c48d; cursor: pointer; font-weight: 700; }
    #ctcRelease.ok:hover { background: #ffe6c7; }
    #ctcNotice { position: fixed; inset: 0; z-index: 40; background: rgba(15, 23, 42, .45); display: none; align-items: center; justify-content: center; }
    #ctcNotice.open { display: flex; }
    #ctcNotice .paper { background: #fff; color: #111827; width: min(440px, calc(100vw - 32px)); border-radius: 12px; padding: 18px 20px; box-shadow: 0 12px 40px rgba(0,0,0,.25); }
    #ctcNotice h2 { margin: 0 0 4px; font-size: 18px; }
    #ctcNotice .meta { color: #6b7280; font-size: 12px; margin-bottom: 12px; }
    #ctcNotice ul { margin: 0 0 14px; padding-left: 18px; line-height: 1.7; }
    #ctcNotice .close { float: right; border-radius: 8px; padding: 4px 14px; }
    #ctcOverlay { position: absolute; left: 0; top: 0; pointer-events: none; }
    /* ボタンは進路の向きへ尖った矢印の形（dr＝右へ、dl＝左へ）。縁は外の形、塗りは内の形（1.5px 内側）で描く。信号が開いたら、下の端に緑の帯 */
    .rb { position: absolute; width: ${COLW}px; height: ${ROWH}px; pointer-events: auto; cursor: pointer; isolation: isolate;
          display: flex; align-items: center; justify-content: center; padding: 0; border: none; border-radius: 0;
          font: 700 11px/1 "Yu Gothic UI", "Hiragino Sans", system-ui, sans-serif; letter-spacing: 0;
          transition: transform .06s; white-space: nowrap; background: var(--edge); color: var(--ink); clip-path: var(--outer); }
    .rb::before { content: ""; position: absolute; inset: 0; z-index: -1; background: var(--fill); clip-path: var(--inner); }
    .rb.dr { --outer: polygon(0 0, calc(100% - ${TIP}px) 0, 100% 50%, calc(100% - ${TIP}px) 100%, 0 100%);
             --inner: polygon(1.5px 1.5px, calc(100% - ${TIP + 1.2}px) 1.5px, calc(100% - 2px) 50%, calc(100% - ${TIP + 1.2}px) calc(100% - 1.5px), 1.5px calc(100% - 1.5px)); padding: 0 ${TIP}px 0 1px; }
    .rb.dl { --outer: polygon(${TIP}px 0, 100% 0, 100% 100%, ${TIP}px 100%, 0 50%);
             --inner: polygon(${TIP + 1.2}px 1.5px, calc(100% - 1.5px) 1.5px, calc(100% - 1.5px) calc(100% - 1.5px), ${TIP + 1.2}px calc(100% - 1.5px), 2px 50%); padding: 0 1px 0 ${TIP}px; }
    .rb:active { transform: translateY(1px); }
    .rb.combo { width: ${COMBOW}px; font-size: 10px; }
    .rb.main  { --edge: #d62828; --fill: #fff3f3; --ink: #b3191f; }
    .rb.shunt { --edge: #8b93a1; --fill: #ffffff; --ink: #303846; }
    .rb.main.set  { --fill: #d62828; --ink: #fff; }
    .rb.shunt.set { --edge: #111827; --fill: #e5e8ee; --ink: #111827; }
    .rb.go::after { content: ""; position: absolute; left: 1.5px; right: 1.5px; bottom: 1.5px; height: 2px; background: #2fd05a; }
    .rb.dim { opacity: .45; }
    .rb.autoleft { opacity: 1; --edge: #2b5cb0; --ink: #1f4fb0; }   /* 切替中に残っている自動の進路（縁は clip-path で切れるので、縁の色で見せる） */
    .rb.lock { --edge: #c3c8d0 !important; --fill: #f1f3f6 !important; --ink: #9aa1ab !important; cursor: not-allowed; }
    .rb.lock::after { display: none; }
    .rb.wait { animation: ctcBlink .8s steps(2, start) infinite; }
    .rb.rel  { animation: ctcBlink 1.6s steps(2, start) infinite; }
    #ctcOverlay.armed .rb.set, #ctcOverlay.armed .rb.wait, #ctcOverlay.armed .rb.rel { --edge: #e07000; }
    @keyframes ctcBlink { to { filter: brightness(1.35) saturate(.4); opacity: .55; } }
    #ctcToast { position: fixed; left: 50%; bottom: 24px; transform: translateX(-50%); background: #1d2330; color: #fff; padding: 8px 16px; border-radius: 8px; font-size: 14px; z-index: 20; display: none; }
    #ctcLogin { position: fixed; top: 52px; right: 12px; z-index: 30; background: #fff; border: 1px solid #d9dde3; border-radius: 8px; padding: 10px 12px; font-size: 13px; display: none; box-shadow: 0 4px 16px rgba(0,0,0,.18); }
    #ctcLogin.open { display: block; }
    #ctcLogin input { display: block; width: 180px; margin: 4px 0 8px; }
    #ctcLogin p { margin: 6px 0 0; color: #c62828; max-width: 200px; }
  `;
  document.head.appendChild(css);

  function toast(text) {
    let t = $("ctcToast");
    if (!t) { t = document.createElement("div"); t.id = "ctcToast"; document.body.appendChild(t); }
    t.textContent = text; t.style.display = "block";
    clearTimeout(toast.timer); toast.timer = setTimeout(() => (t.style.display = "none"), 3500);
  }

  // ---- 見出し（申請・取消・ログイン） ----
  let login = null;
  function buildHeader() {
    document.title = "人間卒業モード " + section.name;
    const h1 = document.querySelector("header h1");
    h1.textContent = "人間卒業モード " + section.name;
    const bar = document.createElement("span");
    bar.id = "ctcBar";
    bar.innerHTML = `<button id="ctcApply" title="区間の駅を自動の進路から切り離して、この画面で進路を取ります（司令員がいれば司令用管理画面の許可が要ります。いなければ、自動の進路が解けたら自動で許可します）">申請</button>
      <button id="ctcCancel" title="押してから進路のボタンを押すと、その進路を取り消します">取消</button>
      <span id="ctcStations"></span><span id="ctcRelease"></span><button id="ctcWho">ログイン</button>`;
    h1.after(bar);
    const box = document.createElement("div");
    box.id = "ctcLogin";
    box.innerHTML = `社員番号<input id="loginId" autocomplete="username" inputmode="numeric">パスワード<input id="loginPw" type="password" autocomplete="current-password">
      <button id="loginGo">ログイン</button> <button id="loginClose">閉じる</button><p id="loginMsg"></p>`;
    document.body.appendChild(box);
    login = GokkoLogin.create({ who: $("ctcWho"), panel: box });
    $("ctcApply").onclick = async () => {
      const on = !section.stations.every((st) => state[st] && state[st].graduate && state[st].graduate.on);
      for (const st of section.stations) await send(st, "graduate", on ? "on" : "off");
    };
    $("ctcCancel").onclick = () => { cancelArmed = !cancelArmed; showBar(); paint(); };
    const paper = document.createElement("div");
    paper.id = "ctcNotice";
    paper.innerHTML = `<div class="paper" role="dialog" aria-modal="true"></div>`;
    paper.onclick = (ev) => { if (ev.target === paper || ev.target.closest(".close")) paper.classList.remove("open"); };
    document.body.appendChild(paper);
    $("ctcRelease").onclick = () => { if (release && release.notice) showNotice(release.notice); };
    pollRelease();
  }

  // ---- 駅扱いの開放の様子（司令員がいないとき）。FAX がないので、許可の運転通告書はこの帯から開く ----
  let release = null;
  async function pollRelease() {
    try {
      const res = await fetch(`/api/relay/graduate/${encodeURIComponent(SECTION)}/release`, { cache: "no-store" });
      if (res.ok) { release = await res.json(); showRelease(); }
    } catch (e) { /* つながらなければ次に */ }
    setTimeout(pollRelease, 3000);
  }

  function showRelease() {
    const el = $("ctcRelease");
    if (!el) return;
    const applied = section.stations.every((st) => state[st] && state[st].graduate && state[st].graduate.on);
    let cls = "", text = "", title = "";
    if (release && release.state === "auto" && release.notice) {
      cls = "ok"; text = `${release.notice.title} 駅扱い開放の許可`; title = "押すと運転通告書を開きます";
    } else if (release && release.state === "pending") {
      cls = "wait"; text = "許可待ち（自動で取った進路が解けるのを待っています）";
      title = "司令員がいないので、区間の自動の進路を止めています。取ってある進路が全部解けたら自動で許可し、運転通告書を出します";
    } else if (applied && release && !release.state && release.onDuty) {
      cls = "wait"; text = "司令員の許可待ち"; title = "司令員が出勤中なので、司令員が司令用管理画面で許可します";
    }
    el.className = cls; el.textContent = text; el.title = title;
    // 画面を開いたあとに新しく届いた許可は、一度だけ開いて見せる（開く前からあったものは帯だけ）
    if (release) {
      const no = release.notice ? release.notice.number : null;
      if (seenNotice === undefined) seenNotice = no;
      else if (no && no !== seenNotice) { seenNotice = no; showNotice(release.notice); }
    }
  }
  let seenNotice;

  function showNotice(n) {
    const paper = $("ctcNotice");
    paper.querySelector(".paper").innerHTML = `<button class="close">閉じる</button><h2>運転通告書 ${esc(n.title)}</h2>
      <div class="meta">${esc(n.issued)} 発令 ・ ${esc(n.issuer)} ・ 人間卒業モード ${esc(section.name)} 殿</div>
      <ul>${(n.lines || []).map((l) => `<li>${esc(l)}</li>`).join("")}</ul>`;
    paper.classList.add("open");
  }

  function showBar() {
    const all = section.stations.map((st) => (state[st] && state[st].graduate) || {});
    const on = all.length > 0 && all.every((g) => g.on);
    $("ctcApply").textContent = on ? "申請を取り下げる" : "申請";
    $("ctcApply").classList.toggle("on", on);
    $("ctcCancel").classList.toggle("armed", cancelArmed);
    // 駅ごとの様子を、同じ様子の駅でまとめて出す（区間の駅が多いので。全駅が同じなら「全駅」）
    const groups = new Map();
    for (const st of section.stations) {
      const s = state[st], g = (s && s.graduate) || {};
      const [cls, text] = !s ? ["", "接続中…"] : panelLocal(s) ? ["panel", "信号制御盤で扱い中"] : g.active ? ["active", "動作中"]
        : g.switching ? ["wait", "切替中（自動の進路が通り終わるまで）"]
        : g.on ? ["wait", "申請中（許可待ち）"] : g.allowed ? ["", "許可あり・未申請"] : ["", "未申請"];
      const k = cls + "|" + text;
      if (!groups.has(k)) groups.set(k, { cls, text, names: [] });
      const nm = (data[st] && data[st].name) || st;
      groups.get(k).names.push(nm);
      // 切替中の駅は、残っている自動の進路を札の説明に出す
      if (g.switching && g.left && g.left.length) (groups.get(k).left = groups.get(k).left || []).push(`${nm} ${g.left.join("・")}`);
    }
    $("ctcStations").innerHTML = [...groups.values()].map((g) =>
      `<span class="ctcSt ${g.cls}" title="${esc(g.names.join("・") + (g.left ? "\n残っている自動の進路: " + g.left.join("／") : ""))}">${groups.size === 1 ? "全駅" : esc(g.names.join("・"))}: ${g.text}</span>`).join(" ");
    showRelease();
  }

  async function send(st, op, id) {
    const token = GokkoCrew.token();
    if (!token) { login.show("進路を取るには、社員番号でログインしてください"); return { ok: false }; }
    try {
      const res = await fetch(`/api/relay/${encodeURIComponent(st)}/op`, {
        method: "POST", headers: { "Content-Type": "application/json", "X-Crew-Token": token }, body: JSON.stringify({ op, id })
      });
      const j = await res.json();
      if (!j.ok && j.message) {
        if (j.message.includes("ログイン")) { GokkoCrew.clear && GokkoCrew.clear(); login.showWho(); login.show(j.message); }
        else toast(j.message);
      }
      return j;
    } catch (e) { toast("サーバーにつながりません"); return { ok: false }; }
  }

  // ---- 盤の状態を受け取る（信号制御盤と同じ中身を、区間の駅をまとめて1本で。駅ごとにつなぐとブラウザの同時接続の数を超える） ----
  function listen(stations) {
    const es = new EventSource(`/api/relay/events?st=${stations.map(encodeURIComponent).join(",")}`);
    es.onmessage = (ev) => {
      try { const m = JSON.parse(ev.data); state[m.st] = m.d.state; } catch (e) { return; }
      showBar(); paint();
    };
  }

  // 駅扱い（司令用管理画面で駅扱い、かつ信号制御盤の解放の鍵が R）: 信号制御盤だけで扱う駅
  const panelLocal = (s) => !!(s && s.adminLocal && s.key && s.key.inserted && s.key.pos === "R");
  // この画面から進路を取れる駅（人間卒業モードが動いている）
  const usable = (st) => !!(state[st] && state[st].graduate && state[st].graduate.active);

  // ---- 区間の駅だけにして大きく描く（tid.html が配線のデータを読んだときに呼ぶ） ----
  async function prepare(raw) {
    await ready;
    const seq = raw.sequence, keep = new Set();
    seq.forEach((e, i) => {
      if (!e.yard || !section.stations.includes(e.yard)) return;
      keep.add(i);
      if (i > 0 && !seq[i - 1].yard) keep.add(i - 1);          // 両側の駅間も（列車が近づくのが見えるように）
      if (i + 1 < seq.length && !seq[i + 1].yard) keep.add(i + 1);
    });
    return {
      ...raw, unit: conf.unit || raw.unit, unitY: conf.unitY || raw.unitY, boxPad: conf.boxPad || 0,
      sequence: seq.filter((_, i) => keep.has(i)).map((e) => e.yard ? e : { ...e, gap: Math.max(6, Math.round(e.gap * (conf.gapScale || 1))) })
    };
  }

  // ---- ボタン ----
  function routeOf(st, name) { return data[st] && data[st].routes.find((r) => r.name === name); }
  function kindOf(st, id) {
    if (id.includes("+")) return "main";
    const r = routeOf(st, id), l = r && data[st].signalLevers.find((x) => x.n === r.lever);
    return l && l.kind === "shunt" ? "shunt" : "main";
  }

  // 進路の向き（ボタンを尖らせる側）。R のてこは右（三郷方）へ、L のてこは左（館浜方）へ。まとめたボタンは先の進路の向き
  function dirOf(st, id) {
    const r = routeOf(st, id.split("+")[0]);
    return r && r.side === "L" ? "dl" : "dr";
  }

  // ボタンの状態: go（信号が開いている）・set（進路ができている）・wait（選んで待っている）・rel（接近鎖錠の時素で解ける途中）
  function statusOf(st, id) {
    const s = state[st];
    if (!s) return { cls: "" };
    const names = id.split("+");
    const set = names.every((n) => s.set.includes(n));
    const go = names.every((n) => s.go.includes(n));
    const timer = names.map((n) => s.timers && s.timers[n]).find(Boolean);
    const waiting = names.some((n) => Object.values(s.req || {}).includes(n) || (s.thr || []).includes(n));
    if (timer) return { cls: "set rel", sec: Math.max(0, Math.ceil((timer.until - Date.now()) / 1000)) };
    if (set) return { cls: "set" + (go ? " go" : "") };
    if (waiting) return { cls: "wait" };
    return { cls: "" };
  }

  // ---- ボタンの置き場を自動で決める（ctc-layout.json に書いていない駅） ----
  // 進路の始まり（信号機の場所）を、在線位置の画面の線から探す: 進路の最初の回路の端のうち、接近区間の回路に接する端。
  // 見つからなければ、次の回路に接しない端のうち、R の進路は左端・L の進路は右端。
  // ボタンは信号機の手前（R は左・L は右）に置き、尖った先を信号機に向ける。同じてこの同じ向きの進路は縦に積み（1列）、
  // 同じ場所のほかのてこは手前へ列を足す。総括制御で2つ取れる進路は、まとめたボタンの列を足す。
  // 置き場は束（tid と同じ形 { at, grow, cols, side }）で返す。at は駅の左端からの座標
  const near = (a, b) => Math.abs(a[0] - b[0]) < 0.05 && Math.abs(a[1] - b[1]) < 0.05;
  function signalPoint(r, layout) {
    const lines = (c) => layout.circuits[c] || [];
    const first = r.circuits.find((c) => lines(c).length);
    if (!first) return null;
    const ends = lines(first).flatMap((l) => [l[0], l[l.length - 1]]);
    const touch = (p, cs) => cs.some((c) => lines(c).some((l) => l.some((q) => near(p, q))));
    const pick = (ps) => ps.length ? ps.reduce((a, b) => (r.side === "L" ? b[0] > a[0] : b[0] < a[0]) ? b : a) : null;
    const others = r.circuits.filter((c) => c !== first);
    const p = pick(ends.filter((q) => touch(q, r.approach || []) && !touch(q, others)));
    if (p) return flat(p, r.approach, lines) || p;
    return pick(ends.filter((q) => !touch(q, others))) || pick(ends);
  }
  // 信号機が線の折れ目（斜めの線の端。日野森の 3L）にあるときは、手前の回路をたどって、最初の水平な線の始まりにボタンを置く
  function flat(p, approach, lines) {
    for (const c of approach || []) for (const l0 of lines(c)) {
      const l = near(l0[0], p) ? l0 : near(l0[l0.length - 1], p) ? l0.slice().reverse() : null;
      if (!l) continue;
      for (let i = 0; i + 1 < l.length; i++) {
        if (Math.abs(l[i][0] - p[0]) > 8) break;
        if (Math.abs(l[i + 1][1] - l[i][1]) < 0.01) return l[i];
      }
    }
    return null;
  }
  const autoCache = {};
  function autoGroups(st, layout, stn) {
    if (autoCache[st]) return autoCache[st];
    const d = data[st];
    if (!d) return [];
    // てこと向きごとに、進路の並び（データの順）と、信号機の場所
    const spots = new Map();
    for (const r of d.routes) {
      const p = signalPoint(r, layout);
      if (!p) continue;
      const k = r.lever + r.side;
      if (!spots.has(k)) spots.set(k, { side: r.side, p, kind: kindOf(st, r.name), names: [], combos: [] });
      const sp = spots.get(k);
      if (!sp.names.includes(r.name)) sp.names.push(r.name);
      for (const second of Object.values(r.through || {})) if (!sp.combos.includes(`${r.name}+${second}`)) sp.combos.push(`${r.name}+${second}`);
    }
    // 同じ場所（同じ高さで近い）の束: 同じ種類（主信号機・入換）なら同じ列に積み（藤江の 12R・13R のように、1つの場内信号機を番線ごとのてこで取る駅）、
    // 種類が違えば手前へ列を足す
    const groups = [];
    for (const sp of spots.values()) {
      const same = groups.find((g) => g.side === sp.side && Math.abs(g.p[1] - sp.p[1]) < 0.05 && Math.abs(g.p[0] - sp.p[0]) < 0.6);
      const g = same || (groups.push({ side: sp.side, p: sp.p, cols: [], kinds: [] }), groups[groups.length - 1]);
      const ci = g.kinds.indexOf(sp.kind);
      if (ci >= 0) g.cols[ci].push(...sp.names);
      else { g.cols.push(sp.names.slice()); g.kinds.push(sp.kind); }
      if (sp.combos.length) { g.cols.push(sp.combos); g.kinds.push("combo:" + sp.names[0]); }
    }
    autoCache[st] = groups.map((g) => {
      const w = colsW(g.cols) / conf.unit;
      // R: 右の端（尖り）を信号機の少し左に。L: 左の端を信号機の少し右に。L の列は信号機に近い順に右へ並ぶので、並びを逆に持つ
      return g.side === "L"
        ? { at: [g.p[0] - stn.x0 + 0.1, g.p[1]], grow: "down", cols: g.cols, side: "L", auto: true }
        : { at: [g.p[0] - stn.x0 - 0.1 - w, g.p[1]], grow: "down", cols: g.cols.slice().reverse(), side: "R", auto: true };
    });
    return autoCache[st];
  }
  const colW = (c) => (c.some((x) => x.includes("+")) ? COMBOW : COLW);
  const colsW = (cols) => cols.reduce((a, c) => a + colW(c) + GAP, 0) - GAP;

  function buttons(X, Y, layout) {
    const out = [];
    for (const st of section.stations) {
      const stn = layout.stations.find((x) => x.id === st);
      if (!stn) continue;
      const placed = [];   // 自動で置いた束の場所（重なったら、信号機から離れる向きへずらす）
      for (const g of conf.stations[st] || autoGroups(st, layout, stn)) {
        let base = X(stn.x0 + g.at[0]);
        if (g.auto) {
          const w = colsW(g.cols), top = Y(g.at[1]) - ROWH / 2, bottom = top + Math.max(...g.cols.map((c) => c.length)) * (ROWH + GAP);
          const away = g.side === "L" ? 1 : -1;
          for (let i = 0; i < 60 && placed.some((r) => base < r[2] && base + w > r[0] && top < r[3] && bottom > r[1]); i++) base += away * 4;
          placed.push([base - 2, top - 2, base + w + 2, bottom + 2]);
        }
        g.cols.forEach((col, ci) => col.forEach((id, ri) => {
          const left = base + g.cols.slice(0, ci).reduce((a, c) => a + colW(c) + GAP, 0);
          const top = Y(g.at[1]) - ROWH / 2 + (g.grow === "up" ? -1 : 1) * ri * (ROWH + GAP);
          out.push({ st, id, left, top });
        }));
      }
    }
    return out;
  }

  // 列番の置き場（tid.html が呼ぶ）: 列車がいる線（lines。配線の座標）の上で、ボタンにも先に置いた列番（taken）にも重ならない所。
  // 列車の中ほど（anchor）に近い所から順に、線に沿って 4px ずつ探す。見つからなければ null（tid.html は線の少し上に出す）
  let btnRects = { key: null, rects: [] };
  function labelAt(X, Y, layout, lines, anchor, w, h, taken) {
    const key = `${X(0)},${Y(0)},${X(10)},${Y(10)}`;
    if (btnRects.key !== key) btnRects = { key, rects: buttons(X, Y, layout).map((b) => [b.left - 2, b.top - 2, b.left + (b.id.includes("+") ? COMBOW : COLW) + 2, b.top + ROWH + 2]) };
    const cands = [];
    for (const l of lines) for (let i = 0; i + 1 < l.length; i++) {
      const x1 = X(l[i][0]), y1 = Y(l[i][1]), x2 = X(l[i + 1][0]), y2 = Y(l[i + 1][1]);
      const n = Math.max(1, Math.ceil(Math.hypot(x2 - x1, y2 - y1) / 4));
      for (let k = 0; k <= n; k++) cands.push([x1 + (x2 - x1) * k / n, y1 + (y2 - y1) * k / n]);
    }
    const ax = X(anchor[0]), ay = Y(anchor[1]);
    cands.sort((a, b) => Math.hypot(a[0] - ax, a[1] - ay) - Math.hypot(b[0] - ax, b[1] - ay));
    const hit = (x, y) => (r) => x - w / 2 < r[2] && x + w / 2 > r[0] && y - h / 2 < r[3] && y + h / 2 > r[1];
    const at = cands.find(([x, y]) => !btnRects.rects.some(hit(x, y)) && !taken.some(hit(x, y)));
    if (at) taken.push([at[0] - w / 2 - 2, at[1] - h / 2, at[0] + w / 2 + 2, at[1] + h / 2]);
    return at || null;
  }

  const titleOf = (id) => id.includes("+") ? id.replace("+", " と ") + " をいっしょに取る（総括制御）" : id;

  // ボタンの名前は1行（"31LC" を折り返さない）
  const lab = (id) => `<span>${esc(id)}</span>`;

  let placed = [];
  function draw({ X, Y, layout, map }) {
    const scroll = map.parentElement;
    if (!overlay) {
      scroll.style.position = "relative";
      overlay = document.createElement("div");
      overlay.id = "ctcOverlay";
      scroll.appendChild(overlay);
      overlay.addEventListener("click", onClick);
    }
    overlay.style.left = map.offsetLeft + "px";
    overlay.style.top = map.offsetTop + "px";
    const key = `${X(0)},${Y(0)},${X(10)},${Y(10)}`;
    if (key !== last.key) {
      last.key = key;
      placed = buttons(X, Y, layout);
      overlay.innerHTML = placed.map((b, i) => `<button class="rb ${kindOf(b.st, b.id)} ${dirOf(b.st, b.id)}${b.id.includes("+") ? " combo" : ""}" data-i="${i}"
        style="left:${b.left}px;top:${b.top}px" title="${esc(titleOf(b.id))}">${lab(b.id)}</button>`).join("");
    }
    paint();
  }

  function paint() {
    if (!overlay) return;
    overlay.classList.toggle("armed", cancelArmed);
    overlay.querySelectorAll(".rb").forEach((el) => {
      const b = placed[+el.dataset.i];
      const s = statusOf(b.st, b.id);
      // 駅扱いの駅（信号制御盤で扱い中）は押せない見た目（lock）。人間卒業モードがまだ動いていない駅は薄く（dim）
      const g = (state[b.st] && state[b.st].graduate) || {};
      const lock = panelLocal(state[b.st]), dim = !lock && !usable(b.st);
      // 切替中: 自動進路構成が取って残っている進路のボタンは、縁を青く（どれが通り終わるのを待っているか分かるように）
      const left = !lock && g.switching && (g.left || []).some((n) => b.id.split("+").includes(n));
      const cls = `rb ${kindOf(b.st, b.id)} ${dirOf(b.st, b.id)}${b.id.includes("+") ? " combo" : ""} ${s.cls}${lock ? " lock" : dim ? " dim" : ""}${left ? " autoleft" : ""}`;
      const tip = lock ? `${(data[b.st] && data[b.st].name) || b.st}は信号制御盤で扱っています（駅扱い）`
        : g.switching ? `${(data[b.st] && data[b.st].name) || b.st}は切替中です。自動進路構成が取った進路（${(g.left || []).join("・") || "なし"}）を列車が通り終わると押せます` : titleOf(b.id);
      if (el.title !== tip) el.title = tip;
      if (el.className !== cls) el.className = cls;
      // 接近鎖錠の時素で解ける途中は、名前の代わりに残りの秒を出す（ボタンが小さいので。どの進路かは点滅で分かる）
      const html = s.sec != null ? `<span>${s.sec}秒</span>` : lab(b.id);
      if (el.innerHTML !== html) el.innerHTML = html;
    });
  }
  setInterval(paint, 500);   // 時素の秒を進める

  async function onClick(ev) {
    const el = ev.target.closest(".rb");
    if (!el) return;
    const b = placed[+el.dataset.i];
    if (panelLocal(state[b.st])) { toast(`${(data[b.st] && data[b.st].name) || b.st}は駅扱いで、信号制御盤で扱っています。この画面からは扱えません`); return; }
    const gs = (state[b.st] && state[b.st].graduate) || {};
    if (gs.switching && !cancelArmed) { toast(`${(data[b.st] && data[b.st].name) || b.st}は切替中です。自動進路構成が取った進路（${(gs.left || []).join("・")}）を列車が通り終わるまで待ってください`); return; }
    if (cancelArmed) {
      cancelArmed = false; showBar(); paint();
      await send(b.st, "cancel", b.id);
      return;
    }
    const s = statusOf(b.st, b.id);
    if (s.cls.includes("set") && !s.cls.includes("rel") || s.cls.includes("wait")) { toast(`${b.id} は取ってあります。取り消すときは「取消」を押してから`); return; }
    await send(b.st, "take", b.id);
  }

  // ---- 初めに: 置き場と盤の駅データを読む ----
  const ready = (async () => {
    conf = await (await fetch("ctc-layout.json", { cache: "no-store" })).json();
    section = conf.sections[SECTION];
    if (!section) throw new Error(`人間卒業モードの区間 ${SECTION} はありません`);
    await Promise.all(section.stations.map(async (st) => { data[st] = await (await fetch(`/api/relay/${encodeURIComponent(st)}/station`, { cache: "no-store" })).json(); }));
    if (document.readyState === "loading") await new Promise((r) => document.addEventListener("DOMContentLoaded", r));
    buildHeader();
    listen(section.stations);
    showBar();
  })();
  ready.catch((e) => { const er = $("error"); if (er) er.textContent = e.message; });

  // ---- 仮の在線（&demo=1）: 混んだときの見た目を確かめるため、ctc-layout.json の demo の列車がいることにして描く ----
  // 画面の中だけで、サーバーには何も送らない。本当にいる列車と同じ列番は足さない
  const DEMO = new URLSearchParams(location.search).get("demo") === "1";
  function fake(s) {
    if (!DEMO || !conf || !conf.demo || !s || !s.tid) return s;
    const have = new Set(s.tid.trains.map((t) => t.train));
    const add = section.stations.flatMap((st) => conf.demo[st] || [])
      .filter(([train]) => !have.has(train))
      .map(([train, circuits, delay]) => ({ train, circuits: [].concat(circuits), recent: [], delay: delay || 0 }));
    return { ...s, tid: { ...s.tid, trains: s.tid.trains.concat(add) } };
  }

  window.GokkoCtc = { on: true, prepare, draw, fake, labelAt };
})();
