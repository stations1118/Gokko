// 内線電話機の描画（固定電話・携帯電話）。extphone.js から読み込む。
// ・画像（desk-open / desk-close / keitai-open / keitai-close）の上に、座標表 phonekeys.json の位置で液晶・ランプ・透明なキーを置く。
//   中の要素は画像の画素の座標で置き、全体を縮小・拡大する
// ・DOM は初めに1回だけ作り、状態が変わったら文字・クラスだけを変える（作り直すと、押している間のキーを取りこぼす）
// ・URL に ?keys=1 を付けると、キーの当たり判定の枠を出す（位置の確認用）
// 使い方: const face = GokkoPhoneFace.create(el, "desk" | "keitai", 基準の URL, (キーの名前) => …); face.update(model)
(() => {
  const DESK_WIDTH = 440; // 固定電話の標準の表示幅
  const mmss = (sec) => `${String(Math.floor(sec / 60)).padStart(2, "0")}:${String(sec % 60).padStart(2, "0")}`;
  const clock = () => new Date().toLocaleTimeString("ja-JP", { hour: "2-digit", minute: "2-digit" });

  const CSS = `
  .pf { position: relative; margin: 0 auto; overflow: hidden; font-family: "BIZ UDGothic", "Meiryo", system-ui, sans-serif; line-height: 1.2; text-align: left;
        user-select: none; -webkit-user-select: none; -webkit-touch-callout: none; touch-action: manipulation; }
  .pf-in { position: absolute; left: 0; top: 0; transform-origin: 0 0; }
  .pf-in > img { position: absolute; left: 0; top: 0; width: 100%; height: 100%; pointer-events: none; }
  .pf .pf-off { visibility: hidden; }
  .pf button { position: absolute; margin: 0; padding: 0; border: 0; background: transparent; font: inherit; color: inherit; cursor: pointer; border-radius: 4px;
               -webkit-tap-highlight-color: transparent; touch-action: manipulation; min-width: 0; min-height: 0; box-shadow: none; letter-spacing: normal; }
  .pf button.pf-round { border-radius: 50%; }
  .pf button.pf-key:active, .pf button.pf-key.pf-down { background: rgba(0,0,0,.18); }
  .pf.pf-keys button { outline: 1px solid rgba(255,0,0,.8); background: rgba(255,0,0,.22); }
  .pf div, .pf span { box-sizing: border-box; }
  .pf-box { position: absolute; overflow: hidden; }
  .pf-t { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .pf .pf-blink { animation: pf-blink 1s steps(2, start) infinite; }
  @keyframes pf-blink { 50% { opacity: .15; } }

  /* ランプ */
  .pf-led { position: absolute; border-radius: 2px; pointer-events: none; }
  .pf-led.pf-g { background: #27c45a; box-shadow: 0 0 5px #27c45a; }
  .pf-led.pf-r { background: #f0342a; box-shadow: 0 0 5px #f0342a; }
  .pf-led.pf-a { background: #ffa114; box-shadow: 0 0 8px #ffa114; }
  .pf-led.pf-blink { animation-duration: .5s; }

  /* 固定電話の液晶（323×119） */
  .pf-lcd { color: #0c100b; }
  .pf-lcd .pf-t { position: absolute; left: 6px; right: 6px; }
  .pf-lcd .pf-st { top: 1px; height: 20px; line-height: 20px; font-size: 17px; }
  .pf-lcd .pf-tm { position: absolute; right: 6px; top: 1px; line-height: 20px; font-size: 18px; font-weight: bold; }
  .pf-lcd .pf-num { top: 20px; height: 34px; line-height: 34px; font-size: 32px; font-weight: bold; letter-spacing: .06em; }
  .pf-lcd .pf-main { top: 53px; height: 23px; line-height: 23px; font-size: 20px; font-weight: bold; }
  .pf-lcd .pf-sub { top: 76px; height: 21px; line-height: 21px; font-size: 18px; }
  .pf-lcd .pf-row { left: 0; right: 0; height: 25px; line-height: 25px; padding: 0 6px; font-size: 19px; }
  .pf-lcd .pf-row.pf-sel { background: #16200f; color: #c3ccbc; }
  .pf-lcd .pf-row.pf-dim { opacity: .55; }
  .pf-lcd button.pf-sk { bottom: 0; height: 21px; line-height: 19px; width: 70px; font-size: 16px; font-weight: bold; text-align: center; white-space: nowrap; border: 1px solid #0c100b; border-radius: 3px; }
  .pf-lcd button.pf-sk:empty { visibility: hidden; }
  .pf-veil { position: absolute; inset: 0; pointer-events: none; }

  /* 固定電話のショートカットの名前 */
  .pf-name { position: absolute; display: flex; align-items: center; justify-content: center; overflow: hidden; text-align: center; white-space: pre; line-height: 13px; color: #14233f; letter-spacing: -.3px; border-radius: 2px; }
  .pf-name:not(:empty) { background: #fbfbfb; }
  .pf-name.pf-none { color: #8b909a; }

  /* 携帯電話の液晶（139×236） */
  .pf-scr { background: #eef3fa; color: #10213f; font-size: 11px; }
  .pf-bar { position: absolute; left: 0; right: 0; top: 0; height: 16px; display: flex; align-items: center; justify-content: space-between; gap: 4px; padding: 0 4px; background: #24437a; color: #fff; font-size: 10px; }
  .pf-bar span { white-space: nowrap; overflow: hidden; }
  .pf-kmain { position: absolute; left: 0; right: 0; top: 16px; bottom: 18px; display: flex; flex-direction: column; justify-content: center; text-align: center; padding: 0 3px; overflow: hidden; }
  .pf-kmain div { min-height: 0; overflow-wrap: anywhere; }
  .pf-kmain div:empty { display: none; }
  .pf-kmain .pf-head { font-size: 12px; font-weight: bold; }
  .pf-kmain .pf-big { font-size: 24px; font-weight: bold; line-height: 30px; }
  .pf-kmain .pf-peer { font-size: 12px; }
  .pf-kmain .pf-info { font-size: 11px; color: #3c5379; }
  .pf-kmain .pf-note { margin-top: 8px; font-size: 11px; font-weight: bold; }
  .pf-kmain .pf-msg { margin-top: 6px; font-size: 10px; color: #a3261c; }
  .pf-list { position: absolute; left: 0; right: 0; top: 16px; bottom: 18px; overflow: hidden; }
  .pf-list .pf-title { height: 20px; line-height: 20px; padding: 0 4px; font-size: 11px; font-weight: bold; border-bottom: 1px solid #24437a; }
  .pf-list button.pf-row { position: static; display: flex; gap: 4px; align-items: center; width: 100%; height: 20px; padding: 0 4px; border-radius: 0; font-size: 11px; white-space: nowrap; text-align: left; }
  .pf-list .pf-row .pf-mk { flex: none; font-size: 10px; }
  .pf-list .pf-row .pf-nm { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; }
  .pf-list .pf-row .pf-sb { flex: none; font-size: 10px; }
  .pf-list button.pf-row.pf-dim { color: #8290a8; }
  .pf-list button.pf-row.pf-sel { background: #24437a; color: #fff; }
  .pf-list .pf-empty { padding: 6px 4px; }
  .pf-list .pf-empty:empty { display: none; }
  .pf-soft { position: absolute; left: 0; right: 0; bottom: 0; height: 18px; background: #24437a; }
  .pf-soft button { top: 0; height: 18px; width: 46px; color: #fff; font-size: 10px; text-align: center; white-space: nowrap; }

  /* 携帯電話のキーの字（画像のキーは無地） */
  .pf-cap { position: absolute; display: flex; align-items: center; justify-content: center; gap: 3px; color: #f0f4fa; white-space: nowrap; pointer-events: none; }
  .pf-cap b { font-size: 13px; line-height: 1; }
  .pf-cap i { display: flex; flex-direction: column; font-style: normal; font-size: 6px; line-height: 7px; min-width: 17px; }
  .pf-cap u { text-decoration: none; font-size: 8px; }
  .pf-cap u.pf-tiny { font-size: 6.5px; letter-spacing: -.5px; }
  .pf-vsub { pointer-events: none; display: flex; justify-content: center; align-items: center; writing-mode: vertical-rl; color: #dbe8ff; font-size: 13px; white-space: nowrap; }
  .pf-vsub span { max-height: 100%; overflow: hidden; text-overflow: ellipsis; }`;

  let cssAdded = false;
  function addCss() {
    if (cssAdded) return;
    cssAdded = true;
    const s = document.createElement("style"); s.textContent = CSS; document.head.appendChild(s);
  }

  let tablePromise = null;
  function loadTable(base) {
    if (!tablePromise) {
      tablePromise = fetch(new URL("phonekeys.json", base)).then((r) => { if (!r.ok) throw new Error("読み込めません: phonekeys.json"); return r.json(); })
        .catch((e) => { tablePromise = null; throw e; });
    }
    return tablePromise;
  }

  // ---- DOM の部品（変わったときだけ書き換える） ----
  function make(parent, tag, cls, rect) {
    const e = document.createElement(tag);
    if (cls) e.className = cls;
    if (rect) Object.assign(e.style, { left: rect[0] + "px", top: rect[1] + "px", width: rect[2] + "px", height: rect[3] + "px" });
    parent.appendChild(e);
    return e;
  }
  const setText = (e, t) => { t = String(t ?? ""); if (e.textContent !== t) e.textContent = t; };
  const setClass = (e, name, on) => { if (e.classList.contains(name) !== !!on) e.classList.toggle(name, !!on); };
  const setAttr = (e, name, v) => { if (e.getAttribute(name) !== v) e.setAttribute(name, v); };
  const setStyle = (e, name, v) => { if (e.style[name] !== v) e.style[name] = v; };

  // 押した瞬間（pointerdown）に動かす。キーボードで押したとき（click の detail が 0）も動かす
  function onPress(button, fn) {
    button.type = "button";
    button.addEventListener("pointerdown", (e) => { if (e.button > 0) return; e.preventDefault(); button.classList.add("pf-down"); fn(); });
    for (const type of ["pointerup", "pointerleave", "pointercancel"]) button.addEventListener(type, () => button.classList.remove("pf-down"));
    button.addEventListener("click", (e) => { if (e.detail === 0) fn(); });
  }

  function keyButton(parent, name, rect, round, label, press) {
    const b = make(parent, "button", "pf-key" + (round ? " pf-round" : ""), rect);
    b.setAttribute("aria-label", label);
    onPress(b, () => press(name));
    return b;
  }

  // 画像と全体の拡大。scale() は表示の倍率を返す
  function frame(el, t, base) {
    const root = document.createElement("div");
    root.className = "pf" + (new URLSearchParams(location.search).get("keys") === "1" ? " pf-keys" : "");
    const inner = make(root, "div", "pf-in", [0, 0, t.size[0], t.size[1]]);
    const img = (file) => { const i = make(inner, "img", "pf-off"); i.alt = ""; i.draggable = false; i.src = new URL(file, base).href; return i; };
    const openImg = img(t.open), closeImg = img(t.close);
    el.replaceChildren(root);
    return {
      root, inner,
      setOpen(open) { setClass(openImg, "pf-off", !open); setClass(closeImg, "pf-off", open); },
      setScale(s) {
        setStyle(root, "width", t.view[2] * s + "px");
        setStyle(root, "height", t.view[3] * s + "px");
        setStyle(inner, "transform", `scale(${s}) translate(${-t.view[0]}px, ${-t.view[1]}px)`);
      }
    };
  }

  // ---- 固定電話 ----
  const DESK_KEYS = {
    voldown: "受話音量を下げる", volup: "受話音量を上げる", book: "電話帳", redial: "再呼", mute: "ミュート", flash: "フック", intercom: "内線",
    up: "上", down: "下", menu: "メニュー", right: "電話帳を開く", center: "決定", transfer: "転送", speaker: "スピーカー", hold: "保留"
  };

  // 1行に入れば1行、入らなければ2行（空白で分ける。なければ字数で分ける）。長いときは字を小さくする
  const width = (s) => [...s].reduce((n, c) => n + (c.charCodeAt(0) < 128 ? 0.56 : 1), 0);
  function nameLines(label) {
    if (width(label) <= 3.5) return [label];
    const i = label.indexOf(" ");
    if (i > 0) return [label.slice(0, i), label.slice(i + 1)];
    if (width(label) <= 4) return [label];
    const m = label.match(/^(.+?)(駅長室|信号扱所|信号場|事務室|詰所|改札|駅)$/); // 名前と種類で分ける
    if (m && width(m[1]) <= 4) return [m[1], m[2]];
    const chars = [...label], half = Math.ceil(chars.length / 2);
    return [chars.slice(0, half).join(""), chars.slice(half).join("")];
  }

  function deskFace(el, t, base, press) {
    const f = frame(el, t, base);
    const inner = f.inner;
    const lamp = make(inner, "div", "pf-led", t.lamp);
    const handset = keyButton(inner, "handset", t.handset, false, "受話器", press);
    handset.title = "受話器";
    handset.style.borderRadius = "60px";
    t.soft.forEach((r, i) => keyButton(inner, "soft" + i, r, false, "ソフトキー" + (i + 1), press));
    for (const [name, label] of Object.entries(DESK_KEYS)) keyButton(inner, name, t.keys[name], t.round.includes(name), label, press);
    for (const name of ["1", "2", "3", "4", "5", "6", "7", "8", "9", "*", "0", "#"]) keyButton(inner, name, t.keys[name], t.round.includes(name), name, press);

    const g = t.lines, cells = [];
    for (let i = 0; i < g.x.length * g.y.length; i++) {
      const x = g.x[i % g.x.length], y = g.y[Math.floor(i / g.x.length)];
      const name = make(inner, "div", "pf-name", [x + 1, y, g.w - 2, g.label]);
      const led = make(inner, "div", "pf-led", [x + 1, y + g.label + 1, g.led, g.bar[1]]);
      const button = keyButton(inner, "line" + i, [x, y, g.w, g.label + g.bar[1] + 2], false, "ショートカット", press);
      cells.push({ name, led, button });
    }

    const lcd = make(inner, "div", "pf-box pf-lcd", t.lcd);
    const status = make(lcd, "div", "pf-t pf-st"), time = make(lcd, "div", "pf-tm"), num = make(lcd, "div", "pf-t pf-num");
    const main = make(lcd, "div", "pf-t pf-main"), sub = make(lcd, "div", "pf-t pf-sub");
    const rows = [0, 1, 2].map((i) => { const r = make(lcd, "div", "pf-t pf-row"); r.style.top = 21 + i * 25 + "px"; return r; });
    // ソフトキーの名前は、下のキーの真上
    const softs = t.soft.map((r, i) => {
      const b = make(lcd, "button", "pf-sk pf-key");
      b.style.left = r[0] + r[2] / 2 - t.lcd[0] - 35 + "px";
      onPress(b, () => press("soft" + i));
      return b;
    });
    const veil = make(lcd, "div", "pf-veil");

    // 長い文は字を小さくして収める
    function fit(e, text, size) {
      setText(e, text);
      setStyle(e, "fontSize", Math.max(13, Math.min(size, Math.floor(310 / Math.max(1, width(text))))) + "px");
      setAttr(e, "title", text);
    }

    function update(m) {
      const { state, act, inc, held, nearby, intercom, list } = m;
      f.setScale(DESK_WIDTH / t.view[2]);
      f.setOpen(m.lift === "hand");

      // 上のランプ: 自分の着信は赤の点滅、同じ場所の着信は橙
      const ring = m.settings.lamp && !!inc, near = m.settings.lamp && !inc && nearby.length > 0;
      setClass(lamp, "pf-r", ring); setClass(lamp, "pf-blink", ring); setClass(lamp, "pf-a", near);

      const ringing = new Set(m.calls.filter((c) => c.status === "incoming").map((c) => c.peerNumber).concat(nearby.map((n) => n.number)));
      const talking = new Set(m.calls.filter((c) => c.status !== "incoming").map((c) => c.peerNumber));
      cells.forEach((cell, i) => {
        const paging = i === 23 && !!state && state.kind === "dispatcher";
        const s = i === 23 ? null : m.shortcuts[i];
        const d = s && m.directory.find((x) => x.number === s.number);
        const label = paging ? "一斉" : s ? s.label : "";
        const lines = label ? nameLines(label) : [];
        setText(cell.name, lines.join("\n"));
        const widest = Math.max(1, ...lines.map(width));
        setStyle(cell.name, "fontSize", Math.max(9, Math.min(lines.length > 1 ? 13 : 15, Math.floor(52 / widest * 10) / 10)) + "px");
        setClass(cell.name, "pf-none", !!s && !(d && d.present));
        const blink = !!s && ringing.has(s.number), red = blink || (!!s && talking.has(s.number)) || (paging && !!act && act.isPage);
        setClass(cell.led, "pf-r", red); setClass(cell.led, "pf-blink", blink); setClass(cell.led, "pf-g", !red && !!d && d.present);
        const title = paging ? "全駅を一斉に呼び出す" : !s ? "" : `${(d && d.label) || s.label}（${s.number}）${d && d.present ? "" : " 出られる人がいません"}`;
        setAttr(cell.button, "title", title);
        setAttr(cell.button, "aria-label", title || "ショートカット");
        setClass(cell.button, "pf-off", !label);
      });

      softs.forEach((b, i) => setText(b, m.softs[i] || ""));
      setStyle(veil, "background", m.settings.bright > 0 ? `rgba(255,255,255,${m.settings.bright * 0.14})` : m.settings.bright < 0 ? `rgba(0,0,0,${-m.settings.bright * 0.12})` : "transparent");

      for (const e of [num, main, sub]) setClass(e, "pf-off", !!list);
      for (const r of rows) setClass(r, "pf-off", !list);
      if (list) {
        setText(status, list.items.length ? `${list.title}　${list.index + 1}/${list.items.length}` : list.title);
        setText(time, clock());
        const start = Math.max(0, Math.min(list.index - 1, list.items.length - rows.length));
        rows.forEach((r, i) => {
          const item = list.items[start + i];
          fit(r, item ? `${item.mark ? item.mark + " " : ""}${item.text}${item.sub ? "　" + item.sub : ""}` : i === 0 && !list.items.length ? list.empty : "", 19);
          setClass(r, "pf-sel", !!item && start + i === list.index);
          setClass(r, "pf-dim", !!item && !!item.off);
        });
        return;
      }

      const sending = !!act && act.status === "talking" && !m.muted;
      setText(status, [sending ? "● 送話中" : act && m.muted ? "消音" : "", m.lift === "spk" ? "スピーカー" : "", !act && m.muted ? "消音" : "",
        held.length ? "保留" : "", m.transferArmed ? "転送" : ""].filter(Boolean).join("　"));
      setText(time, act && act.status === "talking" ? mmss(act.seconds) : clock());
      const cur = act || inc || held[0];
      setText(num, m.buffer || (cur && cur.peerNumber) || "");

      let big = "", note = "", blink = false;
      if (!state || !state.kind) {
        big = state ? "使えません" : m.closed ? "未接続" : "";
        note = m.message || (state && state.reason) || "";
      } else if (state.kind === "replaced") { big = "切れました"; note = state.reason; }
      else {
        if (!state.canUse) big = state.reason;
        else if (m.transferArmed) big = "転送先の番号";
        else if (inc && !act) { big = `${inc.isPage ? "一斉呼出" : "着信"}　${inc.peer}${inc.transferredBy ? `（${inc.transferredBy}から転送）` : ""}`; blink = true; }
        else if (act && act.status === "outgoing") big = `${act.isPage ? "一斉呼出中" : "呼出中"}　${act.peer}`;
        else if (act) big = `${act.isIntercom ? "内線" : act.isPage ? "一斉" : "通話中"}　${act.peer}${act.peerHeld ? "（相手が保留中）" : ""}`;
        else if (held.length) big = `保留中　${held[0].peer}`;
        else if (nearby.length) big = nearby[0].peer;
        note = m.message
          || (nearby.length ? `${nearby[0].label}　着信　［転送］で応答` : "")
          || (intercom ? (intercom.answered ? "内線　通話中" : `内線　${intercom.caller}`) : "")
          || (inc && act ? `着信　${inc.peer}` : "")
          || (held.length && (act || inc) ? `保留 ${held.length}件` : "")
          || `${state.label}${state.number ? `　内線 ${state.number}` : ""}`;
      }
      fit(main, big, 20);
      setClass(main, "pf-blink", blink);
      fit(sub, note, 18);
    }
    return { update };
  }

  // ---- 携帯電話 ----
  const KEITAI_KEYS = {
    menu: "メニュー", book: "電話帳", hold: "保留", history: "履歴", up: "上", down: "下", left: "左", right: "右", center: "決定",
    call: "発信", clear: "クリア", end: "終話", f1: "Ⅰ", f2: "Ⅱ", f3: "Ⅲ"
  };

  function keitaiFace(el, t, base, press) {
    const f = frame(el, t, base);
    const inner = f.inner;
    const opened = make(inner, "div"), shut = make(inner, "div");

    // 開いた状態: キーの字、透明なキー、液晶
    for (const [name, label] of Object.entries(t.labels || {})) {
      const cap = make(opened, "div", "pf-cap", t.keys[name]);
      if (t.colors && t.colors[name]) cap.style.color = t.colors[name];
      if (label.length === 1) make(cap, "u", label[0].length > 3 ? "pf-tiny" : "").textContent = label[0];
      else {
        make(cap, "b").textContent = label[0];
        const small = make(cap, "i");
        for (const s of label.slice(1)) make(small, "span").textContent = s;
      }
    }
    for (const [name, rect] of Object.entries(t.keys)) {
      keyButton(opened, name, rect, t.round.includes(name), KEITAI_KEYS[name] || name, press);
    }

    const scr = make(opened, "div", "pf-box pf-scr", t.lcd);
    const bar = make(scr, "div", "pf-bar");
    const ant = make(bar, "span"), who = make(bar, "span"), time = make(bar, "span");
    const main = make(scr, "div", "pf-kmain");
    const part = {};
    for (const name of ["head", "big", "peer", "info", "note", "msg"]) part[name] = make(main, "div", "pf-" + name);
    const listBox = make(scr, "div", "pf-list");
    const title = make(listBox, "div", "pf-title pf-t");
    const empty = make(listBox, "div", "pf-empty");
    const rows = [];
    let start = 0;
    for (let i = 0; i < 9; i++) {
      const b = make(listBox, "button", "pf-row");
      // 行は、押して離したときに選ぶ
      b.type = "button";
      b.addEventListener("click", () => press("row" + (start + i)));
      rows.push({ b, mark: make(b, "span", "pf-mk"), name: make(b, "span", "pf-nm"), sub: make(b, "span", "pf-sb") });
    }
    const soft = make(scr, "div", "pf-soft");
    const softs = [0, 1, 2].map((i) => {
      const b = make(soft, "button", "pf-key");
      b.style.left = [1, 46.5, 92][i] + "px";
      onPress(b, () => press("soft" + i));
      return b;
    });

    // 選んでいる行の名前が欄に入らなければ、1秒たってから横に送る
    let scrolled = null;
    function scrollName(e, key) {
      if (scrolled && scrolled.e === e && scrolled.key === key) return;
      if (scrolled) { scrolled.run && scrolled.run.cancel(); scrolled.e.style.textOverflow = ""; }
      scrolled = e && { e, key, run: null };
      const over = e ? e.scrollWidth - e.clientWidth : 0;
      if (over <= 0) return;
      const move = over / 25 * 1000, total = 1000 + move + 1500, shift = `-${over + 2}px`;
      e.style.textOverflow = "clip";
      scrolled.run = e.animate([{ textIndent: "0px" }, { textIndent: "0px", offset: 1000 / total }, { textIndent: shift, offset: (1000 + move) / total }, { textIndent: shift }],
        { duration: total, iterations: Infinity });
    }

    // 閉じた状態: 本体、サブ液晶、ランプ
    const body = keyButton(shut, "body", t.body, false, "携帯電話を開く", press);
    body.style.borderRadius = "14px";
    const sub = make(shut, "div", "pf-box pf-vsub", t.sub);
    const subText = make(sub, "span");
    const lamp = make(shut, "div", "pf-led", t.lamp);
    lamp.style.borderRadius = "50%";

    function update(m) {
      const { state, act, inc, held, nearby, intercom, list } = m;
      // 上にあるもの（ページの帯など）を除いた、画面の高さに収める
      const top = Math.min(120, Math.max(0, el.getBoundingClientRect().top + scrollY));
      f.setScale(Math.min(2, Math.max(1.05, (innerHeight - top - 40) / t.view[3])));
      f.setOpen(m.open);
      setClass(opened, "pf-off", !m.open);
      setClass(shut, "pf-off", m.open);

      if (!m.open) {
        const usable = !!state && !!state.kind && state.kind !== "replaced";
        setText(subText, inc ? `着信 ${inc.peer}` : nearby.length ? `${nearby[0].label} 着信` : intercom ? (intercom.answered ? "内線 通話中" : `内線 ${intercom.caller}`) : usable ? clock() : "圏外");
        setStyle(subText, "fontSize", Math.max(10, Math.min(13, Math.floor(108 / Math.max(1, width(subText.textContent))))) + "px");
        setClass(lamp, "pf-r", !!inc); setClass(lamp, "pf-blink", !!inc); setClass(lamp, "pf-a", !inc && nearby.length > 0);
        return;
      }

      const online = !!state && !!state.kind && state.kind !== "replaced";
      setText(ant, online ? "▂▄▆█" : "圏外");
      setText(who, online ? state.label.split(" ").pop() : "");
      setText(time, clock());
      softs.forEach((b, i) => setText(b, m.softs[i] || ""));

      setClass(main, "pf-off", !!list);
      setClass(listBox, "pf-off", !list);
      if (list) {
        setText(title, list.title);
        setText(empty, list.items.length ? "" : list.empty);
        start = Math.max(0, Math.min(list.index - 4, list.items.length - rows.length));
        rows.forEach((r, i) => {
          const item = list.items[start + i];
          setClass(r.b, "pf-off", !item);
          if (!item) return;
          setText(r.mark, item.mark || "");
          setText(r.name, item.text);
          setText(r.sub, item.sub || "");
          setClass(r.b, "pf-sel", start + i === list.index);
          setClass(r.b, "pf-dim", !!item.off);
          setAttr(r.b, "title", item.text);
        });
        const sel = list.items[list.index];
        scrollName(sel ? rows[list.index - start].name : null, sel ? `${list.title} ${list.index} ${sel.text}` : "");
        return;
      }
      scrollName(null, "");

      const v = { head: "", big: "", peer: "", info: "", note: "", msg: m.message };
      let blink = false;
      const near = nearby.length ? `${nearby[0].label}　着信\n${nearby[0].peer}\n［転送］で応答` : "";
      const naisen = intercom ? (intercom.answered ? "内線　通話中" : `内線　${intercom.caller}`) : "";
      if (!state || !state.kind) { v.head = state ? "使えません" : m.closed ? "未接続" : ""; v.peer = (state && state.reason) || ""; }
      else if (state.kind === "replaced") { v.head = "切れました"; v.peer = state.reason; }
      else if (!state.canUse) v.peer = state.reason;
      else if (inc && !act) {
        v.head = inc.isPage ? "一斉呼出" : "着信"; v.peer = inc.peer; v.info = inc.peerNumber; blink = true;
        v.note = inc.transferredBy ? `${inc.transferredBy}から転送` : "";
      } else if (act) {
        const sending = act.status === "talking" && !m.muted;
        v.head = act.status === "outgoing" ? "呼出中" : act.isIntercom ? "内線" : act.isPage ? "一斉" : "通話中";
        v.big = act.status === "talking" ? mmss(act.seconds) : "";
        v.peer = act.peer + (act.peerHeld ? "（相手が保留中）" : "");
        v.info = [act.peerNumber, sending ? "● 送話中" : m.muted ? "消音" : ""].filter(Boolean).join("\n");
        v.note = m.transferArmed ? `転送先\n${m.buffer}` : m.buffer || (inc ? `着信　${inc.peer}` : near);
      } else if (m.buffer) { v.head = "番号入力"; v.big = m.buffer; v.note = near || naisen; }
      else if (m.ended && !near && !naisen) { v.head = "通話終了"; v.big = mmss(m.ended.seconds); }
      else if (held.length) { v.head = "保留中"; v.peer = held[0].peer; v.note = near || naisen; }
      else {
        const d = new Date();
        v.big = clock();
        v.peer = `${d.getMonth() + 1}月${d.getDate()}日（${"日月火水木金土"[d.getDay()]}）`;
        v.info = state.number ? `内線 ${state.number}` : "";
        v.note = near || naisen;
      }
      for (const name of Object.keys(part)) { setText(part[name], v[name]); setStyle(part[name], "whiteSpace", "pre-line"); }
      setStyle(part.big, "fontSize", v.big.length > 8 ? "17px" : "");
      setClass(part.head, "pf-blink", blink);
    }
    return { update };
  }

  function create(el, skin, base, press) {
    addCss();
    let inner = null, last = null;
    loadTable(base).then((table) => {
      inner = skin === "keitai" ? keitaiFace(el, table.keitai, base, press) : deskFace(el, table.desk, base, press);
      if (last) inner.update(last);
    }).catch((e) => { el.textContent = e.message; });
    return { update(m) { last = m; if (inner) inner.update(m); } };
  }

  window.GokkoPhoneFace = { create };
})();
