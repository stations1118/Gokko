// ダイヤグラムの◆の窓と、出発順序・走行順の編集（管理画面 admin.html と、司令用管理画面 diasettings.html で共通）。
// 使い方: GokkoDia.openPopup({ box, train, marker, diagram, act, onClose }) / GokkoDia.orderEditor({ el, act })
//         GokkoDia.trainEditor({ el, act })（列車別設定）
(() => {
  const TYPE_COLORS = { "普通": "var(--text)", "準急": "#1e6fd9", "区急": "#18a33a", "急行": "#f08a00", "快急": "#b04fd0", "特急": "#d62828", "回送": "#888" };

  function esc(s) { return Gokko.esc(s); }

  // 時刻はロープレ時刻で出す（gameclock.js。ロープレ時刻がなければ、この PC の時計のまま）
  function hhmm(ms, sec) {
    return GokkoClock.fmt(ms, sec);
  }

  const eta = (t) => (t ? hhmm(new Date(t).getTime(), true) : "--");

  // 手で決めた並びの出所と入れた時刻（サーバーの InstructionMark.View。だれが入れたかの ID は出さない）。
  // 入れた司令員が退勤しても並びは残るので、ほかの司令員にも見えるように出す
  const markText = (m) => (m ? `${m.label || ""} ${m.at ? hhmm(Date.parse(m.at), false) + "に入れた" : ""}`.trim() : "");
  const fixedText = (fixed, m) => (fixed ? "指定中" + (markText(m) ? "・" + markText(m) : "") : "自動・見込み順");

  // ---- 配置の決まり: 文字の長さ・件数・状態で、ボタンの位置を動かさない ----
  // .ft: 列の幅を決めた表（cols で幅を書く。0 は残り全部）。中の文字は改行せず、入らない分は「…」。.tall は2行ぶんの高さにそろえる
  // .one: 1行だけ。.two: 長い文は2行まで。どちらも、入らないときはマウスを乗せると全文を出す（tips）
  const cols = (...w) => `<colgroup>${w.map((x) => (x ? `<col style="width:${x}px">` : "<col>")).join("")}</colgroup>`;
  function tips(doc) {
    doc.addEventListener("mouseover", (ev) => {
      const el = ev.target.closest && ev.target.closest(".one, .two, .ft td, h2");
      if (!el || (el.title && !el.dataset.tip) || el.querySelector("button, select, input")) return;
      const cut = el.scrollWidth > el.clientWidth + 1 || el.scrollHeight > el.clientHeight + 1;
      if (cut) { el.title = el.innerText.trim(); el.dataset.tip = "1"; } else if (el.dataset.tip) { el.removeAttribute("title"); delete el.dataset.tip; }
    });
  }
  tips(document);

  // ---- 変わった所だけの描き直し（patch） ----
  // 欄の HTML を今の DOM と比べて、違う所だけを書き換える。スクロールの位置・フォーカス・開いているプルダウン・畳んだ <details> を保つため。
  // 要素は id と data-* で対応を取る（行には data-k を付ける）。data-* が違う要素は、書き換えずに作り直す（ほかの列車のボタンに変わらないように）。
  // 選んでいる途中のプルダウン・入力中の欄は触らず、次の描き直しに回す。ボタンを押している間は何もしない（押している途中のボタンを変えないように）
  const STATE_DATA = new Set(["on", "cut", "up", "down", "sup", "sdown", "tip"]); // 対応を取るときに見ない data-*（状態と、行の順番）
  const patched = new WeakMap(); // 欄 → 最後に入れた HTML（null は、次に必ず比べ直す）
  const chosen = new WeakMap(); // 選んだばかりのプルダウン → 選んだ値を残しておく時刻
  let pressed = null;
  document.addEventListener("pointerdown", (ev) => { pressed = ev.target.closest ? ev.target.closest("button, label, summary, a, input[type=checkbox], input[type=radio]") : null; }, true);
  const released = () => { pressed = null; };
  for (const type of ["click", "change", "pointercancel"]) window.addEventListener(type, released, true);
  window.addEventListener("blur", released);
  window.addEventListener("pointerup", () => setTimeout(released, 0), true); // click はこのあとに来る
  // 選んだ値がサーバーに断られることもあるので、次の描き直しで比べ直して今の値に戻す（指示の反映には1秒ほどかかるので、2秒は選んだ値を残す）。プルダウンは選び終わったらフォーカスを外す（外さないと、その欄が更新されない）
  document.addEventListener("change", (ev) => {
    for (let p = ev.target; p; p = p.parentElement) {
      if (!patched.has(p)) continue;
      patched.set(p, null);
      if (ev.target.tagName === "SELECT") {
        chosen.set(ev.target, performance.now() + 2000);
        if (ev.target.dataset.bs === undefined) ev.target.blur(); // 閉塞信号機は選ぶだけで何も送らないので、矢印キーで続けて選べるようにしておく
      }
      break;
    }
  }, true);

  const nodeKey = (n) => {
    let k = n.nodeName;
    if (n.nodeType !== 1) return k;
    if (n.id) k += "#" + n.id;
    for (const d in n.dataset) if (!STATE_DATA.has(d)) k += `|${d}=${n.dataset[d]}`;
    return k;
  };
  const isEditing = (n) => !!n && (n.tagName === "SELECT" || n.tagName === "TEXTAREA" || (n.tagName === "INPUT" && !["checkbox", "radio", "button"].includes(n.type)));

  function patch(el, html) {
    if (patched.get(el) === html || (pressed && el.contains(pressed))) return;
    const next = el.cloneNode(false);
    next.innerHTML = html;
    const active = el !== document.activeElement && el.contains(document.activeElement) ? document.activeElement : null;
    const ctx = { active, editing: isEditing(active) ? active : null, skipped: false };
    patchChildren(el, next, ctx);
    if (active && active.isConnected && document.activeElement !== active) active.focus({ preventScroll: true });
    patched.set(el, ctx.skipped ? null : html);
  }
  function patchChildren(old, next, ctx) {
    const free = new Map();
    for (const n of old.childNodes) { const k = nodeKey(n); if (free.has(k)) free.get(k).push(n); else free.set(k, [n]); }
    const plan = [...next.childNodes].map((n) => { const f = free.get(nodeKey(n)); return [n, f && f.length ? f.shift() : null]; });
    for (const rest of free.values()) for (const n of rest) n.remove();
    let cur = old.firstChild;
    for (const [n, m] of plan) {
      if (!m) { old.insertBefore(n, cur); continue; }
      // 並びが変わったとき: フォーカスのある行は動かさず、ほかの行を動かす（動かすとプルダウンが閉じる）
      if (m !== cur && ctx.active && m.contains(ctx.active)) while (cur !== m) { const c = cur; cur = cur.nextSibling; old.appendChild(c); }
      if (m === cur) cur = cur.nextSibling; else old.insertBefore(m, cur);
      patchNode(m, n, ctx);
    }
  }
  function patchNode(m, n, ctx) {
    if (m.nodeType !== 1) { if (m.nodeValue !== n.nodeValue) m.nodeValue = n.nodeValue; return; }
    if (m === ctx.editing || (chosen.get(m) > performance.now() && m.value !== n.value)) { ctx.skipped = true; return; }
    const tip = m.dataset.tip && !n.hasAttribute("title"); // tips が付けたツールチップ
    for (const a of [...m.attributes]) {
      if (n.hasAttribute(a.name) || (tip && (a.name === "title" || a.name === "data-tip")) || (a.name === "open" && m.tagName === "DETAILS")) continue;
      m.removeAttribute(a.name);
    }
    for (const a of n.attributes) if (m.getAttribute(a.name) !== a.value) m.setAttribute(a.name, a.value);
    const at = n.selectedIndex; // 増えた選択肢は n から m へ移るので、先に控える
    patchChildren(m, n, ctx);
    if (m.tagName === "SELECT") { if (m.selectedIndex !== at) m.selectedIndex = at; }
    else if (m.tagName === "INPUT") { if (m.checked !== n.checked) m.checked = n.checked; if (m.value !== n.value) m.value = n.value; }
  }
  patch.reset = (el) => { if (patched.has(el)) patched.set(el, null); }; // 次の描き直しで、同じ HTML でも今の DOM と比べ直す

  // ---- 列番 → 列車別設定 ----
  // 画面が linkTrains で開き方を渡したときだけ、走っている列車の列番をボタンにする（渡さない画面・走っていない列車は、ただの太字）
  let trainLink = null;
  function linkTrains(link) {
    trainLink = link; // { has(train), open(train, button) }
    document.addEventListener("click", (ev) => {
      const b = ev.target.closest && ev.target.closest("button[data-open-train]");
      if (b) link.open(b.dataset.openTrain, b);
    });
  }
  const trainTag = (train) => trainLink && trainLink.has(train)
    ? `<button type="button" class="tn" data-open-train="${esc(train)}" title="${esc(train)} の列車別設定を開く">${esc(train)}</button>` : `<b>${esc(train)}</b>`;

  // 列車別設定の配置。文字の長さ・状態でボタンの位置が動かないように、列の幅と行の高さを決めておく（駅名・番線・ボタンの文字は改行しない。長い状態は2行まで）
  const style = document.createElement("style");
  style.textContent = `
    .ft { table-layout: fixed; width: 100%; min-width: 620px; }
    .ft td, .ft th { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
    .ft td.wrap { white-space: normal; overflow-wrap: anywhere; }
    .ft.tall td { height: 42px; }
    .ft button { white-space: nowrap; }
    .one { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; min-width: 0; }
    .two { font-size: 12px; line-height: 17px; max-height: 34px; min-width: 0; white-space: normal; overflow: hidden; display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 2; }
    button.tn { padding: 0; border: 0; border-radius: 2px; background: none; color: inherit; font: inherit; font-weight: bold; line-height: inherit; text-decoration: underline dotted; text-underline-offset: 3px; }
    button.tn:hover { text-decoration-style: solid; }
    .row.fix { flex-wrap: nowrap; white-space: nowrap; }
    section:not([data-fit]) .row.fix { flex-wrap: wrap; }
    .dg-line { display: contents; }
    .dg-group { flex-wrap: wrap; }
    /* 縮小のない画面（管理画面）では、入りきらない表は欄の中で横に送る */
    section:not([data-fit]):has(.te, .ft, .sm, .sm-g, .mrBar) { overflow-x: auto; }
    .oe-cols { display: grid; grid-template-columns: minmax(0, 1fr); gap: 12px 16px; }
    .dl-wide .oe-cols, .wide .oe-cols { grid-template-columns: minmax(0, 1fr) minmax(0, 1fr); }
    .oe-col { min-width: 0; min-height: 312px; }
    .oe-col select[data-pick-col] { flex: 0 1 280px; min-width: 0; }
    .oe-top { display: grid; grid-template-columns: minmax(0, 1fr) 112px 100px; gap: 6px; align-items: center; margin: 4px 0; min-width: 0; }
    .oe-top button { padding: 4px 0; white-space: nowrap; }
    .oe-col .oe-list { height: 230px; overflow: auto; scrollbar-gutter: stable; }
    .oe-col.oe-sec .oe-list { height: 470px; }
    .oe-list select { width: 100%; padding: 4px 2px; }
    .oe-list .ft { min-width: 600px; } /* 縦のスクロールバーの分だけ狭い */
    .oe-list .ft td { height: 34px; padding: 2px 3px; }
    .oe-list td button[data-up], .oe-list td button[data-down], .oe-list td button[data-sup], .oe-list td button[data-sdown] { width: 32px; padding: 3px 0; }
    .oe-warn { color: #e07000; font-size: 12px; }
    .sm { display: grid; grid-template-columns: 1fr 1fr; gap: 6px 14px; min-width: 620px; }
    .sm-i { display: grid; grid-template-columns: 88px 96px minmax(0, 1fr); column-gap: 6px; align-items: center; height: 36px; white-space: nowrap; }
    .sm-g { display: grid; grid-template-columns: 220px 40px minmax(0, 1fr); column-gap: 8px; align-items: center; height: 36px; white-space: nowrap; min-width: 620px; }
    .te { min-width: 620px; }
    .te .te-pick { width: 360px; }
    .te .te-turn { min-height: 98px; margin: 6px 0 8px; }
    .te .te-turn select { width: 360px; }
    .te-head, .te-row { display: grid; grid-template-columns: 92px 100px 184px minmax(0, 1fr); column-gap: 8px; align-items: center; white-space: nowrap; border-bottom: 1px solid var(--line); }
    .te-head { padding: 3px 4px; color: var(--muted); }
    .te-row { grid-template-rows: 36px 34px; padding: 4px; }
    .te-row.te-one { grid-template-rows: 36px; } /* 進路を扱わない駅は、ボタンの段がない */
    .te-row > .te-name { font-weight: bold; }
    .te-row select { width: 100%; min-width: 0; }
    .te-row select.te-set { border-color: var(--accent); color: var(--accent); font-weight: bold; } /* 手で指定しているもの */
    .te-row select option { color: var(--text); font-weight: normal; }
    .te-row > .te-src { font-size: 12px; color: var(--muted); }
    .te-row > .te-status { font-size: 12px; line-height: 17px; max-height: 34px; white-space: normal; overflow: hidden; display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 2; }
    .te-row > .te-btns { grid-column: 2 / -1; display: grid; grid-template-columns: 88px 88px 80px 112px 116px; column-gap: 6px; align-items: center; }
    .te-btns button { padding: 4px 0; white-space: nowrap; }
  `;
  document.head.append(style);

  // ---- 出発順序（駅）・走行順（単線区間）の表。seq は列番の並び（▲▼で入れ替える） ----
  function stationOrderHtml(ord, seq) {
    const info = Object.fromEntries(ord.trains.map((t) => [t.train, t]));
    const rows = seq.map((tr, i) => {
      const t = info[tr] || {};
      const trackSel = t.changeable
        ? `<select data-track-train="${esc(tr)}" data-track-station="${esc(ord.station)}">
             ${t.options.map((o) => `<option value="${o}" ${o === t.track ? "selected" : ""}>${o}番線</option>`).join("")}
             <option value="">所定に戻す</option></select>`
        : `${t.track == null ? "通過" : t.track + "番線"}`;
      return `<tr data-k="${esc(tr)}">
        <td>${i + 1}</td>
        <td style="color:${TYPE_COLORS[t.type] || "inherit"}">${trainTag(tr)} ${esc(t.type || "")}</td>
        <td class="muted">${esc(t.direction || "")}・${esc(t.stop || "")}</td>
        <td>${trackSel}</td>
        <td class="muted">${eta(t.eta)}</td>
        <td title="発車時刻を手で決める（この30秒前まで出発を開通させません）">${t.departable || t.departAt
          ? `発 <input type="time" step="1" data-depart-train="${esc(tr)}" data-depart-station="${esc(ord.station)}" value="${t.departAt ? hhmm(Date.parse(t.departAt), true) : ""}" style="width:8em; padding:4px 2px">${
              t.departAt ? ` <button data-depart-clear="${esc(tr)}" data-depart-station="${esc(ord.station)}" title="発車時刻の指定を外す" style="padding:3px 6px">×</button>` : ""}` : ""}</td>
        <td><button data-up="${i}" ${i === 0 ? "disabled" : ""}>▲</button><button data-down="${i}" ${i === seq.length - 1 ? "disabled" : ""}>▼</button></td>
        <td class="oe-warn"${t.warning ? ` title="${esc(t.warning)}"` : ""}>${t.warning ? "⚠" : ""}</td></tr>`;
    }).join("");
    // 警告の文は、行の間にはさむと下の行がずれるので、表の下にまとめる
    const warns = seq.filter((tr) => (info[tr] || {}).warning).map((tr) => `<div class="oe-warn">⚠ ${esc(tr)}: ${esc(info[tr].warning)}</div>`).join("");
    return `${orderTop(`${ord.name}の出発順序`, `${fixedText(ord.fixedOrder, ord.orderBy)}${ord.loopTrack ? "、待避線 " + ord.loopTrack : ""}`, "order", seq.length, ord.fixedOrder)}
      <div class="oe-list">${seq.length === 0 ? `<div class="muted">この駅を通る列車がいません</div>`
        : `<table class="ft" style="font-size:12px">${cols(22, 112, 82, 92, 62, 0, 72, 22)}${rows}</table>${warns}`}</div>`;
  }

  // 順序の表の上の行（名前・決め方と、決定・自動に戻す）。本数でボタンが動かないように、表の上に置く
  const orderTop = (name, how, data, count, fixed) => `<div class="oe-top"><div class="one"><b>${esc(name)}</b> <span class="muted">（${esc(how)}）</span></div>
      <button data-${data}="set" class="primary" ${count < 2 ? "disabled" : ""}>この順で決定</button>
      <button data-${data}="clear" ${fixed ? "" : "disabled"}>自動に戻す</button></div>`;

  // 入力したロープレ時刻 → 実際の時刻（ISO。サーバーに送る）
  // near は、その◆の今の時刻（ISO か ms）。渡せば、いちばん近い日の時刻にする（今から12時間より先の列車では、今に近いほうだと前の日になる）
  function timeToIso(v, near) {
    const iso = GokkoClock.isoFromGame(v), at = near == null ? NaN : new Date(near).getTime();
    if (!iso || Number.isNaN(at)) return iso;
    const day = 86400000 / GokkoClock.speed(), t = new Date(iso).getTime();
    return new Date(t + Math.round((at - t) / day) * day).toISOString();
  }

  function sectionOrderHtml(sec, seq) {
    const info = Object.fromEntries(sec.trains.map((t) => [t.train, t]));
    const rows = seq.map((tr, i) => {
      const t = info[tr] || {};
      return `<tr data-k="${esc(tr)}">
        <td>${i + 1}</td>
        <td style="color:${TYPE_COLORS[t.type] || "inherit"}">${trainTag(tr)} ${esc(t.type || "")}</td>
        <td class="muted">${esc(t.direction || "")}・${esc(t.from || "")}から</td>
        <td class="muted">${eta(t.eta)}</td>
        <td><button data-sup="${i}" ${i === 0 ? "disabled" : ""}>▲</button><button data-sdown="${i}" ${i === seq.length - 1 ? "disabled" : ""}>▼</button></td>
      </tr>`;
    }).join("");
    return `${orderTop(`${sec.name}（単線）の走行順`, fixedText(sec.fixedOrder, sec.orderBy), "sorder", seq.length, sec.fixedOrder)}
      <div class="oe-list">${seq.length === 0 ? `<div class="muted">この区間を通る列車がいません</div>`
        : `<table class="ft" style="font-size:12px">${cols(22, 130, 0, 90, 72)}${rows}</table>`}</div>`;
  }

  const swap = (arr, i, j) => { [arr[i], arr[j]] = [arr[j], arr[i]]; };

  // その向き（"上り" / "下り"）の列車だけにした駅の出発順序（出発順序は上下別に持つ）
  const dirOrder = (o, d) => o && { ...o, name: `${o.name} ${d}`, direction: d,
    fixedOrder: d === "上り" ? o.fixedUp : o.fixedDown, orderBy: d === "上り" ? o.orderByUp : o.orderByDown,
    trains: o.trains.filter((t) => t.direction === d) };

  // 出発順序・走行順を送る。列車が互いに待つ並びなら、警告を出し、司令員がそれでも入れるときだけ入れる
  async function sendOrder(act, path, body, doc) {
    const r = await act("POST", path, body);
    if (r && r.needConfirm && await ask("それでもこの並びを入れますか？", r.message, doc)) await act("POST", path, { ...body, confirmed: true });
  }

  // 順序の表のボタン・番線の選択。処理したら true
  async function handleOrderEvent(ev, ctx) {
    const btn = ev.target.closest("button");
    if (btn) {
      if (btn.dataset.up || btn.dataset.down) {
        const i = Number(btn.dataset.up ?? btn.dataset.down);
        swap(ctx.seq, i, btn.dataset.up ? i - 1 : i + 1);
        ctx.redraw();
        return true;
      }
      if (btn.dataset.sup || btn.dataset.sdown) {
        const i = Number(btn.dataset.sup ?? btn.dataset.sdown);
        swap(ctx.sseq, i, btn.dataset.sup ? i - 1 : i + 1);
        ctx.redraw();
        return true;
      }
      if (btn.dataset.order) {
        ctx.done();
        await sendOrder(ctx.act, "/route/order", { station: ctx.ord.station, direction: ctx.ord.direction, trains: btn.dataset.order === "set" ? ctx.seq : null }, ctx.doc);
        return true;
      }
      if (btn.dataset.sorder) {
        ctx.done();
        await sendOrder(ctx.act, "/route/section-order", { a: ctx.sec.a, b: ctx.sec.b, trains: btn.dataset.sorder === "set" ? ctx.sseq : null }, ctx.doc);
        return true;
      }
    }
    return false;
  }

  // ---- 後運用（終点で折り返して次になる列車）。◆の窓と列車別設定で共通 ----
  // 差し替えると、もともとその列車に折り返すはずだった列車が、こちらのもとの後運用を受け持つ（運行番号ごと入れ替わる）。取消で元に戻す
  function turnHtml(t, unyo, pick) {
    if (!t) return "";
    const now = t.kind === "折返" && t.number
      ? `<b class="mono">${esc(t.number)}</b> <span class="muted">${esc((t.time || "").slice(0, 5))}${esc(t.how || "")}</span>`
      : t.kind ? esc(t.kind) : "なし";
    const cands = (t.candidates || []).filter((c) => c.train !== t.number);
    const opts = `<option value="">差し替える列車を選ぶ</option>` + cands.map((c) =>
      `<option value="${esc(c.train)}" ${c.train === pick ? "selected" : ""}>${esc(c.train)} ${esc((c.time || "").slice(0, 5))}発 ${esc(c.type || "")}${
        c.unyo != null ? `・${c.unyo}運行` : ""}${c.prev ? `（いまは ${esc(c.prev)} の後運用）` : ""}</option>`).join("");
    // 直接折返: 入換で折り返す列車を、終点の番線（大道寺の 3番線）に着けて、入換せずにそのまま後運用で出す（遅れを取り戻すとき）
    const direct = t.direct != null
      ? `<div class="row" style="margin:4px 0 0"><span style="color:#e07000">${t.direct}番線で直接折返（入換なし）</span></div>`
      : (t.directTracks || []).length
        ? `<div class="row" style="margin:4px 0 0">${t.directTracks.map((k) =>
            `<button data-turn-direct="${k}" title="終点の ${k}番線に着けて、入換せずにそのまま ${esc(t.number || "")} で折り返す。着く列車と ${esc(t.number || "")} の番線を ${k}番線に指定します（取消で元に戻す）">${k}番線で直接折返</button>`).join("")}</div>`
        : "";
    return `<div>後運用 ${now}${unyo != null ? ` <span class="muted">（${unyo}運行）</span>` : ""}${
        t.changed && t.direct == null ? ` <span style="color:#e07000">差し替え中（元 ${esc(t.original || "なし")}）</span>` : ""}</div>
      <div class="row" style="margin:4px 0 0">${cands.length
        ? `<select data-turn-pick="1">${opts}</select><button data-turn-set="1" class="primary" ${pick ? "" : "disabled"}>差し替え</button>`
        : `<span class="muted">終点から出る列車で、差し替えられるものはありません</span>`}
        ${t.cancelable ? `<button data-turn-cancel="1" title="いちばん新しい差し替えを取り消して、元の後運用に戻す">取消</button>` : ""}</div>${direct}`;
  }

  // ---- 途中折返し（◆の窓。この駅で打ち切って、反対向きに出る列車に折り返す） ----
  // 大道寺方面から来た下りを、新野崎 3・4番線、浜園 2番線、藤江・水越・高見沢で上りに折り返すなど。選んだ列車のこの駅より手前は走らない
  function midTurnHtml(t, stationId, pick) {
    if (!t) return "";
    const mw = t.midway;
    if (mw && mw.station === stationId && mw.track === 0)
      return `<div class="grp"><div class="ttl">列番の差し替え</div><div><span style="color:#e07000">この駅で打ち切り、ここから <b class="mono">${esc(mw.next)}</b> として運転します（この先は運休）</span></div>
        <div class="row" style="margin:4px 0 0"><button data-turn-cancel="1" title="差し替えを取り消して、終点まで走らせる（打ち切りの指定も外す）">取消</button></div></div>`;
    if (mw && mw.station === stationId)
      return `<div class="grp"><div class="ttl">途中折返し</div><div><span style="color:#e07000">この駅で打ち切り、${mw.track}番線で <b class="mono">${esc(mw.next)}</b> に折り返します</span></div>
        <div class="row" style="margin:4px 0 0"><button data-turn-cancel="1" title="途中折返しを取り消して、終点まで走らせる（打ち切りと番線の指定も外す）">取消</button></div></div>`;
    const mt = (t.midTurns || []).find((x) => x.station === stationId);
    if (!mt) return "";
    const sameOpts = (mt.same || []).map((c) =>
      `<option value="${esc(c.train)}" ${c.train === pick ? "selected" : ""}>${esc(c.train)} ${esc(c.time || "")}発 ${esc(c.type || "")}${c.unyo != null ? `・${c.unyo}運行` : ""}</option>`).join("");
    const sameHtml = sameOpts ? `<div class="ttl" style="margin-top:6px">列番の差し替え（この駅で打ち切り、この先は運休）</div>
      <div class="row" style="margin:0"><select data-mid-pick="1"><option value="">差し替える列車を選ぶ</option>${sameOpts}</select><button data-mid-track="0" class="primary" ${(mt.same || []).some((c) => c.train === pick) ? "" : "disabled"} title="この駅で打ち切り、ここから選んだ列車として運転する">列番を差し替え</button></div>` : "";
    if (!(mt.candidates || []).length) return `<div class="grp">${sameHtml}</div>`;
    const opts = `<option value="">折り返す列車を選ぶ</option>` + mt.candidates.map((c) =>
      `<option value="${esc(c.train)}" ${c.train === pick ? "selected" : ""}>${esc(c.train)} ${esc(c.time || "")}発 ${esc(c.type || "")}${c.unyo != null ? `・${c.unyo}運行` : ""}</option>`).join("");
    return `<div class="grp"><div class="ttl">途中折返し（この駅で打ち切り。選んだ列車は、この駅より手前を走りません）</div>
      <div class="row" style="margin:0"><select data-mid-pick="1">${opts}</select>${mt.tracks.map((k) =>
        `<button data-mid-track="${k}" class="primary" ${mt.candidates.some((c) => c.train === pick) ? "" : "disabled"} title="${k}番線に着けて、選んだ列車に折り返す">${k}番線で折返し</button>`).join("")}</div>${sameHtml}</div>`;
  }

  async function handleTrackChange(ev, ctx) {
    const s = ev.target.closest("select[data-track-train]");
    if (!s) return false;
    ctx.done();
    await ctx.act("POST", "/route/track", { train: s.dataset.trackTrain, station: s.dataset.trackStation, track: s.value === "" ? null : Number(s.value) });
    return true;
  }

  // ---- ◆の窓（別ウィンドウ） ----
  // 前は図の上に重ねて出していたが、開いている間は図の描き直しが止まる（中身も古いまま）・終日表示でスクロールしているとずれる・
  // 図の枠で下が切れる、などがあったので、在線位置（tid.html）と同じように別ウィンドウに出す。
  // ウィンドウの中身は開いた側（この画面）が書き、毎秒の更新で、その列車・駅の最新の状態に描き直す（操作しても閉じない）。
  // ブラウザがポップアップを止めたとき（アプリに埋め込んだ画面など）は、画面の右下に固定した枠（中身は同じ）に出す
  let popup = null; // { win, train, stationId, act, api, onClose, seq, sseq, dirty, error, pressing, diagram, ctx }

  // 枠に出したときは win.gokkoFrame がその枠（閉じる = 枠を外す）
  const winClosed = (w) => !w || w.closed || (w.gokkoFrame && !w.gokkoFrame.isConnected);
  function winClose(w) {
    try { if (w.gokkoFrame) w.gokkoFrame.remove(); else if (!w.closed) w.close(); } catch (e) {}
  }

  function closePopup() {
    if (!popup) return;
    const p = popup;
    popup = null;
    winClose(p.win);
    p.onClose && p.onClose();
  }
  const popupOpen = () => !!popup && !winClosed(popup.win);
  window.addEventListener("pagehide", () => { if (popup) winClose(popup.win); });

  // ポップアップを開けないときの、画面の右下の枠
  function framedWindow() {
    const box = document.createElement("div");
    box.style.cssText = "position:fixed; right:16px; bottom:16px; z-index:40; width:min(670px, calc(100vw - 32px)); height:min(700px, calc(100vh - 32px));"
      + " display:flex; flex-direction:column; background:var(--panel, #fff); border:1px solid var(--line, #ccc); border-radius:8px; box-shadow:0 4px 16px rgba(0,0,0,.3); overflow:hidden";
    box.innerHTML = `<div style="display:flex; align-items:center; padding:4px 8px; border-bottom:1px solid var(--line, #ccc); font-size:12px; color:var(--muted, #666)">
        <span style="flex:1">列車の扱い（ポップアップが止められているので、この画面の中に出しています）</span>
        <button data-frame-close="1" title="閉じる" style="padding:0 8px">×</button></div>
      <iframe title="列車の扱い" style="flex:1; border:0; width:100%; background:var(--bg, #fff)"></iframe>`;
    // 枠が◆にかぶっても、ダブルクリックの2回目が図に反映されるように（枠のボタンを押してしまわないように）、出した直後はクリックを枠の下に通す
    box.style.pointerEvents = "none";
    setTimeout(() => { box.style.pointerEvents = ""; }, 500);
    document.body.appendChild(box);
    box.querySelector("[data-frame-close]").addEventListener("click", () => closePopup());
    const win = box.querySelector("iframe").contentWindow;
    win.gokkoFrame = box;
    return win;
  }

  // 別ウィンドウを用意する（前に開いたものがあれば使い回す。この画面を読み直す前に開いたものは、中身を書き直す）
  function popupWindow() {
    let win = popup && !winClosed(popup.win) ? popup.win : null;
    if (!win) {
      try { win = window.open("", "gokkoMarker", "popup=yes,width=690,height=720"); } catch (e) { win = null; }
      if (!win) win = framedWindow();
    }
    if (win.gokkoOwner !== window) {
      const frame = win.gokkoFrame;
      const styles = [...document.querySelectorAll("style")].map((s) => s.outerHTML).join("");
      const d = win.document;
      d.open();
      d.write(`<!doctype html><html lang="ja"><head><meta charset="utf-8"><title>列車の扱い</title>${styles}
        <style>body { padding: 12px; } table { border-collapse: collapse; } td { padding: 2px 6px; vertical-align: middle; }
          .grp { margin: 10px 0 0; border-top: 1px solid var(--line); padding-top: 8px; } .grp > .ttl { font-size: 12px; color: var(--muted); margin-bottom: 4px; }
          #m { min-width: 640px; } .pg { display: grid; gap: 8px; min-height: 31px; align-items: center; } .pg button { padding: 4px 0; white-space: nowrap; } .grp select { max-width: 400px; }</style>
        </head><body><div id="m"></div></body></html>`);
      d.close();
      win.gokkoOwner = window;
      if (frame) win.gokkoFrame = frame;
      tips(d);
      // ウィンドウを細くしても、ボタンの並びは変えずに中身を縮める（下限75%。それより細ければ横に送る）
      const fitWin = () => { d.body.style.zoom = Math.min(1, Math.max(0.75, (win.innerWidth - 18) / 664)); };
      win.addEventListener("resize", fitWin); fitWin();
      const el = d.getElementById("m");
      el.addEventListener("click", onPopupClick);
      el.addEventListener("change", onPopupChange);
      el.addEventListener("pointerdown", () => { if (popup) popup.pressing = true; });
      win.addEventListener("pointerup", () => setTimeout(() => { if (popup) popup.pressing = false; }, 0));
      d.addEventListener("keydown", (ev) => { if (ev.key === "Escape") closePopup(); });
    }
    return win;
  }

  /**
   * ◆の窓を開く（別ウィンドウ）。train: 列番、marker: DiagramView の markers の1つ、diagram: /diagram の結果、
   * act(method, path, body): 実行して描き直す関数、api: 実行だけする関数（あればエラーをウィンドウに出す）、onClose: 閉じたとき
   */
  function openPopup({ train, marker: m, diagram, act, api, onClose }) {
    const win = popupWindow();
    const prev = popup;
    popup = { win, train, stationId: m.stationId, act, api, onClose, seq: null, sseq: null, dirty: false, error: "", pressing: false, turnPick: "" };
    if (prev && prev.onClose) prev.onClose(); // 前に選んでいた◆の印を消す
    updatePopup(diagram, true);
    win.focus();
    return win;
  }

  // 実行する。api があれば直接呼んでエラーをウィンドウに出し、act で画面ごと読み直す（GET /diagram なので何も変えない）
  async function popupRun(method, path, body) {
    const p = popup;
    if (!p) return;
    if (!p.api) return p.act(method, path, body);
    let r;
    try { r = await p.api(method, path, body); p.error = ""; }
    catch (e) {
      if (e.json && e.json.needConfirm) { r = e.json; p.error = ""; } // 呼んだ側で確かめる
      else p.error = e.message;
    }
    await p.act("GET", "/diagram");
    if (popup === p) updatePopup(p.diagram, true);
    return r;
  }

  function popupCtx(p, d) {
    const tr = (d.trains || []).find((t) => t.train === p.train);
    const m = tr && tr.markers.find((x) => x.stationId === p.stationId);
    if (!m) return { tr, m: null };
    const all = (d.orders || []).find((o) => o.station === m.stationId);
    const ord = tr.direction ? dirOrder(all, tr.direction) : all; // 選んだ列車の向きの出発順序だけ
    const sec = m.singleNext ? (d.sections || []).find((s) => (s.a === m.stationId && s.b === m.singleNext) || (s.b === m.stationId && s.a === m.singleNext)) : null;
    // 並べ替えている途中（決定する前）は、並びを読み直さない
    if (!p.dirty || p.seq == null) {
      p.seq = ord ? ord.trains.map((t) => t.train) : [];
      p.sseq = sec ? sec.trains.map((t) => t.train) : [];
    }
    return { tr, m, ord, sec };
  }

  // 毎秒の更新で呼ぶ。押している途中・選んでいる途中は描き直さない（押している途中のボタンが消えないように）
  function updatePopup(d, force) {
    if (!popup || !d) return;
    const p = popup;
    if (winClosed(p.win)) { popup = null; p.onClose && p.onClose(); return; }
    p.diagram = d;
    const doc = p.win.document, el = doc.getElementById("m");
    if (!el) return;
    if (!force && (p.pressing || (doc.activeElement && ["SELECT", "INPUT"].includes(doc.activeElement.tagName)))) return;
    const c = popupCtx(p, d);
    p.ctx = c;
    const html = popupHtml(p, c);
    if (el.dataset.html !== html) { el.innerHTML = html; el.dataset.html = html; }
    const title = `${p.train} ${c.m ? c.m.name : ""}｜列車の扱い`;
    if (doc.title !== title) doc.title = title;
  }

  function popupHtml(p, { tr, m, ord, sec }) {
    const err = `<div class="two" style="color:var(--danger); height:34px; margin-bottom:4px">${esc(p.error || "")}</div>`; // 出ていないときも高さを空けておく
    if (!m) return `${err}<div style="margin-bottom:8px; font-size:16px"><b>${esc(p.train)}</b></div>
      <div class="muted">${tr ? "この駅はもう過ぎたか、扱わない駅になりました" : "この列車は図にいません（運転を終えたか、在線を共有していません）"}。図の◆を押して選び直してください。</div>
      <div class="row" style="margin-top:10px"><button data-close="1">閉じる</button></div>`;
    const color = TYPE_COLORS[tr.type] || "inherit";
    const btn = (data, on, text, title, cls) => `<button ${data} class="${on ? cls || "primary" : ""}"${title ? ` title="${esc(title)}"` : ""}>${text}</button>`;
    const stopNow = m.stopOverride || "";
    const stopBtns = [["", "所定"], ["停車", "臨時停車（乗降扱い）"], ["運転停車", "臨時停車（運転停車）"], ["通過", "臨時通過"], ["打ち切り", "打ち切り"]]
      .filter(([v]) => v !== "打ち切り" || !m.terminal || stopNow === "打ち切り")
      .map(([v, l]) => btn(`data-stop="${v}"`, stopNow === v, l,
        v === "打ち切り" ? "この駅で運転を打ち切る（サーバーの扱いだけ。この先の駅の進路は取らない）" : v ? "サーバーの扱いだけ。ゲームの停車駅は変わりません" : "臨時の指定を外す")).join("");
    return `${err}<div style="margin-bottom:4px; font-size:16px"><b style="color:${color}">${esc(tr.train)}</b>
          <span class="muted" style="font-size:13px">${esc(tr.type || "")}・${esc(tr.direction || "")}</span>
          <b style="margin-left:6px">${esc(m.name)}</b></div>
        <div>${m.track == null ? "通過" : m.track + "番線"} <span class="muted">（${esc(m.trackSource)}）・${esc(m.source)} ${hhmm(new Date(m.t).getTime(), true)}</span></div>
        <div class="muted two" style="height:34px">${esc(m.status)}</div>
        <div class="grp"><div class="ttl">番線</div>
          ${m.changeable ? `<div class="row" style="margin:0">${m.options.map((o) => btn(`data-pick="${o}"`, o === m.track, `${o}番線`)).join("")}
              ${btn(`data-pick=""`, false, "所定に戻す")}</div>`
            : `<div class="muted" style="height:31px; line-height:31px">${(m.options || []).length > 1 ? "列車がもうこの駅の進路に入っているので、変えられません" : "この駅で選べる番線はありません"}</div>`}</div>
        <div class="grp"><div class="ttl">抑止・開通</div><div class="pg" style="grid-template-columns:160px 160px 120px">
          ${btn(`data-hold="arrive"`, m.holdArrive, m.holdArrive ? "場内抑止中（解除）" : "場内抑止", "場内信号を出させない。開通済みでも、列車がまだ接近していなければ取り消す", "danger")}
          ${btn(`data-hold="depart"`, m.holdDepart, m.holdDepart ? "出発抑止中（解除）" : "出発抑止", "出発信号を出させない。開通済みでも、列車がまだ接近していなければ取り消す", "danger")}
          <button class="${m.holdArrive || m.holdDepart ? "" : "primary"}" data-act="force" title="抑止を外し、安全を確認でき次第、自動で開通させる">自動開通</button></div></div>
        <div class="grp"><div class="ttl">停車・通過（いまは${esc(m.stopType || "")}${stopNow ? `・${esc(stopNow)}の指定中` : ""}）</div>
          <div class="pg" style="grid-template-columns:60px 172px 172px 84px 84px">${stopBtns}</div></div>
        ${"" /* ここから下は、列車の状態で出たり消えたりする。上のボタンの位置が動かないように、あとに置く */}
        ${tr.turn ? `<div class="grp"><div class="ttl" title="遅れたときに、終点から別の運用につなぎます。運行番号ごと入れ替わります">後運用</div>${turnHtml(tr.turn, tr.unyo, p.turnPick)}</div>` : ""}
        ${midTurnHtml(tr.turn, m.stationId, p.midPick)}
        ${stopNow === "打ち切り" && window.GokkoRinji && !(tr.turn && tr.turn.midway && tr.turn.midway.station === m.stationId) // 途中折返しで打ち切っている駅では、特発臨は立てない
          ? GokkoRinji.popupHtml(p, tr, m, () => updatePopup(p.diagram, true)) : ""}
        ${m.draggable || m.departAt ? `<div class="grp"><div class="ttl" title="この30秒前まで出発を開通させません。図の◆を横にずらしても決められます">発車時刻</div>
          <div class="row" style="margin:0">発 <input type="time" step="1" data-depart="1" value="${m.departAt ? hhmm(Date.parse(m.departAt), true) : ""}" style="width:8em">
            ${m.departAt ? btn(`data-depart-off="1"`, false, "指定を外す") : ""}</div></div>` : ""}
        ${m.manual && m.manual.length ? `<div class="grp"><div class="ttl" title="連動に問題がなければ、抑止・待ちを無視して開通させます">駅扱い</div>
          <div class="row" style="margin:0">${m.manual.map((x) => `<button data-manual="${esc(x.action)}" data-label="${esc(x.label)}">${esc(x.label)}</button>`).join("")}
            ${m.manualTaken ? `<button class="danger" data-manual-cancel="1" title="駅扱いで取った進路を取り消して、抑止にする（抑止を解くと、自動で取り直します）">駅扱いを取消</button>` : ""}</div></div>` : ""}
        ${ord ? `<div class="grp">${stationOrderHtml(ord, p.seq)}</div>` : ""}
        ${sec ? `<div class="grp">${sectionOrderHtml(sec, p.sseq)}</div>` : ""}
        <div class="row" style="margin-top:12px"><button data-close="1">閉じる</button></div>`;
  }

  async function onPopupClick(ev) {
    const p = popup;
    const btn = ev.target.closest("button");
    if (!p || !btn) return;
    if (btn.dataset.close) { closePopup(); return; }
    if (window.GokkoRinji && await GokkoRinji.popupEvent(ev, p, rinjiCtx(p))) return; // 特発臨（tokuhatsu-rinji.js）
    const c = p.ctx || {};
    // 出発順序・走行順の▲▼と決定（並べ替えは、決定するまでウィンドウの中だけ）
    const ctx = { ord: c.ord, sec: c.sec, seq: p.seq, sseq: p.sseq, act: popupRun, doc: p.win.document,
      redraw: () => { p.dirty = true; updatePopup(p.diagram, true); }, done: () => { p.dirty = false; } };
    if (await handleOrderEvent(ev, ctx)) return;
    // 出発順序の表の発車時刻の「×」
    if (btn.dataset.departClear && btn.dataset.departStation) { await popupRun("POST", "/route/open-at", { train: btn.dataset.departClear, station: btn.dataset.departStation, time: null }); return; }
    // 後運用の差し替え・取消
    if (btn.dataset.turnSet && p.turnPick) { const next = p.turnPick; p.turnPick = ""; await popupRun("POST", "/route/turn", { train: p.train, next }); return; }
    if (btn.dataset.turnCancel) { p.turnPick = ""; await popupRun("POST", "/route/turn", { train: p.train, next: null }); return; }
    if (btn.dataset.turnDirect) { p.turnPick = ""; await popupRun("POST", "/route/turn", { train: p.train, next: null, direct: Number(btn.dataset.turnDirect) }); return; }
    const m = c.m;
    if (!m) return;
    if (btn.dataset.midTrack && p.midPick) { const next = p.midPick; p.midPick = ""; await popupRun("POST", "/route/turn", { train: p.train, next, station: m.stationId, direct: Number(btn.dataset.midTrack) }); return; }
    const body = { train: p.train, station: m.stationId };
    if (btn.dataset.act === "force") await popupRun("POST", "/route/force", body);
    else if (btn.dataset.stop !== undefined) await popupRun("POST", "/route/stop", { ...body, kind: btn.dataset.stop || null });
    else if (btn.dataset.hold) {
      const on = btn.dataset.hold === "arrive" ? m.holdArrive : m.holdDepart;
      await popupRun("POST", "/route/hold", { ...body, hold: !on, kind: btn.dataset.hold });
    } else if (btn.dataset.manualCancel) {
      // 駅扱いで取った進路の取消（取消+抑止）。列車が接近していれば、通告を確かめてから取り消す
      const call = p.api || p.act;
      try {
        const rq = { train: p.train, station: m.stationId, kind: "both" };
        let r = await call("POST", "/route/retake", { ...rq, confirmed: false });
        if (r && r.needConfirm && await ask("通告は完了したか？", r.message)) r = await call("POST", "/route/retake", { ...rq, confirmed: true });
        p.error = r && !r.ok && !r.needConfirm ? r.message : "";
      } catch (e) { p.error = e.message; }
      if (p.api) await p.act("GET", "/diagram");
      if (popup === p) updatePopup(p.diagram, true);
    } else if (btn.dataset.manual) await popupRun("POST", "/route/manual", { ...body, action: btn.dataset.manual, label: btn.dataset.label });
    else if (btn.dataset.pick !== undefined) await popupRun("POST", "/route/track", { ...body, track: btn.dataset.pick === "" ? null : Number(btn.dataset.pick) });
    else if (btn.dataset.departOff) await popupRun("POST", "/route/open-at", { ...body, time: null });
  }

  // 特発臨の欄（◆の窓で「打ち切り」を選んだとき）に渡すもの
  const rinjiCtx = (p) => ({
    win: p.win,
    redraw: () => { if (popup === p) updatePopup(p.diagram, true); },
    refresh: async () => { await p.act("GET", "/diagram"); if (popup === p) updatePopup(p.diagram, true); }
  });

  async function onPopupChange(ev) {
    const p = popup;
    if (!p) return;
    if (window.GokkoRinji && await GokkoRinji.popupEvent(ev, p, rinjiCtx(p))) return; // 特発臨（tokuhatsu-rinji.js）
    if (await handleTrackChange(ev, { done: () => {}, act: popupRun })) return;
    const tp = ev.target.closest("select[data-turn-pick]");
    if (tp) { p.turnPick = tp.value; tp.blur(); updatePopup(p.diagram, true); return; }
    const mp = ev.target.closest("select[data-mid-pick]");
    if (mp) { p.midPick = mp.value; mp.blur(); updatePopup(p.diagram, true); return; }
    // 発車時刻: この◆の駅（data-depart）か、出発順序の表の列車（data-depart-train）
    const inp = ev.target.closest("input[data-depart], input[data-depart-train]");
    if (!inp) return;
    const train = inp.dataset.departTrain || p.train, station = inp.dataset.departStation || (p.ctx && p.ctx.m && p.ctx.m.stationId);
    const own = !inp.dataset.departTrain && p.ctx && p.ctx.m; // 出発順序の表の列車は、近い時刻の列車だけ
    const time = timeToIso(inp.value, own ? own.leaveAt ?? own.t : null);
    if (!station || (inp.value && !time)) return;
    inp.blur();
    await popupRun("POST", "/route/open-at", { train, station, time });
  }

  // ---- 順序の設定画面 ----
  // タブ「出発順序（上下別）」: 上り・下りを左右に並べ、それぞれ駅を選んで、その向きの列車だけを並べ替える。
  // タブ「単線区間の走行順（上下とも）」: 区間を選んで、上下の列車をまとめて並べ替える。並べ替えている間は描き直さない
  function orderEditor({ el, act }) {
    const DIRS = ["上り", "下り"];
    let diagram = null;
    let tab = "dep";
    try { tab = localStorage.getItem("gokkoOrderTab") || "dep"; } catch (e) {}
    const pick = { 上り: "", 下り: "", sec: "" };
    const seq = { 上り: [], 下り: [], sec: [] };
    const dirty = { 上り: false, 下り: false, sec: false };

    const station = (id) => (diagram && diagram.orders || []).find((o) => o.station === id) || null;
    const section = (k) => (diagram && diagram.sections || []).find((s) => `${s.a}|${s.b}` === k) || null;

    function load(col) {
      if (col === "sec") { const s = section(pick.sec); seq.sec = s ? s.trains.map((t) => t.train) : []; return; }
      const o = dirOrder(station(pick[col]), col);
      seq[col] = o ? o.trains.map((t) => t.train) : [];
    }

    function colHtml(d) {
      const opts = (diagram.orders || []).map((o) => {
        const n = o.trains.filter((t) => t.direction === d).length;
        const fixed = d === "上り" ? o.fixedUp : o.fixedDown;
        return `<option value="${esc(o.station)}" ${pick[d] === o.station ? "selected" : ""}>${esc(o.name)}（${n}本${fixed ? "・指定中" : ""}）</option>`;
      }).join("");
      const o = dirOrder(station(pick[d]), d);
      return `<div class="oe-col" data-col="${d}">
          <div class="row fix"><b>${d}</b><select data-pick-col="${d}"><option value="">駅を選ぶ</option>${opts}</select>
            ${dirty[d] ? `<span class="muted">並べ替え中</span>` : ""}</div>
          ${o ? stationOrderHtml(o, seq[d]) : ""}</div>`;
    }

    function secHtml() {
      const opts = (diagram.sections || []).map((s) => `<option value="${esc(s.a)}|${esc(s.b)}" ${pick.sec === `${s.a}|${s.b}` ? "selected" : ""}>${esc(s.name)}（${s.trains.length}本${s.fixedOrder ? "・指定中" : ""}）</option>`).join("");
      const s = section(pick.sec);
      return `<div class="oe-col oe-sec" data-col="sec">
          <div class="row fix"><select data-pick-col="sec"><option value="">単線区間を選ぶ</option>${opts}</select>
            ${dirty.sec ? `<span class="muted">並べ替え中</span>` : ""}</div>
          ${s ? sectionOrderHtml(s, seq.sec) : ""}</div>`;
    }

    function draw() {
      if (!diagram) return;
      const tabBtn = (id, label) => `<button data-tab="${id}" class="${tab === id ? "primary" : ""}">${label}</button>`;
      // 手で決めた並びが入っている駅・区間の一覧（駅・区間を選ばなくても、だれかが入れたままの並びが分かるように）
      const fixedList = [
        ...(diagram.orders || []).flatMap((o) => DIRS.filter((d) => (d === "上り" ? o.fixedUp : o.fixedDown))
          .map((d) => `${o.name} ${d}${markText(d === "上り" ? o.orderByUp : o.orderByDown) ? "（" + markText(d === "上り" ? o.orderByUp : o.orderByDown) + "）" : ""}`)),
        ...(diagram.sections || []).filter((s) => s.fixedOrder).map((s) => `${s.name}${markText(s.orderBy) ? "（" + markText(s.orderBy) + "）" : ""}`)
      ];
      patch(el, `<div class="row fix">${tabBtn("dep", "出発順序（上下別）")}${tabBtn("sec", "単線区間の走行順（上下とも）")}</div>
        <div class="muted one" style="font-size:12px; margin:4px 0">手で決めた並び: ${fixedList.length ? esc(fixedList.join("・")) : "なし"}</div>
        ${tab === "dep"
          ? `<div class="oe-cols">${DIRS.map(colHtml).join("")}</div>`
          : secHtml()}`);
    }

    el.addEventListener("change", async (ev) => {
      const s = ev.target.closest("select[data-pick-col]");
      if (s) { const c = s.dataset.pickCol; pick[c] = s.value; dirty[c] = false; load(c); draw(); return; }
      const inp = ev.target.closest("input[data-depart-train]");
      if (inp) {
        const time = timeToIso(inp.value);
        if (inp.value && !time) return;
        await act("POST", "/route/open-at", { train: inp.dataset.departTrain, station: inp.dataset.departStation, time });
        inp.blur();
        return;
      }
      const t = ev.target.closest("select[data-track-train]");
      if (t) {
        const c = t.closest("[data-col]")?.dataset.col;
        if (c) dirty[c] = false;
        await act("POST", "/route/track", { train: t.dataset.trackTrain, station: t.dataset.trackStation, track: t.value === "" ? null : Number(t.value) });
      }
    });

    el.addEventListener("click", async (ev) => {
      const btn = ev.target.closest("button");
      if (!btn) return;
      if (btn.dataset.tab) {
        tab = btn.dataset.tab;
        try { localStorage.setItem("gokkoOrderTab", tab); } catch (e) {}
        draw();
        return;
      }
      if (btn.dataset.departClear) { await act("POST", "/route/open-at", { train: btn.dataset.departClear, station: btn.dataset.departStation, time: null }); return; }
      const c = btn.closest("[data-col]")?.dataset.col;
      if (!c) return;
      const up = btn.dataset.up ?? btn.dataset.sup, down = btn.dataset.down ?? btn.dataset.sdown;
      if (up !== undefined || down !== undefined) {
        const i = Number(up ?? down);
        swap(seq[c], i, up !== undefined ? i - 1 : i + 1);
        dirty[c] = true;
        draw();
        return;
      }
      if (btn.dataset.sorder && c === "sec") {
        const s = section(pick.sec);
        dirty.sec = false;
        if (s) await sendOrder(act, "/route/section-order", { a: s.a, b: s.b, trains: btn.dataset.sorder === "set" ? seq.sec : null });
        return;
      }
      if (btn.dataset.order && c !== "sec") {
        const o = station(pick[c]);
        dirty[c] = false;
        if (!o) return;
        // その向きだけを決める・自動に戻す（反対向きの順序はそのまま）
        await sendOrder(act, "/route/order", { station: o.station, direction: c, trains: btn.dataset.order === "set" ? [...seq[c]] : null });
      }
    });

    return {
      update(d) {
        if (pressed && el.contains(pressed)) return; // ▲▼を押している間は、並び（seq）も変えない
        diagram = d;
        for (const c of [...DIRS, "sec"]) if (!dirty[c]) load(c);
        draw();
      }
    };
  }

  // ---- 列車別設定（列車を選んで、この先の駅ごとに番線・抑止・自動開通・駅扱いを操作する） ----
  function trainEditor({ el, act }) {
    let trains = [];
    let pick = "";
    let turnPick = ""; // 後運用の差し替えで選んだ列車

    // 進路を扱う駅（stations）に、進路を扱わない駅（stopStations。羽衣橋など）を、通る順に差し込む（afterStation の駅のすぐ後。その駅をもう通っていれば先頭）
    function withStopStations(t) {
      const extra = t.stopStations || [];
      const rows = t.stations.slice();
      const ids = new Set(rows.map((s) => s.stationId));
      let head = 0;
      extra.forEach((x) => {
        if (!ids.has(x.afterStation)) { rows.splice(head++, 0, x); return; }
        // afterStation の駅と、その後にもう差し込んだ駅の後へ
        let i = rows.findIndex((s) => s.stationId === x.afterStation) + 1;
        while (i < rows.length && rows[i].stopOnly && rows[i].afterStation === x.afterStation) i++;
        rows.splice(i, 0, x);
      });
      return rows;
    }

    function table(t) {
      return `<div class="te-head"><span>駅</span><span>番線</span><span>停車</span><span>状態</span></div>${withStopStations(t).map((s) => {
          const st = esc(s.stationId);
          // 番線・停車のプルダウンは、閉じているときに今の値を見せる。指定していないときの今の値は、選ぶ項目ではないので一覧には出さない（hidden）。
          // 指定しているときは枠を青にし、一覧の先頭に元へ戻す項目を出す
          const valueSel = (data, set, now, back, items, title) => `<select ${data} class="${set == null ? "" : "te-set"}" title="${esc(title)}">${
            set == null ? `<option value="" selected hidden>${esc(now)}</option>` : `<option value="">${back}</option>`}${items.map(([v, l]) =>
            `<option value="${esc(v)}" ${set === v ? "selected" : ""}>${esc(l)}</option>`).join("")}</select>`;
          // 「通過（時刻表になし）」のただし書きは、停車の列に入らないので状態の頭に出す
          const [, stopName, stopNote] = s.stopType.match(/^([^（]*)(?:（(.*)）)?$/) || ["", s.stopType, ""];
          // 進路を扱わない駅（stopOnly）は、臨時停車・臨時通過だけ（打ち切りは進路を扱う駅で）
          const stop = `<div>${valueSel(`data-stop-station="${st}"`, s.stopOverride || null, stopName, "所定に戻す",
            [["停車", "臨時停車（乗降扱い）"], ["運転停車", "臨時停車（運転停車）"], ["通過", "臨時通過"], ["打ち切り", "打ち切り"]].filter(([v]) => !s.stopOnly || v !== "打ち切り"),
            "臨時停車・臨時通過・打ち切り（サーバーの扱いだけ。ゲームの停車駅は変わりません）")}</div>`;
          const status = [stopNote, s.status].filter(Boolean).join("・");
          // 進路を扱わない駅（羽衣橋など）: 停車の指定だけ（番線・抑止・駅扱いはない）
          if (s.stopOnly) return `<div class="te-row te-one" data-row="${st}" data-k="${esc(t.train)}"><div class="te-name">${esc(s.name)}</div><div></div>${stop}
            <div class="te-status muted">${esc(stopNote || "")}</div></div>`;
          const now = s.track == null ? "-" : `${s.track}番線`;
          const src = `${esc(s.source)}${s.locked ? "・確定" : ""}`;
          return `<div class="te-row" data-row="${st}" data-k="${esc(t.train)}">
            <div class="te-name">${esc(s.name)}</div>
            <div>${s.options.length > 0 ? valueSel(`data-track-station="${st}"`, s.source === "集中" && s.options.includes(s.track) ? s.track : null, now, "指定を外す",
              s.options.map((o) => [o, `${o}番線`]), "番線を指定する") : esc(now)}</div>
            ${stop}
            <div class="te-status" title="${esc(status)}">${esc(status)}</div>
            <div class="te-src" title="番線の決め方">${src}</div>
            <div class="te-btns">
              <button data-hold="arrive" title="場内信号を出させない。開通済みでも、列車がまだ接近していなければ取り消す" data-station="${st}" data-on="${s.holdArrive ? 1 : 0}" class="${s.holdArrive ? "danger" : ""}">${s.holdArrive ? "場内抑止中" : "場内抑止"}</button>
              <button data-hold="depart" title="出発信号を出させない。開通済みでも、列車がまだ接近していなければ取り消す" data-station="${st}" data-on="${s.holdDepart ? 1 : 0}" class="${s.holdDepart ? "danger" : ""}">${s.holdDepart ? "出発抑止中" : "出発抑止"}</button>
              <button class="${s.holdArrive || s.holdDepart ? "" : "primary"}" data-force="${st}" title="抑止を外し、安全を確認でき次第、自動で開通させる">自動開通</button>
              ${s.manual.length > 0 ? `<select data-manual-station="${st}" title="選んだ進路を、連動に問題がなければ抑止・待ちを無視して開通させる"><option value="">駅扱い…</option>${s.manual.map((x) =>
                `<option value="${esc(x.action)}">${esc(x.label)}</option>`).join("")}</select>` : "<span></span>"}
              ${s.manualTaken ? `<button class="danger" data-manual-cancel="${st}" title="駅扱いで取った進路を取り消して、抑止にする（抑止を解くと、自動で取り直します）">駅扱いを取消</button>` : ""}
            </div></div>`;
        }).join("")}`;
    }

    function draw() {
      const t = trains.find((x) => x.train === pick);
      const opts = `<option value="">列車を選ぶ</option>` + trains.map((x) =>
        `<option value="${esc(x.train)}" ${x.train === pick ? "selected" : ""}>${esc(x.train)}（${esc(x.type)}・${esc(x.direction)}・${esc(x.position)}）</option>`).join("");
      patch(el, `<div class="te"><div class="row"><select class="te-pick" data-pick-train>${opts}</select>
          ${trains.length === 0 ? `<span class="muted">在線共有モードで運転中の列車はいません</span>` : ""}</div>
        ${t ? `<div class="te-turn" data-k="${esc(t.train)}">${t.turn ? turnHtml(t.turn, t.unyo, turnPick) : ""}</div>${table(t)}` : ""}</div>`);
    }

    el.addEventListener("change", async (ev) => {
      const s = ev.target.closest("select");
      if (!s) return;
      if (s.dataset.pickTrain !== undefined) { pick = s.value; turnPick = ""; draw(); return; }
      if (!pick) return;
      if (s.dataset.turnPick) { turnPick = s.value; draw(); return; }
      if (s.dataset.manualStation && s.value) {
        await act("POST", "/route/manual", { train: pick, station: s.dataset.manualStation, action: s.value, label: s.options[s.selectedIndex].text });
      } else if (s.dataset.stopStation) {
        await act("POST", "/route/stop", { train: pick, station: s.dataset.stopStation, kind: s.value || null });
      } else if (s.dataset.trackStation) {
        await act("POST", "/route/track", { train: pick, station: s.dataset.trackStation, track: s.value === "" ? null : Number(s.value) });
      }
    });
    el.addEventListener("click", async (ev) => {
      const b = ev.target.closest("button");
      if (!b || !pick) return;
      if (b.dataset.turnSet && turnPick) { const next = turnPick; turnPick = ""; await act("POST", "/route/turn", { train: pick, next }); }
      else if (b.dataset.turnCancel) { turnPick = ""; await act("POST", "/route/turn", { train: pick, next: null }); }
      else if (b.dataset.turnDirect) { turnPick = ""; await act("POST", "/route/turn", { train: pick, next: null, direct: Number(b.dataset.turnDirect) }); }
      else if (b.dataset.hold) await act("POST", "/route/hold", { train: pick, station: b.dataset.station, hold: b.dataset.on !== "1", kind: b.dataset.hold });
      else if (b.dataset.force) await act("POST", "/route/force", { train: pick, station: b.dataset.force });
      else if (b.dataset.manualCancel) {
        // 駅扱いで取った進路の取消（取消+抑止）。列車が接近していれば、通告を確かめてから取り消す
        const rq = { train: pick, station: b.dataset.manualCancel, kind: "both" };
        const r = await act("POST", "/route/retake", { ...rq, confirmed: false });
        if (r && r.needConfirm && await ask("通告は完了したか？", r.message)) await act("POST", "/route/retake", { ...rq, confirmed: true });
        else if (r && !r.ok) alert(r.message);
      }
    });

    return {
      update(list) {
        trains = list || [];
        if (pick && !trains.some((x) => x.train === pick)) pick = "";
        draw();
      },
      has: (train) => trains.some((x) => x.train === train),
      open(train) {
        for (const s of el.querySelectorAll("select")) chosen.delete(s); // 直前に選んだ列車がプルダウンに残ると、下の表と食い違う
        pick = train; turnPick = ""; draw();
      }
    };
  }

  // ---- ダイヤグラム（管理画面とダイヤグラムの設定画面で共通） ----
  // 実績（実線）と見込み（点線）。◆は進路を扱う駅を通過する（停車駅は着く）予想時刻。
  // ◆を押すと別ウィンドウ（番線・停車／通過・発車時刻・駅扱い・抑止・順序）。押してから 6px 動かすまでは押しただけとみなす。◆を横にずらすと、その駅の発車時刻を決める（スジずらし。ダブルクリックで解除）。
  // 詳細表示では、◆を縦にずらすと、その駅の番線を変える（変えられる番線の段は緑。列車がもうその駅の進路に入っていれば変えられない）。
  // 上の「全部・上りのみ・下りのみ」で、表示する列車を絞る。
  // 「詳細表示」: 進路を扱う駅を番線ごとの段に分け、列車はその駅で使う番線の段に引く。同じ番線に同じ時間帯に2本いれば、赤く示す（番線の競合）。
  // 1分の幅・駅と駅の間隔・（詳細表示では）番線の段の高さ・表示する時間の範囲を変えられ、拡大・縮小もできる（Ctrl+ホイールでも）。
  // 設定は通常表示と詳細表示で別々に、見る人ごとにブラウザに残す。通常表示を「元に戻す」にしているときは、これまでどおり画面の幅に合わせる
  // ダイヤ運転中は、時刻表にあって走っていない列車の計画の線（スジ）を薄く引く（api を渡したときだけ。「計画の線」で消せる）
  function diagramView({ box, tip, filter, act, api, readOnly = false }) {
    const RIGHT = 12, TOP = 18, BOTTOM = 18, AXIS = 18; // AXIS: 上下に固定する時刻の行の高さ
    const DEFAULTS = {
      // 通常表示（これまでの図: 幅 1000 に過去10分・先30分。駅の間隔は 17）
      n: { minPx: (1000 - 92 - RIGHT) / 40, stationPx: 17, trackPx: 14, pastMin: 10, futureMin: 30 },
      d: { minPx: 22, stationPx: 34, trackPx: 14, pastMin: 10, futureMin: 30 }
    };
    const LIMITS = { minPx: [4, 120], stationPx: [8, 200], trackPx: [8, 60], pastMin: [0, 120], futureMin: [5, 240] };
    let view = { split: false, follow: true, n: { ...DEFAULTS.n }, d: { ...DEFAULTS.d } };
    try {
      const saved = JSON.parse(localStorage.getItem("gokkoDiagramView2") || "{}");
      view = { split: !!saved.split, follow: saved.follow !== false, n: { ...DEFAULTS.n, ...saved.n }, d: { ...DEFAULTS.d, ...saved.d } };
    } catch (e) {}
    const cur = () => (view.split ? view.d : view.n);
    // 計画の線を出すか（通常表示・詳細表示それぞれに残す。書かれていなければ出す。DEFAULTS に入れないのは「元に戻す」と画面の幅合わせに関わらないように）
    const planOn = () => cur().plan !== false;
    const dashOn = () => cur().dash === true; // 運行のつなぎ線を点線にするか
    const timeOn = () => cur().time !== false; // 時刻表だけのとき、所定時刻の文字を出すか
    // 読むだけの図（readOnly。diagramview.html）: ◆を出さず、操作できない
    // 「時刻表だけ」: 全部の列車の計画の線を濃く引き、駅ごとに所定時刻を書く。読むだけの図では実績・見込みを出さない。
    // 操作できる図では、◆の操作・番線の競合・遅れが分からなくならないように、実績・見込みを薄くして残す
    // 「進路の順番」（ダイヤ＋手直し）: 実績・見込みは出さない。走っている列車は、サーバーの調整したダイヤ（ダイヤの時刻＋◆のずらし・出発順序・走行順の
    // 手直し。遅れは入れない）の時刻で引く。まだ走っていない列車は、時刻表の線を、進路を取る順番（単線区間の走行順・駅の出発順序）に並べ直して引く
    const orderAllowed = () => !!api && (diaMode || readOnly);
    const orderOn = () => orderAllowed() && cur().order === true;
    const simpleOn = () => (readOnly || orderAllowed()) && cur().simple === true && !orderOn();
    // 計画の線を引くか（ふだんはダイヤ運転中だけ。読むだけの図はいつでも。時刻表だけ・進路の順番のときは必ず）
    const planWanted = () => !!api && (diaMode || readOnly) && (planOn() || simpleOn() || orderOn());
    // 終日表示: ロープレ時刻の 3時〜翌4時（28時）を横に並べ、スクロールして過去の実績・先の計画を見る（「現在時刻」で今に戻る）。いつも終日表示。
    // 3時台は左端と右端の両方に出す（3時をまたぐ列車を続けて見られるように。運転課の図と同じ）
    const DAY = 86400, DAY_FROM = 3 * 3600, DAY_LEN = DAY + 3600;
    const fold = (sec) => (((sec - DAY_FROM) % DAY) + DAY) % DAY + DAY_FROM; // 3時〜26時台の値にする
    // 同じ列車の中で、時刻 prev に続く時刻（3時をまたいだら 24時間を足して続ける）。prev がなければ 3時〜26時台の値
    const follow = (prev, sec) => (prev == null ? fold(sec) : sec + Math.round((prev - sec) / DAY) * DAY);
    // つなぎの間（着 ta から次の発 tb まで。秒）。3時をまたぐつなぎは 6時間後までを続きとみなす。前後がおかしければ負の値
    const turnGap = (ta, tb) => (tb - ta <= -18 * 3600 ? tb - ta + DAY : tb - ta);
    const dayOn = () => true;
    let jumpNow = dayOn(); // 次に描いたあと、今の位置までスクロールする
    let lastL = null; // 前に描いたときの配置
    let plan = null, planLoading = false, diaMode = false, shuntSec = {}, planTracks = {};
    // 後運用を差し替えると /diagram の turnVersion が増えるので、計画の線（つなぎ線）を読み直す。読み終わるまでは前の線のまま
    let planVer = null, wantVer = null;
    async function loadPlan() {
      if ((plan && planVer === wantVer) || planLoading || !api) return;
      planLoading = true;
      const ver = wantVer;
      try {
        await GokkoClock.ready;
        const res = await api("GET", "/diagram/plan");
        shuntSec = res.shuntSeconds || {};
        planTracks = res.tracks || {};
        plan = res.trains.map((t) => ({ ...t, direction: t.stops[t.stops.length - 1].y < t.stops[0].y ? "上り" : "下り" }));
        planVer = ver;
      } catch (e) { /* 読めなければ次の更新でまた読む */ }
      planLoading = false;
      if (plan && diagram) { box.dataset.html = ""; render(diagram); }
    }
    const isDefault = (v, def) => Object.keys(def).every((k) => v[k] === def[k]);
    let diagram = null;
    let dragging = null;
    let shown = "全部";
    try { shown = localStorage.getItem("gokkoDiagramFilter") || "全部"; } catch (e) {}
    // 図は box の中で縦横にスクロールする。時刻の行（上下）と駅名の列（左）は position: sticky で固定する。
    // 時刻の行は図の中身と別の要素にし、幅や時刻が変わったときだけ作る（列車が動くたびに作り直さない）
    box.style.overflow = "auto";
    box.innerHTML = `<div data-dg-sheet style="width:max-content; min-width:100%"><div data-dg-axis style="position:sticky; top:0; z-index:2"></div><div data-dg-body></div><div data-dg-axis style="position:sticky; bottom:0; z-index:2"></div></div><div data-dg-notes></div>`;
    const axes = [...box.querySelectorAll("[data-dg-axis]")], body = box.querySelector("[data-dg-body]"), notesBox = box.querySelector("[data-dg-notes]");
    let axisKey = "";
    function drawAxis(L, texts) {
      const key = [L.left, L.w, L.minPx, texts.join("")].join();
      if (key === axisKey) return;
      axisKey = key;
      // 図（svg[data-dg-main]）と同じ幅・同じ左のずらしにして、横の座標をそろえる
      for (const el of axes) el.innerHTML = `<div style="display:flex; background:var(--panel, #fff)"><div style="flex:none; width:${L.left}px; height:${AXIS}px; position:sticky; left:0; z-index:1; background:var(--panel, #fff)"></div>`
        + `<svg viewBox="0 0 ${L.w} ${AXIS}" width="${L.w}" height="${AXIS}" style="display:block; flex:none; margin-left:-${L.left}px">${texts.join("")}</svg></div>`;
    }

    const clamp = (k, v) => Math.round(Math.max(LIMITS[k][0], Math.min(LIMITS[k][1], v)));
    function save() { try { localStorage.setItem("gokkoDiagramView2", JSON.stringify(view)); } catch (e) {} }
    // 描き直し。終日表示では、まん中に見えていた時刻がまん中のままになるようにスクロールを合わせる（拡大・縮小しても見ている所がずれない）
    // 現在時刻に追従（読むだけの図・司令用の図とも）: 時間が進むのに合わせて、今の時刻を見える位置に保つ。手でスクロール・拡大・縮小すると止まり、「現在時刻」を押すと再開する
    const followOn = () => view.follow !== false;
    let autoLeft = 0; // 自動で動かしたあとのスクロール位置。これと違えば手で動かした
    box.addEventListener("scroll", () => { queueFar(); if (followOn() && Math.abs(box.scrollLeft - autoLeft) > 2) { view.follow = false; save(); drawFilter(); } });
    function redraw() {
      let keep = null;
      if (lastL && lastL.day && dayOn() && !jumpNow) keep = lastL.t(box.scrollLeft + box.clientWidth / 2); // 前に描いたときの配置で読む
      save(); drawFilter(); box.dataset.html = ""; render(diagram);
      if (keep != null && diagram) { box.scrollLeft = layout(diagram).x(keep) - box.clientWidth / 2; autoLeft = box.scrollLeft; drawTimes(false); drawFar(false); }
    }
    // 今の時刻を、見えている幅の左から 1/4 あたりに出す
    function scrollToNow() {
      if (!diagram) return;
      const L = layout(diagram);
      box.scrollLeft = Math.max(0, L.x(L.now) - (box.clientWidth - L.left) / 4 - L.left);
      autoLeft = box.scrollLeft;
    }
    // 番線の段がある駅の駅名は、段の途中で画面が切れても読めるように、段の見えている範囲へ寄せる
    function placeNames() {
      const axes = box.querySelectorAll("[data-dg-axis]");
      if (axes.length < 2) return;
      // 見えている範囲（画面の座標）: 上下に固定した時刻の行の間（下の行は横のスクロールバーより上）で、ウィンドウの中
      const top = Math.max(0, axes[0].getBoundingClientRect().bottom), bottom = Math.min(window.innerHeight, axes[1].getBoundingClientRect().top);
      for (const el of box.querySelectorAll("text[data-band]")) {
        const [from, to, mid] = el.dataset.band.split(" ").map(Number);
        const svg = el.ownerSVGElement, r = svg.getBoundingClientRect();
        const k = r.height / (svg.viewBox.baseVal?.height || svg.height.baseVal.value); // 図の座標1あたりの画面の高さ
        const lo = (top - r.top) / k + 7, hi = (bottom - r.top) / k - 7; // 7: 文字の高さの半分
        const seen = k > 0 && lo <= hi && to > lo - 7 && from < hi + 7;
        const y = String(Math.round(((seen ? Math.min(hi, Math.max(lo, mid)) : mid) + 4) * 10) / 10);
        if (el.getAttribute("y") !== y) el.setAttribute("y", y);
      }
    }
    let namesQueued = false;
    function queueNames() {
      if (namesQueued) return;
      namesQueued = true;
      requestAnimationFrame(() => { namesQueued = false; placeNames(); });
    }
    window.addEventListener("scroll", queueNames, true); // box や外側の欄のスクロールも拾う
    window.addEventListener("resize", queueNames);

    // 上の操作欄: ふだん使うものだけを1行に並べ、残り（上り・下りの絞り込み、px の指定など）は［設定］を押すと下に開く行に置く
    let settingsOpen = false;
    const step = (k, label, unit) => `<span class="dg-set">${label}
        <button data-dg-step="${k}" data-dg-dir="-1" aria-label="${label}を小さく">−</button><b style="display:inline-block; min-width:2em; text-align:center">${Math.round(cur()[k])}</b>${unit}<button data-dg-step="${k}" data-dg-dir="1" aria-label="${label}を大きく">＋</button></span>`;
    const group = (label, body) => `<span class="dg-group" style="display:inline-flex; align-items:center; gap:4px; border:1px solid var(--line); border-radius:8px; padding:3px 8px">
        ${label ? `<span class="dg-label" style="font-size:11px; color:var(--muted); margin-right:2px">${label}</span>` : ""}${body}</span>`;
    const toggle = (data, on, text, title, off) => `<button ${data} class="${on ? "primary" : ""}" title="${title}"${off ? " disabled" : ""}>${text}</button>`;
    function drawFilter() {
      if (!filter) return;
      const fixedPlan = simpleOn() || orderOn(); // 計画の線をいつも出す表示
      const bar = [
        // 上り・下りに絞っている間は、絞っていることが分かるように、その名前も並べる
        group("列車", toggle(`data-filter="全部"`, shown === "全部", "全部", "全部の列車を出す")
          + (shown === "全部" ? "" : toggle(`data-filter="${esc(shown)}"`, true, esc(shown), "［設定］で変える"))),
        group("", toggle(`data-dg-detail="1"`, view.split, "詳細表示", "番線ごとの段に分け、番線の競合を見る")),
        group("", toggle(`data-dg-now="1"`, followOn(), "現在時刻", "今の時刻に戻り、自動で追いかける（横に動かす・拡大・縮小すると止まる）")),
        readOnly || orderAllowed() ? group("", toggle(`data-dg-content="live"`, !fixedPlan, "実績と見込み", "走っている列車の実績（実線）と見込み（点線）、時刻表の計画の線を出す")
          + toggle(`data-dg-content="simple"`, simpleOn(), "時刻表だけ", readOnly ? "時刻表の線と時刻だけを出す" : "時刻表の線と時刻を濃く出し、実績と見込みを薄くする")
          + (orderAllowed() ? toggle(`data-dg-content="order"`, orderOn(), "進路の順番",
            "ダイヤ＋手直し: 走っている列車は、サーバーが運転で使う調整したダイヤ（ダイヤの時刻に、◆のずらし・出発順序・走行順の手直しを足した時刻。遅れは入れない）で線を引く。まだ走っていない列車は時刻表の線を順番どおりに並べる") : "")) : "",
        // 効かない表示のときも消さずに押せなくする（右の［拡大］［縮小］［設定］の位置が動かないように）
        (diaMode || readOnly) && api ? group("", toggle(`data-dg-plan="1"`, planOn() || fixedPlan, "計画の線", fixedPlan ? "この表示では、いつも出す" : "時刻表にあって、いま走っていない列車の計画の線を薄く出す", fixedPlan)
          + toggle(`data-dg-dash="1"`, dashOn(), "つなぎ線を点線", "折り返しの運行どうしをつなぐ線を点線にする（重なった線を見分けやすく）", !planOn() && !fixedPlan)) : "",
        group("", `<button data-dg-zoom="1.25" title="時間の幅を広げる（Ctrl+ホイールでも）">拡大</button><button data-dg-zoom="0.8" title="時間の幅を縮める（Ctrl+ホイールでも）">縮小</button>`
          + `<button data-dg-settings="1" class="${settingsOpen ? "primary" : ""}" aria-expanded="${settingsOpen}">設定</button>`)
      ];
      const more = !settingsOpen ? [] : [
        group("列車", ["上りのみ", "下りのみ"].map((f) => toggle(`data-filter="${f}"`, f === shown, f, `${f}の列車を出す`)).join("")),
        group("大きさ", `${step("minPx", "1分の幅", "px")} ${step("stationPx", "駅の間隔", "px")} ${view.split ? step("trackPx", "番線の段", "px") : ""}
          <button data-dg-reset="1" title="大きさの設定を最初に戻す">元に戻す</button>`),
        simpleOn() ? group("時刻表だけ", toggle(`data-dg-time="1"`, timeOn(), "時刻", "所定時刻の分を駅ごとに出す")) : ""
      ];
      const html = [bar, more].filter((l) => l.length).map((l) => `<span class="dg-line">${l.join("")}</span>`).join("");
      if (filter.dataset.html === html) return;
      // 作り直しても、キーボードで続けて押せるように、同じボタンにフォーカスを戻す（マウスで押したときは戻さない。単体の画面の上の帯が濃いまま残るため）
      const at = filter.contains(document.activeElement) && document.activeElement.matches(":focus-visible") ? [...document.activeElement.attributes].filter((x) => /^data-/.test(x.name)) : [];
      filter.innerHTML = html; filter.dataset.html = html;
      if (at.length) filter.querySelector(at.map((x) => `[${x.name}="${CSS.escape(x.value)}"]`).join(""))?.focus({ preventScroll: true });
    }
    if (filter) {
      filter.addEventListener("click", (ev) => {
        const b = ev.target.closest("button");
        if (!b) return;
        const v = cur();
        if (b.dataset.dgSettings) { settingsOpen = !settingsOpen; drawFilter(); return; }
        if (b.dataset.dgStep || b.dataset.dgZoom || b.dataset.dgReset) view.follow = false; // 大きさを変えたら追従を止める
        if (b.dataset.filter) {
          shown = b.dataset.filter;
          try { localStorage.setItem("gokkoDiagramFilter", shown); } catch (e) {}
        } else if (b.dataset.dgStep) {
          const k = b.dataset.dgStep, dir = Number(b.dataset.dgDir);
          const inc = k === "pastMin" || k === "futureMin" ? 5 : Math.max(1, Math.round(v[k] * 0.15));
          v[k] = clamp(k, v[k] + dir * inc);
        } else if (b.dataset.dgZoom) zoom(Number(b.dataset.dgZoom));
        else if (b.dataset.dgReset) view[view.split ? "d" : "n"] = { ...DEFAULTS[view.split ? "d" : "n"], plan: v.plan, day: v.day, dash: v.dash, simple: v.simple, order: v.order, time: v.time };
        else if (b.dataset.dgPlan) v.plan = !planOn();
        else if (b.dataset.dgDash) v.dash = !dashOn();
        else if (b.dataset.dgTime) v.time = !timeOn();
        else if (b.dataset.dgContent) { v.simple = b.dataset.dgContent === "simple"; v.order = b.dataset.dgContent === "order"; }
        else if (b.dataset.dgDay) { v.day = !dayOn(); jumpNow = v.day; }
        else if (b.dataset.dgNow) { view.follow = true; save(); scrollToNow(); drawFilter(); return; }
        else if (b.dataset.dgDetail) { view.split = !view.split; jumpNow = dayOn(); }
        else return;
        redraw();
      });
    }
    // 拡大・縮小は時間の幅だけ（文字を含む全体の大きさは、司令用管理画面の枠の表示倍率で変える）
    function zoom(f) {
      const v = cur();
      v.minPx = clamp("minPx", v.minPx * f);
    }
    box.addEventListener("wheel", (ev) => {
      if (!ev.ctrlKey) return;
      ev.preventDefault();
      view.follow = false;
      zoom(ev.deltaY < 0 ? 1.1 : 1 / 1.1);
      redraw();
    }, { passive: false });
    drawFilter();

    // 縦の並び。駅ごとに、名前の線（y）と、番線の段（rows: 番線 → y）、上端・下端（駅間の線をつなぐところ）
    function layout(d) {
      const stations = [...d.stations].sort((a, b) => a.y - b.y);
      const c = cur();
      const left = view.split ? 132 : 92;
      const rowsOf = (s) => (view.split && s.control && s.tracks && s.tracks.length > 0 ? s.tracks : []);
      const band = {};
      // 単線区間（藤江〜水越など）の駅と駅の間は、駅間のスペースを空ける（番線の段が続いて見にくくならないように。列番もここに書く）
      const zoneOf = new Map(stations.map((s) => [s.id, s.y]));
      const singles = (d.sections || []).map((x) => [zoneOf.get(x.a), zoneOf.get(x.b)])
        .filter(([a, b]) => a != null && b != null).map(([a, b]) => [Math.min(a, b), Math.max(a, b)]);
      const singleGap = (z1, z2) => singles.some(([a, b]) => a <= z1 && z2 <= b);
      const extra = view.split ? 3 * c.trackPx : c.stationPx;
      let y = TOP, prev = null;
      for (const s of stations) {
        if (prev && singleGap(prev.y, s.y)) y += extra;
        prev = s;
        const tracks = rowsOf(s);
        const rows = {};
        // 番線の段がある駅（詳細表示）: 段だけを並べ、駅名は段の真ん中の横に書く（駅の線は引かない）
        tracks.forEach((t, i) => { rows[t] = y + i * c.trackPx; });
        const bottom = tracks.length ? y + (tracks.length - 1) * c.trackPx : y;
        band[s.y] = { s, y: tracks.length ? (y + bottom) / 2 : y, rows, top: y, bottom };
        y = bottom + c.stationPx;
      }
      const height = y - c.stationPx + BOTTOM;
      // 駅と駅の間（駅の線・番線の段にかからない所）。上の駅のいちばん下の段から、下の駅の線まで。
      // 通常表示は駅の間隔が狭いので、進路を扱わない駅（細い線）はまたいでよいことにし、扱う駅と扱う駅の間で数える
      const ordered = stations.map((s) => band[s.y])
        .filter((b, i, all) => view.split || b.s.control || i === 0 || i === all.length - 1);
      const pad = (b) => (Object.keys(b.rows).length ? c.trackPx / 2 : 0); // 番線の段のある駅は、段を囲む帯の外から
      const gaps = ordered.slice(1).map((b, i) => [ordered[i].bottom + pad(ordered[i]), b.top - pad(b)]);
      const zones = stations.map((s) => s.y);
      const now = new Date(d.now).getTime();
      const day = dayOn(), sp = GokkoClock.speed(), minPx = c.minPx; // あとで設定が変わっても、この配置の幅のまま
      // 終日表示の左端: 今の運用日の 3時（3時前なら前の日の 3時）
      const since = fold(GokkoClock.daySec(now)) - DAY_FROM;
      // 終日表示の左端はミリ秒で丸める（毎秒の計算の小さな誤差で座標の文字が変わり、図を全部作り直さないように）
      const t0 = day ? Math.round(now - since / sp * 1000) : now - c.pastMin * 60000;
      const t1 = day ? t0 + DAY_LEN / sp * 1000 : now + c.futureMin * 60000;
      const w = left + (t1 - t0) / 60000 * c.minPx + RIGHT;
      // 時刻表の時刻（ロープレ時刻のその日の秒）→ 実際の時刻。終日表示はその運用日の中（3時前は 24時過ぎ）、ふだんは今にいちばん近いその時刻
      const gameMs = (sec) => {
        if (!day) return GokkoClock.msFromDaySec(sec);
        return t0 + (fold(sec) - DAY_FROM) / sp * 1000;
      };
      // 3時をまたいで続けた秒（follow の値。27時過ぎもある）→ 実際の時刻
      const runMs = (sec) => (day ? t0 + (sec - DAY_FROM) / sp * 1000 : gameMs(sec));
      const dayMs = DAY / sp * 1000;
      // 実際の時刻 ms を、ref にいちばん近い日のその時刻にする
      const nearMs = (ms, ref) => (day ? ms + Math.round((ref - ms) / dayMs) * dayMs : ms);
      // 図に出す位置: その時刻の幅（a〜b）が図に入る、24時間ずつのずらし（翌朝に入る分は左端にも、朝の3時台は右端にも）
      const copies = (a, b) => (day ? [0, -dayMs, dayMs] : [0]).filter((o) => b + o >= t0 && a + o <= t1);
      // ゾーンと番線から縦の位置。駅ちょうどなら番線の段（番線が分からなければ駅の線）、駅間なら前後の駅の端をつなぐ
      function yOf(z, track) {
        const b = band[z];
        if (b) return track != null && b.rows[String(track)] != null ? b.rows[String(track)] : b.y;
        let i = zones.findIndex((x) => x > z);
        if (i <= 0) return band[zones[i < 0 ? zones.length - 1 : 0]].y;
        const a = band[zones[i - 1]], c = band[zones[i]];
        return a.bottom + (z - zones[i - 1]) / (zones[i] - zones[i - 1]) * (c.top - a.bottom);
      }
      // 番線の段のある駅（詳細表示）: 駅の中は、着・発の時刻で番線の段と駅の端（いちばん上・下の段）の間を縦にまっすぐ動き、
      // 駅の端から次の駅へ斜めに出る（番線の段から斜めに出ると、ほかの段を横切り、駅を出る時刻が発時刻からずれて見えるため）。
      // pts は { t, y: 画面の縦, z: ゾーン }。駅のゾーンちょうどの点の前後に、同じ時刻の駅の端の点を足す
      function bend(pts) {
        const out = [];
        pts.forEach((p, i) => {
          const b = band[p.z], rows = b && Object.keys(b.rows).length > 0, prev = pts[i - 1], next = pts[i + 1];
          const edge = (o) => (o.z > p.z ? b.bottom : b.top);
          if (rows && prev && prev.z !== p.z && edge(prev) !== p.y) out.push({ t: p.t, y: edge(prev), z: p.z });
          out.push(p);
          if (rows && next && next.z !== p.z && edge(next) !== p.y) out.push({ t: p.t, y: edge(next), z: p.z });
        });
        return out;
      }
      return {
        stations, band, gaps, names: [], left, w, height, now, t0, t1, y: yOf, bend, minPx: c.minPx, day, gameMs, runMs, nearMs, copies,
        fit: !day && !view.split && isDefault(view.n, DEFAULTS.n), // 通常表示を元のままにしているときは、画面の幅に合わせる
        x: (t) => left + (new Date(t).getTime() - t0) / 60000 * minPx,
        t: (x) => t0 + (x - left) / minPx * 60000
      };
    }

    const visible = (tr) => shown === "全部" || (shown === "上りのみ" ? tr.direction === "上り" : tr.direction === "下り");

    // 列車ごとの、駅にいる時間（着〜発。通過は一瞬）と、その駅の番線
    function occupancy(d) {
      const list = [];
      for (const tr of d.trains) {
        const tracks = trackMap(tr);
        const pts = [...tr.history, ...tr.forecast].map((p) => ({ t: new Date(p.t).getTime(), y: p.y, track: p.row ?? tracks[p.y] }));
        let cur = null;
        for (const p of pts) {
          const atStation = Number.isInteger(p.y) && p.y % 2 === 0;
          if (cur && cur.y === p.y && cur.track === p.track) { cur.end = Math.max(cur.end, p.t); cur.start = Math.min(cur.start, p.t); continue; }
          if (cur) list.push(cur);
          cur = atStation ? { train: tr.train, tr, y: p.y, track: p.track, start: p.t, end: p.t } : null;
        }
        if (cur) list.push(cur);
      }
      return list.filter((o) => o.track != null);
    }

    // 同じ駅・同じ番線に、時間の重なる2本（番線の競合）
    function conflicts(d) {
      const occ = occupancy(d);
      const out = [];
      for (let i = 0; i < occ.length; i++)
        for (let j = i + 1; j < occ.length; j++) {
          const a = occ[i], b = occ[j];
          if (a.train === b.train || a.y !== b.y || a.track !== b.track) continue;
          const start = Math.max(a.start, b.start), end = Math.min(a.end, b.end);
          if (start <= end) out.push({ y: a.y, track: a.track, trains: [a.train, b.train], start, end });
        }
      return out;
    }

    // 段の名前: 数字なら「N番線」、入換線などは「X線」
    const rowName = (t) => (/^\d+$/.test(String(t)) ? `${t}番線` : `${t}線`);

    function trackMap(tr) {
      const m = {};
      for (const x of tr.tracks || []) m[x.y] = String(x.track);
      for (const x of tr.markers) if (x.track != null) m[x.y] = String(x.track);
      return m;
    }

    // 計画の線: 時刻表にあって、いま走っていない列車（途中で列番が変わる列車は、変わる前の列番も走り終えたものとする）。
    // 細く薄い実線（時刻表だけのときは濃く）で、走っている列車の線・◆・競合の帯の下に描く。押したりはできない。
    // 走っている列車がこのあと受け持つ列車（途中で変わったあとの列番・折り返したあとの運行）と、そこまでのつなぎ線は、少し濃く描く
    const gameSec = (v) => {
      const m = /^(\d{1,2}):(\d{2})(?::(\d{2}))?$/.exec(v || "");
      return m ? Number(m[1]) * 3600 + Number(m[2]) * 60 + Number(m[3] || 0) : null;
    };
    function planLines(d, L) {
      const runBy = new Map(d.trains.map((t) => [t.train, t]));
      const running = new Set(runBy.keys());
      const isFar = (no) => !!(runBy.get(no) || {}).far; // 先の列車（指示を入れた・◆の窓で開いている）。まだ走っていないので、前の列車の線もつなぎも残す
      for (const t of plan) if (t.next && runBy.has(t.next) && !isFar(t.next)) running.add(t.train);
      const byNo = new Map(plan.map((t) => [t.train, t]));
      // 走っている列車のこのあと（まだ走っていないもの）
      const own = new Set();
      for (const name of runBy.keys()) {
        const t = byNo.get(name);
        for (const n of t ? [t.next, t.turn && t.turn.number] : []) if (n && byNo.has(n) && !running.has(n)) own.add(n);
      }
      const clip = `clip-path="url(#dg-plan-clip)" pointer-events="none"`;
      const out = [`<defs><clipPath id="dg-plan-clip"><rect x="${L.left}" y="0" width="${L.w - RIGHT - L.left}" height="${L.height}"/></clipPath></defs>`,
        `<g ${clip}${simpleOn() ? "" : ` opacity="0.32"`}>`];
      const outOwn = [`<g ${clip} opacity="0.65">`];
      for (const t of plan) {
        if (running.has(t.train) || !visible(t)) continue;
        const pts = [];
        let last0 = null; // 前の点の秒（3時をまたいでも続ける）
        // 途中の駅で列番が変わる列車（1178 → 回1178 など）は、その駅の停車を次の列番の線だけに引く（二重にならないように）
        const nx = t.next && byNo.get(t.next), last = t.stops[t.stops.length - 1];
        const handOver = nx && nx.stops[0].y === last.y;
        for (const s of t.stops)
          for (const v of handOver && s === last ? [s.arr || s.dep] : s.arr && s.dep && s.arr !== s.dep ? [s.arr, s.dep] : [s.dep || s.arr]) {
            const sec = gameSec(v);
            if (sec != null) pts.push({ t: L.runMs(last0 = follow(last0, sec)), y: L.y(s.y, s.track), z: s.y });
          }
        if (pts.length < 2) continue;
        planLine(own.has(t.train) ? outOwn : out, L.bend(pts), TYPE_COLORS[t.type] || "var(--text)", t.train, L, simpleOn() ? 1.6 : 1.1);
      }
      // 運行のつなぎ: 終点に着いてから、折り返して次の列車として出るまで、その番線の上を横線でつなぐ。
      // 入換で番線が変わるときは、入換の時刻で次の番線に移る。折り返したあとの列車がもう走っていれば引かない（路線の外で折り返す列車は、つなげない）。
      // 走っている列車からのつなぎは、終点に着く見込み（遅れていればその分あと。もう着いていれば今）から引く
      const links = [];
      for (const a of plan) {
        const b = a.turn && byNo.get(a.turn.number);
        if (!b) continue;
        const end = a.stops[a.stops.length - 1], start = b.stops[0];
        if (end.y !== start.y) continue;
        const ta = gameSec(end.arr || end.dep), tb = gameSec(start.dep || start.arr);
        if (ta == null || tb == null) continue;
        const sec0 = fold(ta), gap = turnGap(sec0, fold(tb)), ra = runBy.get(a.train);
        let base = L.runMs(sec0), x0 = base; // base: 時刻表の着
        if (ra) {
          const fl = ra.forecast[ra.forecast.length - 1], real = fl && fl.y === end.y ? new Date(fl.t).getTime() : L.now;
          base = L.nearMs(base, real); // 走っている列車は、走っている日の時刻にする（3時を過ぎると図の日付が変わるため）
          x0 = Math.max(base, real);
        }
        const x1 = base + gap * 1000 / GokkoClock.speed();
        if (x1 < x0) continue;
        const turnSec = a.turn.how === "入換" ? gameSec(a.turn.time) : null;
        const xm = turnSec != null ? Math.min(x1, Math.max(x0, base + (follow(sec0, turnSec) - sec0) * 1000 / GokkoClock.speed())) : x1;
        links.push({ a, b, end, start, x0, x1, xm, via: turnSec != null ? a.turn.via : null });
      }
      // 引上線を通る入換（新野崎の5番線、大道寺のY線など）: 着いてから1分ほどで引上線へ。ただし引上線に前の列車がいれば、その列車が出たら。
      // 時刻表の入換の時刻は、引上線から出る番線へ入る時刻
      // 入換は、かかる時間（Stations.json の shuntSeconds。書いていなければ 75 秒）で斜めに引く。入換の時刻はその動き出し
      const sp = GokkoClock.speed(), minute = 60000 / sp, lastLeave = new Map();
      const move = (y, from, to) => ((shuntSec[y] || {})[`${from}>${to}`] ?? 75) * 1000 / sp;
      for (const k of links) {
        k.dOut = k.via != null ? move(k.end.y, k.end.track, k.via) : 0;
        k.dIn = move(k.end.y, k.via ?? k.end.track, k.start.track);
      }
      for (const k of links.filter((k) => k.via != null).sort((p, q) => p.x0 - q.x0)) {
        const key = `${k.end.y}:${k.via}`;
        k.xp = Math.max(k.x0 + minute, lastLeave.get(key) ?? -Infinity);
        k.xm = Math.max(k.xm, k.xp + k.dOut);
        lastLeave.set(key, k.xm + k.dIn); // 出る番線に入りきったら、引上線は空く
      }
      for (const { a, b, end, start, x0, x1, xm, xp, via, dOut, dIn } of links) {
        const ra = runBy.get(a.train);
        if ((running.has(a.train) && !ra) || (running.has(b.train) && !isFar(b.train)) || (!visible(a) && !visible(b))) continue;
        const ya = L.y(end.y, end.track), yb = L.y(start.y, start.track);
        const here = ra && ra.forecast[0];
        let pts;
        if (via != null && here && here.y === end.y && here.row != null && String(here.row) === String(via)) {
          // もう引上線に入っている: 今から、引上線 → 出る番線
          const yv = L.y(end.y, via), xi = Math.min(Math.max(xm, L.now), x1);
          pts = [{ t: L.now, y: yv }, { t: xi, y: yv }, { t: Math.min(xi + dIn, x1), y: yb }, { t: x1, y: yb }];
        } else if (via != null) {
          const yv = L.y(end.y, via), xi = Math.min(xm, x1), xe = Math.min(xi + dIn, x1);
          pts = [{ t: x0, y: ya }, { t: xp, y: ya }, { t: Math.min(xp + dOut, xi), y: yv }, { t: xi, y: yv }, { t: xe, y: yb }, { t: x1, y: yb }];
        } else if (ya !== yb) pts = [{ t: x0, y: ya }, { t: xm, y: ya }, { t: Math.min(xm + dIn, x1), y: yb }, { t: x1, y: yb }];
        else pts = [{ t: x0, y: ya }, { t: x1, y: yb }];
        for (const o of L.copies(x0, x1)) (ra ? outOwn : out).push(`<polyline points="${pts.map((p) => `${L.x(p.t + o).toFixed(1)},${p.y.toFixed(1)}`).join(" ")}" fill="none" stroke="${TYPE_COLORS[a.type] || "var(--text)"}" stroke-width="1.6"${dashOn() ? ` stroke-dasharray="3 3"` : ""}/>`);
      }
      out.push(`</g>`, ...outOwn, `</g>`, `<g ${clip}>`, ...L.names.map((n) => n.label), `</g>`);
      return out.join("");
    }
    // ---- 先の列車の◆ ----
    // 走っている列車・出現前の列車（d.trains）のほかも、これから通る駅には◆を置き、同じように操作できるようにする（指示は列番と駅で覚えるので、
    // 走り始めたときに効く）。終日の列車の◆は数千個になるので、計画の線（1回だけ読む）から画面の側で作り、見えている所の前後だけを描く。
    // 指示を入れた列車と、◆の窓で開いている列車は、サーバーが d.trains に入れて返す（far）
    const farOn = () => !readOnly && diaMode && planWanted() && !orderOn();
    let farBy = new Map(); // 列番 → 列車（d.trains と同じ形。◆だけ）
    let farMarks = [];     // すべての◆ { tr, m, mi }（時刻の順）
    let farDrawn = null;   // 描いてある横の範囲（図の座標）
    let farQueued = false;
    function buildFar(d, L) {
      farBy = new Map();
      farMarks = [];
      if (!farOn() || !plan) return;
      const byNo = new Map(plan.map((t) => [t.train, t]));
      const name = new Map(d.stations.map((s) => [s.y, s]));
      const real = d.trains.filter((t) => !t.far);
      const skip = new Set(d.trains.map((t) => t.train));
      for (const t of plan) if (t.next && real.some((r) => r.train === t.next)) skip.add(t.train); // 列番が変わる前。もう走り終えた
      // 走っている列車がこのあと受け持つ列車は、時刻を過ぎていても（遅れて）これから走る
      const chain = new Set();
      for (const r of real)
        for (let t = byNo.get(r.train), k = 0; t && k < 10; k++) {
          const no = t.next || (t.turn && t.turn.number);
          if (!no || chain.has(no)) break;
          chain.add(no);
          t = byNo.get(no);
        }
      const late = L.now - 3 * 3600000 / GokkoClock.speed(), dayMs = DAY * 1000 / GokkoClock.speed();
      for (const t of plan) {
        if (skip.has(t.train)) continue;
        const marks = t.stops.filter((s) => s.mark);
        if (!marks.length) continue;
        const tr = { train: t.train, type: t.type, direction: t.direction, far: true, markers: [] };
        let last = null, first = null;
        const times = new Map();
        for (const s of t.stops) {
          const a = gameSec(s.arr), b = gameSec(s.dep);
          if (a == null && b == null) continue;
          const arr = last = follow(last, a ?? b), dep = last = follow(last, b ?? a);
          times.set(s, [L.runMs(arr), L.runMs(dep)]);
          if (s.mark && first == null) first = L.runMs(dep);
        }
        if (first == null) continue;
        const own = chain.has(t.train) && first >= late;
        for (const s of marks) {
          const tm = times.get(s);
          if (!tm) continue;
          const start = s.mark === 1, terminal = s.y === t.end;
          let [arr, dep] = start ? [tm[1], tm[1]] : tm;
          // これから通る駅だけ。3時台は左端と右端の両方にあるので、過ぎた朝の3時台は、右端（翌朝）のほうに置く
          if (dep < L.now && !own) { arr += dayMs; dep += dayMs; }
          if (arr > L.t1) continue;
          const st = name.get(s.y), o = ((planTracks[s.y] || {})[t.direction]) || { all: [], start: [] };
          const options = start ? o.start : o.all;
          const m = { stationId: st.id, name: st.name, y: s.y, t: arr, arriveAt: arr, leaveAt: terminal ? null : dep, stops: !start && (terminal || dep - arr >= 1),
            source: "計画", editable: true, draggable: !terminal, terminal, track: s.track, trackSource: "ダイヤ", options, changeable: options.length > 1,
            stopType: terminal || dep - arr >= 1 ? "停車" : "通過",
            status: own ? "この列車になる前（前の列車が走っています）" : first < L.now && first + dayMs > L.t1 ? "走っていません（始発の時刻を過ぎています）" : "まだ走っていません（先の列車）" };
          farMarks.push({ tr, m, mi: tr.markers.length });
          tr.markers.push(m);
        }
        if (tr.markers.length) farBy.set(t.train, tr);
      }
      farMarks.sort((p, q) => p.m.t - q.m.t);
    }
    // 見えている所の前後だけ◆を描く（スクロールで描いた範囲を出たら描き直す）
    function drawFar(force) {
      const g = box.querySelector("g[data-far]"), L = lastL;
      if (!g || !L || dragging) return;
      const w = box.clientWidth, x0 = box.scrollLeft, x1 = x0 + w; // 図の座標は、スクロール位置と同じ
      if (!force && farDrawn && x0 >= farDrawn[0] && x1 <= farDrawn[1]) return;
      farDrawn = [x0 - w / 2, x1 + w / 2];
      const ta = L.t(farDrawn[0]), tb = L.t(farDrawn[1]), out = [];
      for (const { tr, m, mi } of farMarks) {
        if (m.t > tb) break;
        if ((m.leaveAt ?? m.t) < ta || !visible(tr)) continue;
        markerSvg(out, tr, m, mi, 0, L);
      }
      const html = out.join("");
      if (g.dataset.html !== html) { g.innerHTML = html; g.dataset.html = html; }
    }
    function queueFar() {
      if (farQueued) return;
      farQueued = true;
      requestAnimationFrame(() => { farQueued = false; drawTimes(false); drawFar(false); });
    }

    // 進路の順番の表示: 列車ごとの、後ろへずらす量（分）。遅れを5分きざみに切り上げ、いちばん大きかった値を覚えて固定する
    // （遅れが少し増えたり縮んだりしても、線は動かさない。5分の区切りを越えたときだけ、次の5分の位置へ移す）
    const heldShift = new Map();
    // 進路の順番（ダイヤ＋手直し）の表示: 走っている列車は、サーバーの調整したダイヤ（運転順序の計画）の時刻で引く。
    // まだ走っていない列車は、時刻表の線（計画）を、進路を取る順番どおりに並べ直して引く。
    // ・走っている列車は、遅れ（heldShift）の分だけ線全体を後ろへずらす
    // ・単線区間の走行順（d.sections）: 先の列車が区間を通り終えるまで（同じ向きなら先の列車がその駅を出たあと、逆向きなら着いたあと）入らない
    // ・駅の出発順序（d.orders の departRank）: 同じ向きの先の列車が出たあとに出る
    // ・列番の変わる列車・折り返しの後運用: 前の列車が着いてから出る
    // 順番に合わない列車は、その駅の発から後ろを遅らせる（駅で待つ線になる）。順番と遅れだけで決まるので、見込みの時刻が動いても線は動かない
    function orderLines(d, L) {
      const runBy = new Map(d.trains.map((t) => [t.train, t]));
      const zoneOf = new Map(d.stations.map((s) => [s.id, s.y]));
      // 3時より前は前の日の続き（24時過ぎ）として数え、3時をまたぐ列車は 27時過ぎへ続ける（follow）
      const P = new Map();
      for (const t of plan) {
        const stops = [];
        let last = null;
        for (const s of t.stops) {
          const a = gameSec(s.arr), dp = gameSec(s.dep);
          if (a == null && dp == null) continue;
          const arr = follow(last, a ?? dp), dep = last = follow(arr, dp ?? a);
          stops.push({ y: s.y, track: s.track, arr, dep: Math.max(arr, dep), hasArr: a != null, planArr: arr, planDep: Math.max(arr, dep) });
        }
        if (stops.length >= 2) P.set(t.train, { t, stops });
      }
      // 走っている列車: サーバーの調整したダイヤ（r.adjusted。運転順序の計画）の着・発で引く。サーバーが運転で使う順そのものなので、
      // 下の並べ直し・遅れのずらしはしない。調整したダイヤのない駅（通った駅）は時刻表のまま、その先の駅は最後の駅のずれを足す
      const adjustedX = new Set();
      for (const [name, r] of runBy) {
        const x = P.get(name);
        if (!x || !r.adjusted || !r.adjusted.length) continue;
        const byY = new Map(r.adjusted.map((a) => [a.y, a]));
        let shift = null;
        for (const s of x.stops) {
          const a = byY.get(s.y);
          if (a) {
            s.arr = follow(s.planArr, a.arr);
            s.dep = Math.max(s.arr, follow(s.planDep, a.dep));
            shift = s.dep - s.planDep;
          } else if (shift != null) { s.arr = s.planArr + shift; s.dep = s.planDep + shift; }
        }
        adjustedX.add(x);
        heldShift.delete(name);
      }
      for (const [name, r] of runBy) {
        if (adjustedX.has(P.get(name))) continue;
        const step = r.delay >= 1 ? Math.ceil(r.delay / 5) * 5 : 0;
        if (step > (heldShift.get(name) || 0)) heldShift.set(name, step);
      }
      for (const [name, x] of P) {
        const m = (heldShift.get(name) || 0) * 60;
        if (m) for (const s of x.stops) { s.arr += m; s.dep += m; }
      }
      const at = (x, y) => (x ? x.stops.findIndex((s) => s.y === y) : -1);
      // 列車 x の k 番目の駅の発を need まで遅らせ、その先も同じだけ遅らせる
      function push(x, k, need) {
        const s = x.stops[k];
        let dt = need - s.dep;
        if (dt > 18 * 3600) dt -= DAY; // 先の列車は 3時をまたいで 27時過ぎ、この列車は 3時過ぎ（同じ時間帯）
        if (!(dt > 0.5) || dt > 6 * 3600) return false; // 6時間より離れたものは、別の時間帯の列車として見ない
        s.dep += dt;
        if (k === 0 && !s.hasArr) s.arr = s.dep;
        for (let j = k + 1; j < x.stops.length; j++) { x.stops[j].arr += dt; x.stops[j].dep += dt; }
        return true;
      }
      // 順番の決まり: { x, k, need: () => 秒 }（x の k 番目の駅の発は need 以降）
      const rules = [];
      for (const sec of d.sections || []) {
        const ya = zoneOf.get(sec.a), yb = zoneOf.get(sec.b);
        if (ya == null || yb == null) continue;
        const names = (sec.trains || []).map((t) => t.train);
        names.forEach((q, i) => {
          const xq = P.get(q), ia = at(xq, ya), ib = at(xq, yb);
          if (ia < 0 || ib < 0) return;
          const entry = ia < ib ? ya : yb, k = Math.min(ia, ib);
          for (const p of names.slice(0, i)) {
            const xp = P.get(p), ja = at(xp, ya), jb = at(xp, yb), pe = at(xp, entry);
            if (ja < 0 || jb < 0 || pe < 0) continue;
            const same = (ja < jb) === (ia < ib);
            rules.push({ x: xq, k, need: () => (same ? xp.stops[pe].dep : xp.stops[pe].arr) });
          }
        });
      }
      for (const o of d.orders || []) {
        const y = zoneOf.get(o.station);
        if (y == null) continue;
        const rows = [...(o.trains || []), ...(o.planned || [])].filter((t) => !t.ends && t.departRank != null && t.departRank < 2147483647);
        for (const dir of ["上り", "下り"]) {
          const list = rows.filter((t) => t.direction === dir).sort((a, b) => a.departRank - b.departRank);
          for (let i = 1; i < list.length; i++) {
            const xp = P.get(list[i - 1].train), xq = P.get(list[i].train), kp = at(xp, y), kq = at(xq, y);
            if (kp >= 0 && kq >= 0) rules.push({ x: xq, k: kq, need: () => xp.stops[kp].dep });
          }
        }
      }
      for (const x of P.values()) {
        const last = x.stops[x.stops.length - 1];
        for (const [no, keepGap] of [[x.t.next, true], [x.t.turn && x.t.turn.number, false]]) {
          const b = no && P.get(no);
          if (!b || b.stops[0].y !== last.y) continue;
          // 列番が変わるだけなら時刻表の間隔のまま。折り返しは、時刻表の間隔か3分の短いほうがあれば出られる
          const gap = Math.max(0, turnGap(last.planArr, b.stops[0].planDep)), need = keepGap ? gap : Math.min(gap, 180);
          rules.push({ x: b, k: 0, need: () => last.arr + need });
        }
      }
      for (let pass = 0; pass < 12; pass++) {
        let changed = false;
        for (const r of rules) if (!adjustedX.has(r.x) && push(r.x, r.k, r.need())) changed = true;
        if (!changed) break;
      }

      const clip = `clip-path="url(#dg-plan-clip)" pointer-events="none"`;
      const out = [`<defs><clipPath id="dg-plan-clip"><rect x="${L.left}" y="0" width="${L.w - RIGHT - L.left}" height="${L.height}"/></clipPath></defs>`, `<g ${clip}>`];
      // 折り返しのつなぎ（着いた番線 → 出る番線）
      for (const x of P.values()) {
        const b = x.t.turn && P.get(x.t.turn.number), last = x.stops[x.stops.length - 1];
        if (!b || b.stops[0].y !== last.y || (!visible(x.t) && !visible(b.t))) continue;
        const ta = L.runMs(last.arr), tb = ta + turnGap(last.arr, b.stops[0].dep) * 1000 / GokkoClock.speed();
        if (tb < ta) continue;
        const ya = L.y(last.y, last.track), yb = L.y(last.y, b.stops[0].track);
        const pts = ya === yb ? [[ta, ya], [tb, yb]] : [[ta, ya], [Math.max(ta, tb - 75000 / GokkoClock.speed()), ya], [tb, yb]];
        for (const o of L.copies(ta, tb)) out.push(`<polyline points="${pts.map(([t, y]) => `${L.x(t + o).toFixed(1)},${y.toFixed(1)}`).join(" ")}" fill="none" stroke="${TYPE_COLORS[x.t.type] || "var(--text)"}" stroke-width="1.4" opacity="0.6"${dashOn() ? ` stroke-dasharray="3 3"` : ""}/>`);
      }
      for (const [name, x] of P) {
        if (!visible(x.t)) continue;
        const nx = x.t.next && P.get(x.t.next), last = x.stops[x.stops.length - 1];
        const handOver = nx && nx.stops[0].y === last.y;
        const pts = [];
        for (const s of x.stops)
          for (const v of handOver && s === last ? [s.arr] : s.dep - s.arr >= 1 ? [s.arr, s.dep] : [s.dep])
            pts.push({ t: L.runMs(v), y: L.y(s.y, s.track), z: s.y });
        const sh = heldShift.get(name) || 0;
        planLine(out, L.bend(pts), TYPE_COLORS[x.t.type] || "var(--text)", sh ? `${name} +${sh}` : name, L, runBy.has(name) ? 2 : 1.3);
      }
      out.push(`</g>`);
      return out.join("");
    }
    // 3時台にかかる線は、左端と右端の両方に引く
    function planLine(out, pts, color, name, L, width = 1.1) {
      for (const o of L.copies(pts[0].t, pts[pts.length - 1].t))
        planLineAt(out, o ? pts.map((p) => ({ ...p, t: p.t + o })) : pts, color, name, L, width);
    }
    function planLineAt(out, pts, color, name, L, width) {
      out.push(`<polyline points="${pts.map((p) => `${L.x(p.t).toFixed(1)},${p.y.toFixed(1)}`).join(" ")}" fill="none" stroke="${color}" stroke-width="${width}"/>`);
      // 列番は、線の傾きに沿って斜めに: 見えている所で最初の斜めの所の始まりに置く（止まっているだけの線なら、いちばん左の点のそばに水平）
      const first = pts.find((p) => p.t >= L.t0 && p.t <= L.t1);
      if (!first) return;
      const strong = simpleOn();
      let at = first, ang = 0;
      for (let i = pts.indexOf(first); i + 1 < pts.length; i++) {
        const a = pts[i], b = pts[i + 1], dx = L.x(b.t) - L.x(a.t), dy = b.y - a.y;
        if (a.t > L.t1) break;
        if (a.t < L.t0 || Math.abs(dy) < 3 || dx <= 0) continue;
        at = a; ang = Math.atan2(dy, dx) * 180 / Math.PI;
        break;
      }
      const label = `<text transform="translate(${(L.x(at.t) + 4).toFixed(1)},${(at.y - 3).toFixed(1)})${ang ? ` rotate(${ang.toFixed(1)})` : ""}" ${strong ? `font-size="10" font-weight="600" paint-order="stroke" stroke="var(--panel, #fff)" stroke-width="3"` : `font-size="9"`} fill="${color}">${esc(name)}</text>`;
      if (strong) L.names.push({ x: L.x(at.t) + 4, y: at.y - 3, ang: ang * Math.PI / 180, w: textW(name), label }); // 線を全部引いてから、その上に書く
      else out.push(label);
    }

    // ---- 所定時刻（時刻表だけのとき） ----
    // 着は線の来る側、発は線の出る側の、線のない隅に書く。書くのは分だけで、ほかの時刻・列番と重なる所は省く
    // （拡大すれば出る。駅の点にカーソルを当てると、いつでも着・発の時刻が下に出る）。
    // 終日で数千個になるので、置き場所は配置が変わったときだけ計算し、見えている所の前後だけを描く
    let times = null, timesKey = "", timesPlan = null, timesDrawn = null;
    function buildTimes(L) {
      if (!simpleOn() || !plan) { times = null; timesKey = ""; return; }
      const key = [timeOn(), shown, view.split, L.t0, L.w, L.height, L.minPx, cur().stationPx, cur().trackPx].join();
      if (times && key === timesKey && plan === timesPlan) return;
      timesKey = key; timesPlan = plan; times = [];
      const CELL = 40, cells = new Map(); // 置いた文字（図の座標の四角）を、横 40px ごとに分けて覚える
      const each = (b, f) => { for (let i = Math.floor(b.x1 / CELL); i <= Math.floor(b.x2 / CELL); i++) if (f(i)) return true; return false; };
      const add = (b) => each(b, (i) => { if (!cells.has(i)) cells.set(i, []); cells.get(i).push(b); return false; });
      const hits = (b) => each(b, (i) => (cells.get(i) || []).some((o) => o.x1 < b.x2 && b.x1 < o.x2 && o.y1 < b.y2 && b.y1 < o.y2));
      for (const n of L.names) for (let k = 3; k < n.w; k += 6) {
        const x = n.x + Math.cos(n.ang) * k + Math.sin(n.ang) * 3, y = n.y + Math.sin(n.ang) * k - Math.cos(n.ang) * 3;
        add({ x1: x - 6, x2: x + 6, y1: y - 6, y2: y + 6 });
      }
      const labels = [], names = new Map(L.stations.map((s) => [s.y, s.name])), byNo = new Map(plan.map((t) => [t.train, t]));
      for (const t of plan) {
        if (!visible(t)) continue;
        const color = TYPE_COLORS[t.type] || "var(--text)", down = t.direction === "下り";
        const nx = t.next && byNo.get(t.next), end = t.stops[t.stops.length - 1];
        const handOver = nx && nx.stops[0].y === end.y; // 途中の駅で列番が変わる: その駅の発は、次の列番の時刻として書く（planLines と同じ）
        let last = null;
        for (const s of t.stops) {
          const a = gameSec(s.arr), b = handOver && s === end && a != null ? null : gameSec(s.dep);
          if (a == null && b == null) continue;
          const arr = last = follow(last, a ?? b), dep = last = follow(last, b ?? a);
          const y = L.y(s.y, s.track), ta = L.runMs(arr), tb = L.runMs(dep), both = a != null && b != null && a !== b;
          const say = both ? `着 ${s.arr}　発 ${s.dep}` : b == null ? `着 ${s.arr}` : `${a == null && s !== t.stops[0] ? "通過" : "発"} ${s.dep}`;
          const tip = `${t.train} ${names.get(s.y) || ""}${s.track != null ? ` ${rowName(s.track)}` : ""}: ${say}`;
          for (const o of L.copies(ta, tb)) {
            times.push({ x1: L.x(ta + o), x2: L.x(tb + o), y, tip });
            // 下りの線は右下へ進むので、発は右上・着は左下が空く。上りはその逆
            if (!timeOn()) continue;
            if (b != null) labels.push({ rank: both || s === t.stops[0] ? 0 : 2, sec: b, x: L.x(tb + o), y, right: true, up: down, color });
            if (both || b == null) labels.push({ rank: 1, sec: a, x: L.x(ta + o), y, right: false, up: !down, color });
          }
        }
      }
      // 始発・停車駅の発、着、通過の順に置く
      for (const q of labels.sort((p, r) => p.rank - r.rank)) {
        const text = String(Math.floor(q.sec / 60) % 60).padStart(2, "0"), w = text.length * 5.2;
        const x1 = q.right ? q.x + 4 : q.x - 4 - w, y = q.up ? q.y - 3 : q.y + 10;
        const at = { x1, x2: x1 + w, y1: y - 8, y2: y + 1 };
        if (hits(at)) continue;
        add(at);
        times.push({ x1, x2: x1 + w, y, text, color: q.color });
      }
    }
    function drawTimes(force) {
      const g = box.querySelector("g[data-times]"), L = lastL;
      if (!g || !L || dragging) return;
      const w = box.clientWidth, x0 = box.scrollLeft, x1 = x0 + w;
      if (!force && timesDrawn && x0 >= timesDrawn[0] && x1 <= timesDrawn[1]) return;
      timesDrawn = [x0 - w / 2, x1 + w / 2];
      const html = (times || []).filter((q) => q.x2 >= Math.max(L.left, timesDrawn[0]) && q.x1 <= Math.min(L.w, timesDrawn[1])).map((q) => (q.text
        ? `<text x="${q.x1.toFixed(1)}" y="${q.y.toFixed(1)}" fill="${q.color}" pointer-events="none">${q.text}</text>`
        : `<rect x="${(q.x1 - 4).toFixed(1)}" y="${(q.y - 5).toFixed(1)}" width="${(q.x2 - q.x1 + 8).toFixed(1)}" height="10" fill="transparent" stroke="none" data-tip="${esc(q.tip)}"/>`)).join("");
      if (g.dataset.html !== html) { g.innerHTML = html; g.dataset.html = html; }
    }

    // ◆1つ（停車駅は着と発の2つ）の SVG を out に足す。o は描く位置のずらし（ms）、obstacles は列番を置くときに避けるもの（渡せば足す）
    function markerSvg(out, tr, m, mi, o, L, obstacles) {
      const ms = (t) => new Date(t).getTime();
      const x = L.x(ms(m.t) + o), y = L.y(m.y, m.track);
      const fill = m.held ? "#c62828" : !m.editable ? "#999" : m.departAt ? "#e0a800" : "#3aa0d8";
      const dep = m.departAt ? `・発車時刻 ${hhmm(new Date(m.departAt).getTime(), true)}` : "";
      const tipText = `${tr.train} ${m.name}: ${m.track == null ? "通過" : m.track + "番線"}（${m.trackSource}）・${m.source} ${hhmm(new Date(m.t).getTime(), true)}${dep}（${m.status}）`
        + "　押すと別ウィンドウで番線・停車／通過・駅扱い・抑止・順序" + (m.draggable ? "　横にずらすと発車時刻（ダブルクリックで解除）" : "") + (view.split && m.changeable ? "　縦にずらすと番線" : "");
      // 停車駅は、着の◆（左半分）と発の◆（右半分）に分けて描く（運転課のダイヤグラムと同じ）。通過駅・終点は1つの◆
      const ta = m.arriveAt ? new Date(m.arriveAt).getTime() : null, td = m.leaveAt ? new Date(m.leaveAt).getTime() : null;
      const split = m.stops && !m.terminal && ta != null && td != null && td - ta >= 1000;
      const xa = split ? L.x(ta + o) : x, xd = split ? L.x(td + o) : x;
      if (obstacles) obstacles.push({ x1: xa, y1: y, x2: xd, y2: y, r: 3.5 }); // 小さい◆の大きさ（線から少し離した列番なら、◆の横を通れる）
      if (readOnly) return; // 読むだけの図は◆を出さない
      // ◆の窓（別ウィンドウ）で選んでいる◆は、丸で囲む
      if (popupOpen() && popup.train === tr.train && popup.stationId === m.stationId)
        out.push(`<circle cx="${xd}" cy="${y}" r="8" fill="none" stroke="var(--accent, #2563eb)" stroke-width="2" pointer-events="none"/>`);
      // ◆は小さく描き、押せる所（透明な◆）は前の大きさのまま。ずらすときは g ごと動かす。横にずらして発車時刻を決めるのは発の◆
      const g = (gx, shape, drag, tip) => {
        const hit = shape === "left" ? `M${gx},${y - 7} L${gx},${y + 7} L${gx - 7},${y} Z` : shape === "right" ? `M${gx},${y - 7} L${gx + 7},${y} L${gx},${y + 7} Z`
          : `M${gx},${y - 7} L${gx + 6},${y} L${gx},${y + 7} L${gx - 6},${y} Z`;
        const vis = shape === "left" ? `M${gx},${y - 4.5} L${gx},${y + 4.5} L${gx - 3.8},${y} Z` : shape === "right" ? `M${gx},${y - 4.5} L${gx + 3.8},${y} L${gx},${y + 4.5} Z`
          : `M${gx},${y - 4.5} L${gx + 3.8},${y} L${gx},${y + 4.5} L${gx - 3.8},${y} Z`;
        return `<g data-train="${esc(tr.train)}" data-station="${esc(m.stationId)}" data-mi="${mi}" data-drag="${drag ? 1 : 0}"
          data-x="${gx}" data-y="${y}" data-off="${o}" data-tip="${esc(tip)}" style="cursor:${view.split && m.changeable ? "move" : drag ? "ew-resize" : "pointer"}">`
          + `<path d="${hit}" fill="transparent"/>`
          + `<path d="${vis}" fill="${fill}" stroke="var(--panel, #fff)" stroke-width="0.8" pointer-events="none"/></g>`;
      };
      if (split) {
        out.push(g(xa, "left", false, `${tr.train} ${m.name}: 着 ${hhmm(ta, true)}　${tipText}`));
        out.push(g(xd, "right", m.draggable, `${tr.train} ${m.name}: 発 ${hhmm(td, true)}　${tipText}`));
      } else out.push(g(x, "full", m.draggable, tipText));
    }

    function render(d) {
      if (!d) return;
      diagram = d;
      if (!!d.diaMode !== diaMode) { diaMode = !!d.diaMode; drawFilter(); }
      wantVer = d.turnVersion ?? null;
      if (planWanted()) loadPlan();
      if (box.isConnected) updatePopup(d); // ◆の窓（別ウィンドウ）も最新に
      if (dragging) return; // ずらしている間は描き直さない
      const L = layout(d);
      // 終日表示では、駅名の列を左に固定した別の図にする（横にスクロールしても駅名が見えるように）
      const svgOpen = `<svg data-dg-main="1" viewBox="0 0 ${L.w} ${L.height}" ${L.fit ? `width="100%"` : `width="${L.w}" height="${L.height}"`} style="display:block${L.day ? `; flex:none; margin-left:-${L.left}px` : ""}">`;
      const parts = L.day ? [`<div style="display:flex; width:max-content">`] : [svgOpen];
      const labels = [];
      for (const s of L.stations) {
        const b = L.band[s.y];
        const rowTracks = Object.keys(b.rows);
        if (rowTracks.length) {
          // 駅の構内: 番線の段を囲む薄い帯（駅間と見分けられるように）と、段ごとの線。駅名は段の真ん中の横
          const pad = cur().trackPx / 2;
          parts.push(`<rect x="${L.left}" y="${b.top - pad}" width="${L.w - RIGHT - L.left}" height="${b.bottom - b.top + 2 * pad}" fill="var(--line)" opacity="0.18" pointer-events="none"/>`);
          labels.push(`<text data-band="${b.top - pad} ${b.bottom + pad} ${b.y}" x="${L.left - 46}" y="${b.y + 4}" text-anchor="end" font-size="11" fill="var(--text)" font-weight="600">${esc(s.name)}</text>`);
          labels.push(`<line x1="${L.left - 42}" x2="${L.left - 42}" y1="${b.top - pad + 2}" y2="${b.bottom + pad - 2}" stroke="var(--muted)" stroke-width="1"/>`);
        } else {
          parts.push(`<line x1="${L.left}" x2="${L.w - RIGHT}" y1="${b.y}" y2="${b.y}" stroke="var(--line)" stroke-width="${s.control ? 1.6 : 0.6}"/>`);
          labels.push(`<text x="${L.left - 6}" y="${b.y + 4}" text-anchor="end" font-size="11" fill="${s.control ? "var(--text)" : "var(--muted)"}" font-weight="${s.control ? 600 : 400}">${esc(s.name)}</text>`);
        }
        for (const t of rowTracks) {
          const ry = b.rows[t];
          parts.push(`<line x1="${L.left}" x2="${L.w - RIGHT}" y1="${ry}" y2="${ry}" stroke="var(--line)" stroke-width="0.8"/>`);
          labels.push(`<text x="${L.left - 6}" y="${ry + 3.5}" text-anchor="end" font-size="10" fill="var(--muted)">${esc(rowName(t))}</text>`);
        }
      }
      if (L.day) {
        const lines = parts.splice(1);
        parts.push(`<svg width="${L.left}" height="${L.height}" style="display:block; flex:none; position:sticky; left:0; z-index:1; background:var(--panel, #fff)">${labels.join("")}</svg>`, svgOpen, ...lines);
      } else parts.push(...labels);
      const every = L.minPx >= 40 ? 1 : L.minPx >= 10 ? 5 : 10; // 時刻を書く間隔（分）
      // 目盛りはロープレ時刻のちょうどの分に引く（横軸は実際の時刻なので、ロープレ時刻の1分ぶんの間隔で）
      const g0 = GokkoClock.daySec(L.t0), step = 60000 / GokkoClock.speed();
      const first = L.t0 + (Math.ceil(g0 / 60 - 1e-3) * 60 - g0) / GokkoClock.speed() * 1000;
      const axisTexts = [];
      for (let t = first; t <= L.t1; t += step) {
        const x = Math.round(L.x(t) * 100) / 100; // 時計の補正（数ミリ秒）で座標の文字が変わり、図を作り直さないように丸める
        const min = Math.round(GokkoClock.daySec(t) / 60) % 60, five = min % 5 === 0, half = min % 30 === 0;
        if (L.minPx < 8 && !five) continue;
        // 0分・30分の線は濃く太く（時刻を読む目安に）
        parts.push(half ? `<line x1="${x}" x2="${x}" y1="0" y2="${L.height}" stroke="var(--muted)" stroke-width="${min === 0 ? 1.6 : 1.2}" opacity="0.75"/>`
          : `<line x1="${x}" x2="${x}" y1="0" y2="${L.height}" stroke="var(--line)" stroke-width="${five ? 1 : 0.4}"/>`);
        if (min % every === 0) axisTexts.push(`<text x="${x.toFixed(1)}" y="${AXIS - 5}" text-anchor="middle" font-size="10" fill="var(--muted)">${hhmm(t)}</text>`);
      }
      // 今の線は毎秒動くので、比べる中身には入れず、あとで線の位置だけ書き換える（終日表示の大きな図を毎秒作り直さないように）
      // 今が3時台なら、右端の3時台にも引く
      const nowAt = L.copies(L.now, L.now);
      for (const o of nowAt) parts.push(`<line data-now="${o}" x1="0" x2="0" y1="0" y2="${L.height}" stroke="var(--danger)" stroke-width="1.2"/>`);
      // 時刻表だけのときは、走っている列車がいないものとして、全部の列車の計画の線を引く。進路の順番のときは、順番どおりに並べ直した線
      const simple = orderOn() || (readOnly && simpleOn()); // 実績・見込みを出さない
      const faint = simpleOn() ? ` opacity="0.4"` : "";
      if (planWanted() && plan) parts.push(orderOn() ? orderLines(d, L) : planLines(simpleOn() ? { ...d, trains: [] } : d, L));
      buildTimes(L);
      parts.push(`<g data-times="1" font-size="9.5" font-weight="600" paint-order="stroke" stroke="var(--panel, #fff)" stroke-width="2.5" style="font-variant-numeric:tabular-nums"></g>`); // 所定時刻（drawTimes）
      parts.push(`<g data-far="1"></g>`); // 先の列車の◆（drawFar）。走っている列車の線・◆の下

      // 番線の競合（詳細表示のとき、その番線の段に赤い枠つきの帯。短い重なりでも見えるように前後を少し広げ、線と◆の上に描く）
      const found = view.split && !simple ? conflicts(d).filter((c) => c.end >= L.t0) : [];
      const marks = [];
      for (const c of found) {
        const cy = L.y(c.y, c.track), h = Math.max(10, cur().trackPx);
        for (const o of L.copies(c.start, c.end)) {
          const x1 = Math.max(L.left, L.x(c.start + o) - 8), x2 = Math.min(L.w - RIGHT, L.x(c.end + o) + 8);
          marks.push(`<rect x="${x1}" y="${cy - h / 2}" width="${Math.max(4, x2 - x1)}" height="${h}" rx="3" fill="rgba(229,57,53,.25)" stroke="#e53935" stroke-width="1.5" pointer-events="none"/>`);
        }
      }

      const obstacles = [], labelQueue = []; // 列番を置くときに避けるもの（◆・ほかの列番）と、置く列番
      // 進路の順番（ダイヤ＋手直し）のときも、走っている列車の◆は出す。置く所は調整したダイヤ（tr.adjusted）の着・発。
      // 横にずらすと発車時刻（◆のずらし）、押すと◆の窓。サーバーが運転で使う順を、そのまま触れる（実績・見込みの線は引かない）
      const orderMarks = orderOn() && !simpleOn();
      const ms = (t) => new Date(t).getTime();
      d.trains.forEach((tr) => {
        if ((simple && !orderMarks) || !visible(tr)) return;
        const color = TYPE_COLORS[tr.type] || "var(--text)";
        if (orderMarks) {
          const adj = new Map((tr.adjusted || []).map((a) => [a.y, a]));
          tr.markers.forEach((m0, mi) => {
            const a = adj.get(m0.y);
            if (!a) return;
            // ◆の実際の時刻にいちばん近い日の、調整したダイヤの時刻（3時をまたぐ列車でも、着と発が別の日にならないように）
            const arr = L.nearMs(L.gameMs(a.arr), ms(m0.t)), dep = L.nearMs(L.gameMs(a.dep), arr);
            drawMarkers({ ...m0, t: m0.stops ? dep : arr, arriveAt: arr, leaveAt: dep }, mi);
          });
          return;
        }
        const tracks = trackMap(tr);
        const pts = (arr, o) => L.bend(arr.map((p) => ({ t: ms(p.t) + o, y: L.y(p.y, p.row ?? tracks[p.y]), z: p.y })))
          .map((p) => `${L.x(p.t).toFixed(1)},${p.y.toFixed(1)}`).join(" ");
        const { hist, fc } = smoothBetween(tr);
        const all = [...hist, ...fc], cur = fc[0] || hist[hist.length - 1]; // 見込みが空（着いたばかりなど）なら、実績の最後
        // 3時台にかかる列車は、左端と右端の両方に出す（o: 描く位置のずらし。ms）
        for (const o of all.length ? L.copies(ms(all[0].t), ms(all[all.length - 1].t)) : []) {
          if (hist.length > 1) parts.push(`<polyline points="${pts(hist, o)}" fill="none" stroke="${color}" stroke-width="2"${faint}/>`);
          if (fc.length > 1) parts.push(`<polyline points="${pts(fc, o)}" fill="none" stroke="${color}" stroke-width="1.6" stroke-dasharray="5 4"${faint}/>`);
          labelQueue.push({
            train: tr.train, color, nowX: L.x(L.now + o),
            at: { x: L.x(ms(cur.t) + o), y: L.y(cur.y, cur.row ?? tracks[cur.y]) },
            pts: all.map((p) => ({ x: L.x(ms(p.t) + o), y: L.y(p.y, p.row ?? tracks[p.y]) }))
          });
        }
        tr.markers.forEach((m, mi) => drawMarkers(m, mi));
        function drawMarkers(m, mi) {
          const at = [m.t, m.arriveAt, m.leaveAt].filter((t) => t != null).map(ms);
          for (const o of L.copies(Math.min(...at), Math.max(...at))) markerSvg(parts, tr, m, mi, o, L, obstacles);
        }
      });
      if (faint) { // 走っている列車の列番は、所定時刻と計画の線の列番も避ける（列番は今の近くに置くので、その前後だけ見る）
        const nowX = L.x(L.now), near = (x) => Math.abs(x - nowX) < 600;
        for (const q of times || []) if (q.text && near(q.x1)) obstacles.push({ x1: q.x1, y1: q.y - 3.5, x2: q.x2, y2: q.y - 3.5, r: 3 });
        for (const n of L.names) if (near(n.x)) obstacles.push({ x1: n.x, y1: n.y, x2: n.x + Math.cos(n.ang) * n.w, y2: n.y + Math.sin(n.ang) * n.w, r: 5 });
      }
      for (const q of labelQueue) parts.push(placeLabel(q, L, obstacles));
      parts.push(...marks);
      parts.push(L.day ? `</svg></div>` : `</svg>`);
      const notes = [];
      if (!simple && !simpleOn() && !d.trains.some(visible)) notes.push(`<div class="muted">表示する列車はいません</div>`);
      if (found.length > 0) {
        const name = (y) => (L.band[y] ? L.band[y].s.name : y);
        notes.push(`<div style="color:var(--danger); padding-top:4px"><b>番線の競合</b> ` + found.map((c) =>
          `${esc(name(c.y))} ${esc(rowName(c.track))}: ${esc(c.trains.join("・"))}（${hhmm(c.start, true)}〜${hhmm(c.end, true)}）`).join("／") + `</div>`);
      }
      const html = parts.join("");
      if (box.dataset.html !== html) { body.innerHTML = html; box.dataset.html = html; }
      drawAxis(L, axisTexts);
      const note = notes.join("");
      if (notesBox.dataset.html !== note) { notesBox.innerHTML = note; notesBox.dataset.html = note; }
      for (const line of box.querySelectorAll("line[data-now]")) {
        const x = L.x(L.now + Number(line.dataset.now));
        line.setAttribute("x1", x); line.setAttribute("x2", x);
      }
      lastL = L;
      if (jumpNow) { jumpNow = false; if (L.day) scrollToNow(); }
      else if (followOn() && L.day && !panning) scrollToNow();
      drawTimes(true);
      buildFar(d, L);
      drawFar(true);
      placeNames();
    }

    // 駅間のどこにいるか分からない列車（自動運転の列車など）は、駅間のまん中（奇数のゾーンちょうど）で記録される。
    // そのままだと、駅 → 駅間のまん中 → 次の駅と段々に描かれるので、駅を出た時刻から次の駅に着く時刻まで、まっすぐにつなぐ
    function smoothBetween(tr) {
      const all = [...tr.history.map((p) => ({ ...p, h: true })), ...tr.forecast.map((p) => ({ ...p, h: false }))];
      const odd = (y) => Number.isInteger(y) && Math.abs(y % 2) === 1;
      for (let i = 0; i < all.length;) {
        if (!odd(all[i].y)) { i++; continue; }
        let j = i;
        while (j + 1 < all.length && odd(all[j + 1].y)) j++;
        const p = all[i - 1], n = all[j + 1];
        if (p && n) {
          const t0 = new Date(all[i].t).getTime(), t1 = new Date(n.t).getTime();
          for (let k = i; k <= j; k++) {
            const f = t1 > t0 ? (new Date(all[k].t).getTime() - t0) / (t1 - t0) : 0;
            all[k].y = p.y + (n.y - p.y) * f;
            if (k === i) all[k].row = p.row; // 駅を出たところは、出た番線の段から
          }
        }
        i = j + 1;
      }
      return { hist: all.filter((p) => p.h), fc: all.filter((p) => !p.h) };
    }

    // 列番の置き場所: 線に沿って斜めに、駅と駅の間（駅の線・番線の段にかからない所）。今の時刻に近い所から探し、
    // ほかの列番・◆と重ならない所に置く。どこにも置けなければ、今いる所のそばに置く
    const textW = (t) => [...t].reduce((w, ch) => w + (ch.charCodeAt(0) > 255 ? 11 : 6.8), 0);
    function segDist(a, b) {
      const d = (px, py, s) => {
        const vx = s.x2 - s.x1, vy = s.y2 - s.y1, l2 = vx * vx + vy * vy;
        const k = l2 ? Math.max(0, Math.min(1, ((px - s.x1) * vx + (py - s.y1) * vy) / l2)) : 0;
        return Math.hypot(px - (s.x1 + k * vx), py - (s.y1 + k * vy));
      };
      const cross = (p, q, r) => (q.x - p.x) * (r.y - p.y) - (q.y - p.y) * (r.x - p.x);
      const A = { x: a.x1, y: a.y1 }, B = { x: a.x2, y: a.y2 }, C = { x: b.x1, y: b.y1 }, D = { x: b.x2, y: b.y2 };
      if (cross(A, B, C) * cross(A, B, D) < 0 && cross(C, D, A) * cross(C, D, B) < 0) return 0;
      return Math.min(d(a.x1, a.y1, b), d(a.x2, a.y2, b), d(b.x1, b.y1, a), d(b.x2, b.y2, a));
    }
    function placeLabel(q, L, obstacles) {
      const half = textW(q.train) / 2 + 1, r = 6, nowX = q.nowX;
      const text = (x, y, ang) => `<text transform="translate(${x.toFixed(1)},${y.toFixed(1)})${ang ? ` rotate(${ang.toFixed(1)})` : ""}" text-anchor="middle" dominant-baseline="central"`
        + ` font-size="11" font-weight="600" fill="${q.color}" paint-order="stroke" stroke="var(--panel, #fff)" stroke-width="3" pointer-events="none">${esc(q.train)}</text>`;
      const cands = [];
      // ほぼ一直線に続く所（駅を通過するだけの所など）は、つないで1本のまっすぐな所とみなす
      // （通常表示は駅の間隔が狭く、駅と駅の間の1区切りだけでは列番が収まらないことが多いため）
      const src = q.pts, P = src.length ? [src[0]] : [];
      const off = (p, a, b) => {
        const vx = b.x - a.x, vy = b.y - a.y, l = Math.hypot(vx, vy);
        return l ? Math.abs((p.x - a.x) * vy - (p.y - a.y) * vx) / l : Math.hypot(p.x - a.x, p.y - a.y);
      };
      for (let e = 2, s = 0; e < src.length; e++) {
        let straight = e - s <= 40; // 長く続く所は区切る（調べる手間を抑える）
        for (let k = s + 1; straight && k < e; k++) if (off(src[k], src[s], src[e]) > 1.5) straight = false;
        if (!straight) { P.push(src[e - 1]); s = e - 1; }
      }
      if (src.length > 1) P.push(src[src.length - 1]);
      for (let i = 1; i < P.length; i++) {
        const a = P[i - 1], b = P[i];
        if (Math.max(a.x, b.x) < L.left || Math.min(a.x, b.x) > L.w - RIGHT) continue;
        const dx = b.x - a.x, dy = b.y - a.y, len = Math.hypot(dx, dy);
        // 止まっている所（横の線）と、ごく短い所には置かない。列番より短い斜めの所は、その真ん中に線の傾きで置く（はみ出す分は少し後回し）
        if (len < 12 || Math.abs(dy) < 3) continue;
        const short = len < 2 * half + 4;
        const ux = dx / len, uy = dy / len, nx = uy, ny = -ux; // 線の向きと、線の上側
        for (let k = short ? len / 2 : half + 2; k <= (short ? len / 2 : len - half - 2); k += 8) {
          const cx = a.x + ux * k + nx * 10, cy = a.y + uy * k + ny * 10; // 線から少し離す（線の上の◆にかからないように）
          const c = { cx, cy, x1: cx - ux * half, y1: cy - uy * half, x2: cx + ux * half, y2: cy + uy * half, ang: Math.atan2(dy, dx) * 180 / Math.PI };
          if (Math.min(c.x1, c.x2) < L.left + 2 || Math.max(c.x1, c.x2) > L.w - RIGHT - 2) continue;
          const top = Math.min(c.y1, c.y2) - r, bottom = Math.max(c.y1, c.y2) + r;
          const inGap = L.gaps.some(([g1, g2]) => top >= g1 + 1 && bottom <= g2 - 1);
          // 駅の間隔が狭いと、斜めの列番が駅の間に収まらないことが多いので、駅の線・番線の段にかかる所にも置く（駅の間に収まる所を先に）。
          // 列番は基本、線に沿って斜めに出す（水平にするのは、斜めに置ける所がまったくないときだけ）
          c.score = Math.abs(cx - nowX) + (cx < nowX ? 40 : 0) + (inGap ? 0 : 150) + (short ? 80 : 0); // 今より先（見込みの線）を少し優先
          cands.push(c);
        }
      }
      cands.sort((p, q2) => p.score - q2.score);
      for (const c of cands) {
        if (obstacles.some((o) => segDist(c, o) < r + o.r)) continue;
        obstacles.push({ x1: c.x1, y1: c.y1, x2: c.x2, y2: c.y2, r });
        return text(c.cx, c.cy, c.ang);
      }
      // どこもほかの列番・◆と重なるなら、いちばんよい所に斜めのまま置く（重なりは少しがまんする）
      if (cands.length) {
        const c = cands[0];
        obstacles.push({ x1: c.x1, y1: c.y1, x2: c.x2, y2: c.y2, r });
        return text(c.cx, c.cy, c.ang);
      }
      if (q.at.x < L.left || q.at.x > L.w - RIGHT) return ""; // 反対の端に出した分で、今いる所が図の外
      // 斜めの所がない（止まっているだけの列車など）ときは、今いる所の右上（重なるなら少しずつ上へ）
      for (let dy = 0; dy < 60; dy += 12) {
        const cx = q.at.x + 6 + half, cy = q.at.y - 9 - dy;
        const c = { x1: cx - half, y1: cy, x2: cx + half, y2: cy };
        if (dy + 12 < 60 && obstacles.some((o) => segDist(c, o) < r + o.r)) continue;
        obstacles.push({ ...c, r });
        return text(cx, cy, 0);
      }
      return "";
    }

    function svgPoint(ev) {
      const svg = box.querySelector("svg[data-dg-main]");
      const pt = svg.createSVGPoint();
      pt.x = ev.clientX; pt.y = ev.clientY;
      return pt.matrixTransform(svg.getScreenCTM().inverse());
    }

    // ◆の g から列車と◆を引く。添字だけで引くと、読み直しで並びが変わったとき（ずらしている間は描き直さない）別の列車になるので、
    // 列番と駅で確かめる（同じ駅を2回通る列車もあるので、添字の◆が同じ駅ならそれを使う）
    function markerOf(el) {
      const tr = diagram && (diagram.trains.find((t) => t.train === el.dataset.train) || farBy.get(el.dataset.train));
      if (!tr) return {};
      const at = tr.markers[Number(el.dataset.mi)];
      return { tr, m: at && at.stationId === el.dataset.station ? at : tr.markers.find((x) => x.stationId === el.dataset.station) };
    }

    function open(el) {
      const { tr, m } = markerOf(el);
      if (!m) return;
      // 先の列車: まず計画の線の中身で窓を開き（クリックの中で開かないと、ポップアップが止められる）、サーバーから読んで描き直す
      const far = farBy.get(tr.train) === tr;
      openPopup({ train: tr.train, marker: m, diagram: far ? { ...diagram, trains: [...diagram.trains, tr] } : diagram, act, api, onClose: () => { box.dataset.html = ""; render(diagram); } });
      if (tr.far) { act("GET", "/diagram"); return; } // 読み直すと update が窓の列車を足す
      box.dataset.html = ""; render(diagram); // 選んだ◆に印
    }
    // 毎秒の更新。◆の窓で先の列車を開いている間は、その列車も1本だけ読んで図に入れる
    // （指示を入れた列車は、はじめから d.trains にあるが、後運用の差し替え先が付いていないので置き換える）
    async function update(d) {
      const no = !readOnly && api && popupOpen() && box.isConnected ? popup.train : null;
      if (no && d.diaMode && !d.trains.some((t) => t.train === no && !t.far)) {
        try {
          const one = await api("GET", `/diagram/train?number=${encodeURIComponent(no)}`);
          d.trains = d.trains.filter((t) => t.train !== no).concat(one);
        }
        catch (e) { /* もう走り終えた列車など。窓には「図にいません」と出る */ }
      }
      render(d);
    }

    // ◆を縦にずらしたとき: いちばん近い番線の段と、その番線に変えられるか
    function trackTarget(d, y) {
      const L = layout(diagram), b = L.band[d.marker.y];
      if (!b) return null;
      let best = null;
      for (const [label, ry] of Object.entries(b.rows))
        if (best == null || Math.abs(ry - y) < Math.abs(best.y - y)) best = { label, y: ry };
      if (!best) return null;
      const track = /^\d+$/.test(best.label) ? Number(best.label) : null;
      const ok = d.marker.changeable && track != null && (d.marker.options || []).includes(track);
      return { ...best, track, ok, same: track === d.marker.track };
    }

    // 縦にずらしている間、その駅の段を色分けする（変えられる番線は緑、変えられない段は灰色）
    function showRows(d) {
      const L = layout(diagram), b = L.band[d.marker.y], svg = box.querySelector("svg[data-dg-main]");
      if (!b || !svg) return;
      const ns = "http://www.w3.org/2000/svg";
      d.overlay = document.createElementNS(ns, "g");
      d.overlay.setAttribute("pointer-events", "none");
      const h = Math.max(8, cur().trackPx - 2);
      for (const [label, ry] of Object.entries(b.rows)) {
        const track = /^\d+$/.test(label) ? Number(label) : null;
        const ok = track != null && (d.marker.options || []).includes(track);
        const r = document.createElementNS(ns, "rect");
        Object.entries({ x: L.left, y: ry - h / 2, width: L.w - RIGHT - L.left, height: h,
          fill: ok ? "rgba(46,160,67,.18)" : "rgba(128,128,128,.12)" }).forEach(([k, v]) => r.setAttribute(k, v));
        d.overlay.appendChild(r);
      }
      svg.insertBefore(d.overlay, svg.firstChild.nextSibling);
    }

    let panning = null;
    // 直前に押した◆。1回目で図を描き直して◆の要素が入れ替わり、ブラウザーの dblclick は◆には発生しないので、ダブルクリックは pointerup で判定する
    let lastClick = null;
    box.addEventListener("pointermove", (ev) => {
      if (panning) { box.scrollLeft = panning.left - (ev.clientX - panning.x); box.scrollTop = panning.top - (ev.clientY - panning.y); return; }
      if (dragging) {
        const d = dragging, L = layout(diagram), p = svgPoint(ev);
        // 動かし始めの向きで決める: 横 → 発車時刻（スジずらし）、縦 → 番線（詳細表示のときだけ）
        // 押したときから画面で 6px 動くまでは、押しただけ（クリック）とみなす（手ぶれで発車時刻・番線が変わらないように）
        if (!d.mode) {
          const dx = Math.abs(ev.clientX - d.cx), dy = Math.abs(ev.clientY - d.cy);
          if (Math.max(dx, dy) < 6) return;
          d.mode = dy > dx && view.split && L.band[d.marker.y] && Object.keys(L.band[d.marker.y].rows).length > 0 ? "track" : "time";
          if (d.mode === "track") showRows(d);
        }
        if (d.mode === "time") {
          if (!d.canDrag) return;
          const x = Math.max(L.left, Math.min(L.w - RIGHT, p.x));
          d.el.setAttribute("transform", `translate(${x - d.x0},0)`);
          d.x = x;
          if (tip) tip.textContent = `${d.label} → ${hhmm(L.t(x), true)} 発に変更（離すと決定）`;
        } else {
          const t = trackTarget(d, p.y);
          d.target = t;
          d.el.setAttribute("transform", `translate(0,${(t ? t.y : p.y) - d.y0})`);
          if (tip) tip.textContent = !t ? "" : t.same ? `${d.label}: ${rowName(t.label)}のまま`
            : t.ok ? `${d.label} → ${rowName(t.label)}に変更（離すと決定）`
            : !d.marker.changeable ? `${d.label}: 列車がもう進路に入っているので、番線は変えられません`
            : `${d.label}: ${rowName(t.label)}には変えられません`;
        }
      } else if (tip) {
        const m = ev.target.closest("[data-tip]"); // ◆か、所定時刻の点
        tip.textContent = m ? m.dataset.tip : "";
      }
    });
    box.addEventListener("pointerdown", (ev) => {
      if (ev.button !== undefined && ev.button !== 0) return; // 左ボタンだけ
      const m = ev.target.closest("g[data-train]");
      if (!m) {
        // 終日表示: 図の何もない所・時刻の行・駅名の列をつかんで動かす
        if (dayOn() && ev.target.closest("[data-dg-sheet]")) {
          ev.preventDefault();
          box.setPointerCapture(ev.pointerId);
          panning = { x: ev.clientX, y: ev.clientY, left: box.scrollLeft, top: box.scrollTop };
          box.style.cursor = "grabbing";
        }
        return;
      }
      const marker = markerOf(m).m;
      if (!marker) return; // 読み直しで、その列車・◆がなくなった
      ev.preventDefault();
      if (dragging) cancelDrag();
      m.setPointerCapture(ev.pointerId);
      dragging = { el: m, train: m.dataset.train, station: m.dataset.station, x0: Number(m.dataset.x), y0: Number(m.dataset.y), x: Number(m.dataset.x),
                   label: m.dataset.tip.split(":")[0], canDrag: m.dataset.drag === "1", off: Number(m.dataset.off) || 0, marker, mode: null,
                   cx: ev.clientX, cy: ev.clientY, at: ev.timeStamp };
    });
    // 押している途中で取り消された（タッチのスクロール・ウィンドウの切り替えなど）: 元に戻す。
    // 前はここで dragging が残り、図が描き直されなくなることがあった
    function cancelDrag() {
      const d = dragging;
      dragging = null;
      panning = null;
      box.style.cursor = "";
      if (!d) return;
      if (d.overlay) d.overlay.remove();
      d.el.removeAttribute("transform");
      if (tip) tip.textContent = "";
      box.dataset.html = "";
      render(diagram);
    }
    box.addEventListener("pointercancel", cancelDrag);
    box.addEventListener("lostpointercapture", () => { if (dragging) cancelDrag(); }); // pointerup のあとにも来るが、そのときはもう dragging がない
    box.addEventListener("pointerup", async () => {
      if (panning) { panning = null; box.style.cursor = ""; return; }
      if (!dragging) return;
      const d = dragging, prev = lastClick;
      dragging = null;
      lastClick = null;
      if (d.overlay) d.overlay.remove();
      // 縦: 番線を変える（変えられない段で離したら元に戻す）
      if (d.mode === "track") {
        if (d.target && d.target.ok && !d.target.same) {
          box.dataset.html = "";
          await act("POST", "/route/track", { train: d.train, station: d.station, track: d.target.track });
        } else {
          d.el.removeAttribute("transform");
          box.dataset.html = "";
          render(diagram);
        }
        return;
      }
      // 動かさずに離したら、◆の窓（クリック）。ずらせない◆を横に動かしたときも窓
      if (!d.mode || !d.canDrag || Math.abs(d.x - d.x0) < 1) {
        d.el.removeAttribute("transform");
        // 同じ◆を続けて押したらダブルクリック: 発車時刻の指定を外す（ウィンドウは1回目で開いている）
        if (!d.mode && d.canDrag && prev && prev.train === d.train && prev.station === d.station
            && d.at - prev.at < 500 && Math.hypot(d.cx - prev.cx, d.cy - prev.cy) < 6) {
          box.dataset.html = "";
          await act("POST", "/route/open-at", { train: d.train, station: d.station, time: null });
          return;
        }
        if (!d.mode) lastClick = d;
        open(d.el);
        return;
      }
      const time = new Date(layout(diagram).t(d.x) - d.off).toISOString(); // 反対の端に出した◆なら、24時間のずらしを戻す
      box.dataset.html = "";
      await act("POST", "/route/open-at", { train: d.train, station: d.station, time });
    });

    return { update };
  }

  // ---- 進路を取る順番（取れずに待っている場内・出発）と、進路を要求した記録 ----
  function queuePanel({ el, api }) {
    let showLog = false;
    el.addEventListener("click", async (ev) => {
      const b = ev.target.closest("button[data-log]");
      if (!b) return;
      showLog = !showLog;
      await refreshLog();
    });
    let logLines = [];
    async function refreshLog() {
      if (showLog) { try { logLines = (await api("GET", "/route/log")).lines; } catch (e) { logLines = [e.message]; } }
    }

    return {
      async update(d) {
        await refreshLog();
        const q = (d && d.queue) || [];
        const html = `<div class="row" style="margin-bottom:4px"><b title="取れずに待っている進路。上から順に取ります">進路を取る順番</b>
            <button data-log="1" style="margin-left:auto">${showLog ? "記録を閉じる" : "進路の記録を見る"}</button></div>
          ${q.length === 0 ? `<div class="muted">待っている進路はありません</div>` : `<table class="ft tall">${cols(28, 110, 110, 60, 0)}${q.map((x, i) =>
            `<tr data-k="${esc(x.train)}"><td class="muted">${i + 1}</td><td>${trainTag(x.train)}</td><td>${esc(x.station)}</td><td>${esc(x.kind)}</td><td class="muted"><div class="two">${x.jam
              ? `<b class="ng" title="互いに待って動けない列車の輪。出発順序・走行順・番線はサーバーが直さないので、司令員が直してください（人が入れた番線・接続は、司令員がいなければサーバーが直します）">詰まり: ${esc(x.jam)}</b><br>` : ""}${esc(x.wait)}</div></td></tr>`).join("")}</table>`}
          ${showLog ? `<div style="margin-top:8px"><b>進路の記録</b> 
            <pre style="max-height:240px;overflow:auto;font-size:12px;margin:4px 0 0">${esc(logLines.join("\n"))}</pre></div>` : ""}`;
        patch(el, html);
      }
    };
  }

  // 継続乗務申請（運転画面を出たあとも残している在線。フリー運転は5分で消え、ダイヤ運転中は3分で自動運転が引き継ぐ）と、出現待ちの列車
  function continuePanel({ el, act }) {
    // 誤操作を防ぐため、在線を消す・参加者を切断するのどちらも「はい／いいえ」で確かめる
    el.addEventListener("click", async (ev) => {
      const auto = ev.target.closest("button[data-ghost-auto]");
      if (auto) {
        auto.disabled = true;
        try { await act("POST", "/continue/auto", { id: auto.dataset.ghostAuto }); } finally { auto.disabled = false; }
        return;
      }
      const g = ev.target.closest("button[data-ghost]");
      if (g) {
        if (await ask("残している在線を消しますか？", `${g.dataset.train} の継続乗務申請（残している在線）を消します。元に戻せません`))
          await act("POST", "/continue/delete", { id: g.dataset.ghost });
        return;
      }
      const k = ev.target.closest("button[data-kick]");
      if (k && await ask("この参加者を切断しますか？", `${k.dataset.train || "列番なし"}${k.dataset.name ? `（${k.dataset.name}）` : ""} の接続を切ります（その人のクライアントは、つなぎ直すまで切れたままになります）。ダイヤ運転中は、列車を自動運転が引き継ぎます`))
        await act("POST", "/players/kick", { id: k.dataset.kick });
    });
    return {
      update(d) {
        const c = (d && d.continues) || [], a = (d && d.appear) || [], ps = (d && d.players) || [];
        const left = (t) => Math.max(0, Math.round((Date.parse(t) - GokkoClock.now()) / 1000));
        const until = (x) => x.auto ? "3分で引き継ぎ" : new Date(x.until).getFullYear() > 9000 ? "消すまで残す"
          : `あと${Math.floor(left(x.until) / 60)}分${left(x.until) % 60}秒`;
        const html = `<div class="row" style="margin-bottom:4px"><b title="運転画面を出たあとも在線を残している列車。同じ番線から次のシナリオを始めると、新しい列番になります">継続乗務申請</b>
            </div>
          ${c.length === 0 ? `<div class="muted">継続乗務申請はありません</div>` : `<table class="ft">${cols(80, 80, 0, 96, 250)}${c.map((x) =>
            `<tr data-k="${esc(x.id)}"><td>${trainTag(x.train)}</td><td>${esc(x.name || "")}</td><td class="muted">${esc(x.circuits.join(" "))}</td>
              <td style="font-size:12px">${hhmm(Date.parse(x.since), true)} から<br>${until(x)}</td>
              <td style="white-space:nowrap">${x.auto ? `<button data-ghost-auto="${esc(x.id)}">自動運転に引き継ぐ</button> ` : ""}<button class="danger" data-ghost="${esc(x.id)}" data-train="${esc(x.train)}">在線を消す</button></td></tr>`).join("")}</table>`}
          <div class="row" style="margin:8px 0 4px"><b title="サーバーの列車として扱っていない列車">出現待ち</b>
            </div>
          ${a.length === 0 ? `<div class="muted">出現待ちの列車はいません</div>` : `<table class="ft">${cols(110, 0)}${a.map((x) =>
            `<tr><td><b>${esc(x.train)}</b></td><td class="muted">${esc(x.reason)}</td></tr>`).join("")}</table>`}
          <div class="row" style="margin:8px 0 4px"><b title="切断できるのは、在線を出している接続だけです">つながっている参加者</b>
            </div>
          ${ps.length === 0 ? `<div class="muted">参加者はいません</div>` : `<table class="ft tall">${cols(170, 100, 100, 0, 64)}${ps.map((p) => {
            // 駅係員・司令員は列番がない。車掌・添乗は在線を出さないので、位置の代わりに運転画面の中か外か
            const onTrain = p.canKick || p.role.startsWith("車掌") || p.role.startsWith("添乗");
            const train = !onTrain ? "" : `${p.train ? trainTag(p.train) : "<b>（列番なし）</b>"}${p.train && !p.typed ? ` <span class="muted">（シナリオの列番）</span>` : ""}`;
            const state = !onTrain ? "" : !p.canKick ? (p.inGame ? "運転画面" : "運転画面の外")
              : `${esc(p.mode)}・${p.inGame ? esc(p.position || "位置不明") : "運転画面の外"}${p.appear ? "・出現待ち" : ""}${p.numberCheck ? ` <b class="ng" title="ほかの駅から走ってくる列番のまま、その終着駅の引上線などにいます（列番の打ち替え忘れの疑い）。進路は出しません">列番違い?</b>` : ""}`;
            return `<tr data-k="${esc(p.id)}"><td>${train}</td><td style="white-space:nowrap">${esc(p.role)}</td><td>${esc(p.name)}</td><td class="muted"><div class="two">${state}</div></td>
              <td style="white-space:nowrap">${p.canKick ? `<button class="danger" data-kick="${esc(p.id)}" data-train="${esc(p.train)}" data-name="${esc(p.name)}">切断</button>` : ""}</td></tr>`;
          }).join("")}</table>`}`;
        patch(el, html);
      }
    };
  }

  // ---- 閉塞信号機: 停止にしているもの・強制進行、在線の記録 ----
  // サーバーが在線から出している停止（だれの在線か・方向てこ）を見せ、選んだ閉塞信号機を強制進行にする（解除するまで続く）
  // logEl: 在線の記録を別の欄に出すとき（司令用管理画面のログの欄）。そのときは［在線の記録を見る］を出さず、その欄が見えている間だけ記録を読む
  function blockSignalPanel({ el, api, act, logEl = null, title = "閉塞信号機の強制進行" }) {
    let chosen = "", showLog = false, logLines = [], data = null;
    el.addEventListener("change", (ev) => { if (ev.target.matches("select[data-bs]")) chosen = ev.target.value; });
    el.addEventListener("click", async (ev) => {
      const b = ev.target.closest("button");
      if (!b) return;
      if (b.dataset.bsForce !== undefined) {
        const name = chosen || (el.querySelector("select[data-bs]") || {}).value;
        if (!name) return;
        const s = data && data.signals.find((x) => x.name === name);
        const why = s && s.trains.length ? `防護区間に ${s.trains.join("・")} が在線しています。` : s && s.lever ? "方向てこが逆向きです。" : "";
        if (await ask("強制進行にしますか？", `${name} に、サーバーからの停止を出さなくなります（${why}解除するまで続きます）。ゲームの列車・進路による停止は上げられません`))
          await act("POST", "/signals/force", { name, on: true });
      } else if (b.dataset.bsRelease) {
        await act("POST", "/signals/force", { name: b.dataset.bsRelease, on: false });
      } else if (b.dataset.bsSweep !== undefined) {
        const on = b.dataset.bsSweep === "1";
        if (await ask(on ? "定期解除を入れますか？" : "定期解除を切りますか？",
          on ? `停止を出していない信号機（閉塞・場内・出発・入換）に、${data ? data.sweepSeconds : 10}秒ごとに解除（None）を送り直します`
             : "信号機に解除（None）を送り直さなくなります。ゲームとつなぎ直したときなどに、赤が残ったままになることがあります（強制進行は続きます。サーバーを再起動すると入に戻ります）"))
          await act("POST", "/signals/sweep", { on });
      } else if (b.dataset.bsLog !== undefined) {
        showLog = !showLog;
        await draw();
      }
    });

    async function draw() {
      try { data = await api("GET", "/signals/block"); } catch (e) { return; }
      if (logEl) {
        if (logEl.offsetParent !== null) { // 隠している欄（display:none）の分は読まない
          let lines; try { lines = (await api("GET", "/occupancy/log")).lines; } catch (e) { lines = [e.message]; }
          const html = `<pre style="margin:0;font-size:12px;white-space:pre-wrap">${esc(lines.join("\n")) || "（まだありません）"}</pre>`;
          patch(logEl, html);
        }
      } else if (showLog) { try { logLines = (await api("GET", "/occupancy/log")).lines; } catch (e) { logLines = [e.message]; } }
      const sigs = data.signals;
      const forced = sigs.filter((s) => s.forced);
      const stopped = sigs.filter((s) => !s.forced && (s.trains.length || s.lever));
      const label = (s) => s.forced ? "（強制進行中）" : s.trains.length ? `（停止: ${s.trains.join("・")}）` : s.lever ? "（停止: 方向てこ）" : "";
      const html = `<div class="row" style="margin-bottom:4px"><b title="サーバーが在線から出している停止を外します">${esc(title)}</b>
          </div>
        <div class="row" style="gap:6px;margin-bottom:6px">
          <span style="width:190px">定期解除: <b style="color:${data.sweepEnabled ? "inherit" : "#c62828"}">${data.sweepEnabled ? `入（${data.sweepSeconds}秒ごと）` : "切"}</b></span>
          <button data-bs-sweep="${data.sweepEnabled ? "0" : "1"}" title="停止を出していない閉塞信号機に解除を送り直し、赤のまま残ったものを戻します。ゲームでおかしな動きが出たら切ってください">${data.sweepEnabled ? "切る" : "入れる"}</button>
        </div>
        <div class="row fix" style="gap:6px">
          <select data-bs="1" style="width:380px">${sigs.map((s) => `<option value="${esc(s.name)}"${s.name === chosen ? " selected" : ""}>${esc(s.name)}${esc(label(s))}</option>`).join("")}</select>
          <button class="danger" data-bs-force>強制進行にする</button>
        </div>
        ${forced.length === 0 ? `<div class="muted" style="margin-top:4px">強制進行にしている閉塞信号機はありません</div>` : `<table class="ft" style="margin-top:4px">${cols(150, 190, 0, 60)}${forced.map((s) =>
          `<tr data-k="${esc(s.name)}"><td><b>${esc(s.name)}</b></td><td>${hhmm(Date.parse(s.forced), true)} から強制進行</td>
            <td class="muted">${s.trains.length ? `防護区間に ${esc(s.trains.join("・"))}` : ""}</td>
            <td><button data-bs-release="${esc(s.name)}">解除</button></td></tr>`).join("")}</table>`}
        <div class="row" style="margin:8px 0 4px"><b>停止にしている閉塞信号機</b>
          ${logEl ? "" : `<button data-bs-log style="margin-left:auto">${showLog ? "在線の記録を閉じる" : "在線の記録を見る"}</button>`}</div>
        ${stopped.length === 0 ? `<div class="muted">ありません</div>` : `<table class="ft">${cols(150, 200, 0)}${stopped.map((s) =>
          `<tr data-k="${esc(s.name)}"><td><b>${esc(s.name)}</b></td><td>${s.trains.length ? esc(s.trains.join("・")) : ""}${s.lever ? `${s.trains.length ? "・" : ""}方向てこ` : ""}</td>
            <td class="muted">${esc(s.protects.join(" "))}</td></tr>`).join("")}</table>`}
        ${showLog ? `<div style="margin-top:8px"><b>在線の記録</b> 
          <pre style="max-height:240px;overflow:auto;font-size:12px;margin:4px 0 0">${esc(logLines.join("\n"))}</pre></div>` : ""}`;
      patch(el, html);
    }

    return { update() { return draw(); } };
  }

  // ---- 運転モード（フリー運転・ダイヤ運転）の切り替え。切り替えるときは「はい／いいえ」で確かめる ----
  function modePanel({ el, act }) {
    el.addEventListener("click", async (ev) => {
      const b = ev.target.closest("button[data-dia]");
      if (!b) return;
      const dia = b.dataset.dia === "1";
      if (await ask(`${dia ? "ダイヤ運転" : "フリー運転"}に切り替えますか？`,
        dia ? "ダイヤ運転中は、列車番号を手入力していない列車を出現させず、継続乗務は必ず残します" : "列車番号の手入力は要らなくなり、継続乗務は5分で消えるようになります"))
        await act("POST", "/mode", { dia });
    });
    return {
      update(d) {
        const dia = !!(d && d.diaMode);
        const html = `<div class="row" style="margin:0">
            <b>運転モード</b>
            <button data-dia="0" class="${dia ? "" : "primary"}" ${dia ? "" : "disabled"}>フリー運転</button>
            <button data-dia="1" class="${dia ? "primary" : ""}" ${dia ? "disabled" : ""}>ダイヤ運転</button>
            </div>`;
        patch(el, html);
      }
    };
  }

  // ---- 駅の扱い（列車扱い・集中扱い・駅扱いの切り替え） ----
  const STATION_MODES = [["train", "列車扱い"], ["central", "集中扱い"], ["local", "駅扱い"]];
  // 駅扱いの開放（司令員がいないとき、信号扱いの出勤を申請として、自動の進路が解けたら駅扱いにする）の様子
  function releaseTag(s) {
    if (s.release === "auto") return ` <span style="color:#b85c00" title="司令員がいないときに信号扱いが出勤し、自動の進路が全部解けたので、サーバーが駅扱いにしました（開放の運転通告書を出しています）。信号扱いが退勤すると元の扱いに戻ります">（司令員不在で開放）</span>`;
    if (s.release === "pending") return ` <span style="color:#2b5cb0" title="司令員がいないときの申請です。この駅の自動の進路を止めていて、取ってある進路が全部解けたら自動で駅扱いにします">（開放の許可待ち）</span>`;
    if (s.applied && s.mode !== "local") return ` <span style="color:#2b5cb0" title="信号扱いがこの駅に出勤しています（駅扱いの開放の申請）。司令員が出勤中なので、駅扱いにするかは司令員が決めます">（信号扱い出勤・申請あり）</span>`;
    return "";
  }

  function stationModePanel({ el, act }) {
    el.addEventListener("change", (ev) => {
      const s = ev.target.closest("select[data-mode-station]");
      if (s) act("POST", "/route/station-mode", { station: s.dataset.modeStation, mode: s.value, central: s.value === "central" });
      const g = ev.target.closest("input[data-graduate]");
      if (g) act("POST", "/route/graduate", { section: g.dataset.graduate, allow: g.checked });
    });
    return {
      update(d) {
        const html = `<div class="sm">${((d && d.stationModes) || []).map((s) => {
            const cur = s.mode || (s.central ? "central" : "train");
            const tag = releaseTag(s) + (s.graduate && s.switching ? ` <span style="color:#2b5cb0" title="人間卒業モードの申請と許可がそろいました。自動進路構成は新しい進路を取りません。すでに取った自動の進路を列車が通り終わったら、人間卒業モードの画面で扱えます">（人間卒業モード・切替中）</span>` : s.graduate ? ` <span style="color:#b85c00" title="人間卒業モードの申請と許可がそろっています。自動の進路から切り離し、人間卒業モードの画面から進路を取ります">（人間卒業モード）</span>` : s.panel && !s.release ? ` <span style="color:#b85c00" title="解放の鍵が R。自動の進路から切り離し、手動でないと進路を取りません">（盤で扱い中）</span>` : "");
            return `<label class="sm-i"><span>${esc(s.name)}</span><select data-mode-station="${esc(s.id)}"${cur !== "train" ? ` style="background:${cur === "local" ? "#ffe9c2" : "#ffd6d6"};color:#1d2330"` : ""}>${STATION_MODES.map(([m, label]) =>
              `<option value="${m}"${m === cur ? " selected" : ""}>${label}</option>`).join("")}</select><span class="two">${tag}</span></label>`;
          }).join("")}</div>`
          // 人間卒業モード: 区間ごとの許可（2人のときは 館浜〜大道寺・藤江〜三郷、1人のときは 館浜〜三郷）。在線位置の画面（人間卒業モード）からの申請とそろうと動き、その区間は自動の進路から切り離す。駅扱い（解放の鍵が R）の駅は信号制御盤だけで扱う
          + (d && d.graduate && d.graduate.length ? `<div style="margin-top:8px"><b>人間卒業モード</b>${d.graduate.map((g) =>
            `<div class="sm-g"><label><input type="checkbox" data-graduate="${esc(g.id)}"${g.allowed ? " checked" : ""}> ${esc(g.name)}を許可</label><a href="tid.html?ctc=${encodeURIComponent(g.id)}" target="_blank" rel="noopener">画面</a><div class="two">`
            + (g.release === "auto" ? `<span style="color:#b85c00" title="司令員がいないときに画面から申請があり、自動の進路が全部解けたので、サーバーが許可しました（許可の運転通告書を出しています）。申請を取り下げると自動の進路に戻ります">（司令員不在で許可・動作中）</span>`
              : g.release === "pending" ? `<span style="color:#2b5cb0" title="司令員がいないときの申請です。区間の自動の進路を止めていて、取ってある進路が全部解けたら自動で許可します">（申請あり・自動の進路が解けるのを待っています）</span>`
              : (g.switching && g.switching.length ? `<span style="color:#2b5cb0" title="自動進路構成が取った進路を列車が通り終わるのを待っています">（切替中 ${g.switching.length}駅）</span>` : "")
              + (g.active.length > ((g.switching && g.switching.length) || 0) ? `<span style="color:#b85c00">（動作中）</span>` : g.switching && g.switching.length ? "" : g.applied.length ? `<span style="color:#2b5cb0">（申請あり・許可待ち）</span>` : "")) + `</div></div>`).join("")}</div>` : "");
        patch(el, html);
      }
    };
  }

  // ---- 自動退避設定（余裕・許容の遅れ） ----
  function passingPanel({ el, act }) {
    let editing = false;
    el.innerHTML = `<div class="row">
        <label title="後ろの特急にこの秒数より近く追いつかれる見込みなら、待避させます">余裕(秒) <input data-p="margin" type="number" min="0" style="width:70px"></label>
        <label title="特急が見込みよりこの秒数以上遅れたら、待たずに発車させます">許容の遅れ(秒) <input data-p="tolerance" type="number" min="0" style="width:70px"></label>
        <button data-p-apply="1">反映</button></div>`
      ;
    const margin = el.querySelector('[data-p="margin"]'), tolerance = el.querySelector('[data-p="tolerance"]');
    el.addEventListener("input", () => { editing = true; });
    el.querySelector("[data-p-apply]").addEventListener("click", async () => {
      await act("POST", "/route/passing", { marginSeconds: Number(margin.value), toleranceSeconds: Number(tolerance.value) });
      editing = false;
    });
    return {
      update(d) {
        if (editing || !d || !d.passing) return;
        margin.value = d.passing.marginSeconds;
        tolerance.value = d.passing.toleranceSeconds;
      }
    };
  }

  // ---- 確認の窓（「はい」「いいえ」）。はいなら true ----
  // 箱の下端を画面の決まった高さにそろえる。説明の長さが違っても、［はい］［いいえ］の位置は同じ（説明は上に伸び、長ければ中で送る）
  const ASK_BACK = "position:fixed; inset:0; background:rgba(0,0,0,.45); z-index:50; display:flex; align-items:flex-end; justify-content:center; padding:16px 16px max(16px, calc(50vh - 90px))";
  // doc: 出すウィンドウの document（◆の別ウィンドウから呼ぶときは、そのウィンドウに出す）
  function ask(message, detail, doc = document) {
    return new Promise((resolve) => {
      const back = doc.createElement("div");
      back.style.cssText = ASK_BACK;
      back.innerHTML = `<div role="dialog" aria-modal="true" style="background:var(--panel); color:var(--text); border:1px solid var(--line); border-radius:8px; padding:16px 18px; max-width:460px; width:100%; box-shadow:0 4px 16px rgba(0,0,0,.3)">
          ${detail ? `<div class="muted" style="max-height:calc(50vh - 60px); overflow:auto; margin-bottom:8px">${esc(detail)}</div>` : ""}
          <div style="font-weight:bold; font-size:16px; margin-bottom:14px">${esc(message)}</div>
          <div class="row" style="justify-content:center; margin:0">
            <button data-ans="yes" class="primary" style="min-width:88px">はい</button><button data-ans="no" style="min-width:88px">いいえ</button></div></div>`;
      const close = (ok) => { back.remove(); doc.removeEventListener("keydown", onKey, true); resolve(ok); };
      const onKey = (ev) => { if (ev.key === "Escape") { ev.stopPropagation(); close(false); } }; // ◆のウィンドウまで閉じないように、先に受ける
      back.addEventListener("click", (ev) => {
        const b = ev.target.closest("button[data-ans]");
        if (b) close(b.dataset.ans === "yes");
        else if (ev.target === back) close(false);
      });
      doc.addEventListener("keydown", onKey, true);
      doc.body.appendChild(back);
      back.querySelector('[data-ans="no"]').focus(); // うっかり Enter で実行しないように、いいえを選んでおく
    });
  }

  // ---- 選ぶ窓（ボタンをいくつか並べ、押したボタンの値を返す。やめたら null） ----
  // choices: [{ value, label, primary }]。いちばん後ろに「やめる」を足す（うっかり Enter で実行しないように、やめるを選んでおく）
  function choose(message, detail, choices) {
    return new Promise((resolve) => {
      const back = document.createElement("div");
      back.style.cssText = ASK_BACK;
      back.innerHTML = `<div role="dialog" aria-modal="true" style="background:var(--panel); color:var(--text); border:1px solid var(--line); border-radius:8px; padding:16px 18px; max-width:460px; width:100%; box-shadow:0 4px 16px rgba(0,0,0,.3)">
          ${detail ? `<div class="muted" style="max-height:calc(50vh - 60px); overflow:auto; margin-bottom:8px; white-space:pre-line">${esc(detail)}</div>` : ""}
          <div style="font-weight:bold; font-size:16px; margin-bottom:14px">${esc(message)}</div>
          <div style="display:grid; gap:8px">
            ${choices.map((c, i) => `<button data-ch="${i}"${c.primary ? ` class="primary"` : ""}>${esc(c.label)}</button>`).join("")}<button data-ch="no">やめる</button></div></div>`;
      const close = (v) => { back.remove(); document.removeEventListener("keydown", onKey); resolve(v); };
      const onKey = (ev) => { if (ev.key === "Escape") close(null); };
      back.addEventListener("click", (ev) => {
        const b = ev.target.closest("button[data-ch]");
        if (b) close(b.dataset.ch === "no" ? null : choices[+b.dataset.ch].value);
        else if (ev.target === back) close(null);
      });
      document.addEventListener("keydown", onKey);
      document.body.appendChild(back);
      back.querySelector('[data-ch="no"]').focus();
    });
  }

  // ---- 手動進路構成（進路名を直接選んで、その列車のゲームに開通・取消させる） ----
  // confirm: true なら、取消のたびに「通告は完了したか？」を聞き、「はい」のときだけ実行する（開通は聞かない）
  // map: true なら、配線図とボタンの形（司令用管理画面）。配線図（tid.html?manual=1&embed=1。manualmap.js）の列番の札か上のプルダウンで列車を選び、
  //   進路のボタンを押すと開通、［取消］を押してから進路のボタンを押すと取消。ボタンにない進路は、畳んだ「その他の進路」のプルダウンから選ぶ。
  //   配線図は何も送らず、押したものをこの欄へ知らせるだけ（合言葉・確認はこの欄）
  function manualRoutePanel({ el, api, after, confirm = false, help = false, map = false }) {
    const pulldown = `<div class="row">
        ${map ? "" : `<label>列車 <select data-mr="train"></select></label>`}
        <label>駅 <select data-mr="station"></select></label>
        <label>進路 <select data-mr="route"></select></label>
        <button data-mr-act="set" class="primary">開通</button>
        <button data-mr-act="cancel" class="danger">取消</button>
        ${map ? "" : `<span data-mr="result" class="muted"></span>`}</div>`;
    el.innerHTML = (help ? `<div class="muted" style="margin-bottom:8px">連動と接近の確認をせずに、その列車のゲームへ開通させます。運営中に詰んだときだけ使ってください。取り消した駅は抑止になります。</div>` : "")
      + (map ? `<style>
          .mrBar { display: grid; grid-template-columns: 178px 210px 60px minmax(0, 1fr); gap: 10px; align-items: center; height: 36px; margin-bottom: 6px; white-space: nowrap; min-width: 620px; }
          .mrBar select { width: 170px; }
          .mrMode { display: inline-grid; grid-template-columns: 1fr 1fr; border: 1px solid var(--line); border-radius: 999px; overflow: hidden; }
          .mrMode button { border: none; border-radius: 0; padding: 3px 0; background: transparent; font-weight: 700; }
          .mrMode button + button { border-left: 1px solid var(--line); }
          .mrMode button.on[data-mr-mode="all"] { background: #2563eb; color: #fff; }
          .mrMode button.on[data-mr-mode="train"] { background: #7c3aed; color: #fff; }
          .mrBar label.off { opacity: .55; }
          .mrBar button[data-mr-act="arm"].armed { background: #e07000; border-color: #e07000; color: #fff; }
          .mrResult { font-weight: 700; }
          .mrMap { width: 100%; height: 360px; border: 1px solid var(--line); border-radius: 6px; background: #fff; display: block; }
          .mrOther { margin-top: 8px; }
          .mrGo { display: grid; grid-template-columns: repeat(7, 1fr); gap: 4px; margin-bottom: 6px; min-width: 620px; min-height: 48px; font-size: 12px; }
          .mrGo button { padding: 1px 0; white-space: nowrap; border-radius: 999px; }
          .mrOther summary { cursor: pointer; color: var(--muted); }
        </style>
        <div class="mrBar">
          <span class="mrMode" title="手動介入: 信号制御盤で進路を取るのと同じく、全員のゲームに送ります（連動を確かめます）。手動強制: 選んだ列車のゲームにだけ送ります（連動を確かめません）">
            <button data-mr-mode="all">手動介入</button><button data-mr-mode="train">手動強制</button></span>
          <label data-mr="trainLabel">列車 <select data-mr="train"></select></label>
          <button data-mr-act="arm">取消</button>
          <span data-mr="result" class="mrResult muted two"></span>
        </div>
        <div class="mrGo" data-mr="go"></div>
        <iframe data-mr="map" class="mrMap" src="tid.html?manual=1&embed=1" title="手動進路構成の配線図"></iframe>
        <details class="mrOther"><summary>その他の進路（ボタンにない進路をプルダウンで選ぶ）</summary>
          ${pulldown}
        </details>
        <div data-mr="game" class="muted" style="margin-top:6px"></div>`
      : pulldown + `<div data-mr="game" class="muted"></div>`);
    const q = (k) => el.querySelector(`[data-mr="${k}"]`);
    let catalog = null, trains = [], armed = false;
    // 配線図の形の送り先: "all"＝手動介入（全員に送る。信号制御盤で進路を取るのと同じく連動を確かめる。標準）、"train"＝手動強制（選んだ列車のゲームにだけ。連動を確かめない）
    let mode = map ? "all" : "train", dispatch = [], trainOk = false;
    const NEAR_COUNT = 3;   // 列車を選んだとき、番線のボタンを出す駅の数（これから通る、扱える駅）
    const hint = () => mode === "all" ? ""
      : "列番の札を押すか、プルダウンで列車を選んでください";
    let autoTaken = [];   // 自動進路構成が取っている進路 [{ interlock, route, train }]
    const sentRoutes = () => mode === "all" ? dispatch.map((d) => ({ interlock: d.interlock, route: d.route })) : null;

    function showMode() {
      if (!map) return;
      el.querySelectorAll("[data-mr-mode]").forEach((b) => b.classList.toggle("on", b.dataset.mrMode === mode));
      q("trainLabel").classList.toggle("off", mode === "all" && !q("train").value);
      el.querySelector('[data-mr-act="arm"]').title = mode === "all" ? "押してから進路のボタンを押すと、取った進路を取り消します"
        : "押してから進路のボタンを押すと、その進路を取り消します（取り消した駅は抑止になります）";
    }

    async function setMode(next) {
      if (next === mode) return;
      // 手動強制へは、1回だけ確かめる（連動を確かめないので）
      if (next === "train" && !trainOk) {
        if (!(await ask("連動の確認をしません", "手動強制は、選んだ列車のゲームにだけ進路を送ります。在線・ほかの進路との重なりも、列車が接近しているかも確かめません。運営中に詰んだときだけ使ってください。"))) return;
        trainOk = true;
      }
      mode = next;
      setArmed(false);
      showMode();
      say(hint());
      draw();
    }

    function fill(sel, items) {
      const html = items.map((x) => `<option value="${esc(x.value)}">${esc(x.text)}</option>`).join("");
      if (sel.dataset.html === html) return;
      const cur = sel.value;
      sel.innerHTML = html; sel.dataset.html = html;
      if (cur && items.some((x) => x.value === cur)) sel.value = cur;
    }

    function draw() {
      if (!catalog) return;
      fill(q("train"), (map ? [{ value: "", text: "（選んでいません）" }] : []).concat(trains.map((t) => ({ value: t.train, text: `${t.train}（${t.direction}）` }))));
      fill(q("station"), catalog.map((s) => ({ value: s.id, text: s.name })));
      const st = catalog.find((s) => s.id === q("station").value);
      fill(q("route"), st ? st.routes.map((r) => ({ value: r.name, text: `${r.name}（${r.from}→${r.to}・${r.kind}）` })) : []);
      const t = trains.find((x) => x.train === q("train").value);
      // 配線図の形では、駅で絞らずに全部の駅の分を出す（どの駅の進路かは配線図のボタンで分かる）
      const mine = t ? t.gameRoutes.filter((g) => map || !st || g.interlock === st.interlock) : [];
      const stName = (il) => { const c = catalog.find((s) => s.interlock === il); return c ? c.name + " " : ""; };
      const html = mode === "all"
        ? (dispatch.length === 0 ? "全員に送っている進路はありません"
          : "全員に送っている進路: " + dispatch.map((d) =>
            `<button data-mr-cancel="${esc(d.route)}" data-mr-il="${esc(d.interlock)}" title="${d.open ? "開通しています。" : "ゲームで開通するのを待っています。"}押すと取り消します">${esc(stName(d.interlock))}${esc(d.route)}${d.open ? "" : "（開通待ち）"} ×</button>`).join(" "))
        : t ? (mine.length === 0 ? `${esc(t.train)} のゲームに${map ? "" : "、この駅の"}進路はありません`
        : `${esc(t.train)} のゲームにある進路: ` + mine.map((g) =>
            `<button data-mr-cancel="${esc(g.route)}" data-mr-il="${esc(g.interlock)}" title="取消">${map ? esc(stName(g.interlock)) : ""}${esc(g.route)} ×</button>`).join(" ")) : "";
      patch(q("game"), html);
      if (map) {
        const num = (id) => parseInt(String(id).replace(/\D+/g, ""), 10) || 0;   // 配線図と同じく館浜（TH76）を左に
        const go = catalog.slice().sort((a, b) => num(b.id) - num(a.id)).map((s) => `<button data-mr-go="${esc(s.id)}" title="${esc(s.name)}の所まで送る">${esc(s.name)}</button>`).join("");
        if (q("go").dataset.html !== go) { q("go").innerHTML = go; q("go").dataset.html = go; }
        showMode();
        tell();
      }
    }

    // 配線図へ、選んでいる列車・ゲームに入っている進路・取消を押したかを知らせる（列車を選んでも図は全部の駅のまま。札の所まで横に送るだけ）
    function tell() {
      const f = q("map") && q("map").contentWindow;
      const t = trains.find((x) => x.train === q("train").value);
      if (!f || !catalog) return;
      // trackOpts: 着発線変更のボタンを置く駅（列車がこれから通る、扱える駅）の、選べる番線といまの番線。trackCircuits: 駅 → 番線 → 軌道回路
      const ids = new Set(catalog.map((s) => s.id));
      const trackOpts = t ? Object.fromEntries((t.stations || []).filter((s) => ids.has(s.stationId)).slice(0, NEAR_COUNT).filter((s) => (s.options || []).length + (s.throughCircuits ? 1 : 0) > 1)
        .map((s) => [s.stationId, { options: s.options, track: s.track, held: !!s.held, through: s.throughCircuits || null }])) : {};
      // tracks: 列車がその駅で使う番線（小窓で、その番線へ行く進路に印を付ける）
      // all: 手動介入の形（配線図のボタンを青にし、routes は全員に送っている進路）
      f.postMessage({ gokkoManual: { train: t ? t.train : "", all: mode === "all", autoRoutes: mode === "all" ? autoTaken : [], routes: sentRoutes() || (t ? t.gameRoutes : []), armed, tracks: t ? Object.fromEntries((t.stations || []).filter((s) => s.track != null).map((s) => [s.stationId, s.track])) : {},
        interlocks: Object.fromEntries(catalog.map((s) => [s.id, s.interlock])), trackOpts, trackCircuits: Object.fromEntries(catalog.map((s) => [s.id, s.tracks || {}])) } }, location.origin);
    }
    const post = (m) => { const f = q("map") && q("map").contentWindow; if (f) f.postMessage(m, location.origin); };

    function setArmed(on) {
      armed = on;
      const b = el.querySelector('[data-mr-act="arm"]');
      if (b) b.classList.toggle("armed", on);
      tell();
    }

    function say(text, bad) {
      const r = q("result");
      r.textContent = text; r.title = text;
      if (map) r.style.color = bad ? "var(--danger)" : "";
    }

    async function run(interlock, route, set) {
      if (!route) return;
      const st = catalog.find((s) => s.interlock === interlock);
      if (mode === "all") {
        const where = `${st ? st.name : interlock} ${route}`;
        // 手動介入の進路でなく、自動進路構成が取っている進路なら、その都度選ぶ（2026-12-07 ユーザーの決定）:
        // 「取消+抑止」（標準。2026-12-07 ユーザーの頼み）＝その列車のその駅を場内抑止・出発抑止にする、「取消」＝抑止にしない（自動進路構成が今の番線・順序で取り直す）
        const auto = !set && !dispatch.some((d) => d.interlock === interlock && d.route === route) && autoTaken.find((a) => a.interlock === interlock && a.route === route);
        let hold = false;
        if (auto) {
          const pick = await choose("通告は完了したか？", `${where}（${auto.train} の自動の進路）を取り消します。\n取消+抑止: ${auto.train} を抑止にします（抑止を解くと、自動で取り直します）\n取消: 抑止にしません（自動進路構成が今の番線・順序で取り直します）`,
            [{ value: "hold", label: "取消+抑止", primary: true }, { value: "cancel", label: "取消" }]);
          if (!pick) { say("取りやめました"); return; }
          hold = pick === "hold";
        } else if (confirm && !set && !(await ask("通告は完了したか？", `${where} を取消します（全員のゲームから）`))) { say("取りやめました"); return; }
        try {
          let r = await api("POST", "/route/dispatch", { interlock, route, set, confirmed: !!confirm || !!auto, hold });
          // 確かめずに送って、列車が接近していると言われたら、通告を確かめて送り直す
          if (r.needConfirm) {
            if (!(await ask("通告は完了したか？", r.message))) { say("取りやめました"); return; }
            r = await api("POST", "/route/dispatch", { interlock, route, set, confirmed: true, hold });
          }
          say(r.message, !r.ok);
          await loadDispatch();
          draw();
          after && (await after());
        } catch (e) { say(e.message, true); }
        return;
      }
      const train = q("train").value;
      if (!train) { say("先に列車を選んでください", true); return; }
      if (confirm && !set && !(await ask("通告は完了したか？", `${train} ${st ? st.name : interlock} ${route} を取消します`))) {
        say("取りやめました");
        return;
      }
      try {
        const r = await api("POST", "/route/manual-route", { train, interlock, route, set });
        say(r.message, /ません|ありません/.test(r.message));
        after && (await after());
      } catch (e) { say(e.message, true); }
    }

    el.addEventListener("change", (ev) => {
      if (ev.target.closest(`[data-mr="train"], [data-mr="station"]`)) draw();
      if (map && ev.target.closest('[data-mr="train"]')) { say(q("train").value ? picked(q("train").value) : hint()); post({ gokkoManualFocus: q("train").value }); }
    });
    const picked = (train) => mode === "all" ? `${train} を選びました。進路のボタンで全員のゲームに開通、緑の番線のボタンで着発線を変えます` : `${train} を選びました。進路のボタンで開通、緑の番線のボタンで着発線を変えます`;
    el.addEventListener("click", (ev) => {
      const b = ev.target.closest("button");
      if (!b || !catalog) return;
      if (b.dataset.mrMode) { setMode(b.dataset.mrMode); return; }
      if (b.dataset.mrCancel) { run(b.dataset.mrIl, b.dataset.mrCancel, false); return; }
      if (b.dataset.mrAct === "arm") { setArmed(!armed); return; }
      if (b.dataset.mrGo) { post({ gokkoManualGo: b.dataset.mrGo }); return; }
      if (!b.dataset.mrAct) return;
      const st = catalog.find((s) => s.id === q("station").value);
      if (st) run(st.interlock, q("route").value, b.dataset.mrAct === "set");
    });

    // 配線図から: 列番の札を押した・進路のボタンを押した
    if (map) addEventListener("message", (ev) => {
      const f = q("map");
      if (ev.origin !== location.origin || !f || ev.source !== f.contentWindow || !ev.data) return;
      const d = ev.data;
      // 読み込んだ配線図へ、進路の行き先（小窓に出す「1番線→藤江方」）を1回だけ渡す
      if (d.gokkoManualReady) { mapReady = true; sendInfo(); }
      if (d.gokkoManualTrack) { changeTrack(d.gokkoManualTrack.st, d.gokkoManualTrack.track); return; }
      if (d.gokkoManualPick) {
        if (!trains.some((t) => t.train === d.gokkoManualPick)) { say(`${d.gokkoManualPick} は在線共有モードで走っていません${mode === "all" ? "" : "（手動進路は送れません）"}`, true); return; }
        q("train").value = d.gokkoManualPick;
        draw();
        say(picked(d.gokkoManualPick));
      }
      if (d.gokkoManualRoute) {
        const { st: stId, route, lock, inGame } = d.gokkoManualRoute;
        const st = catalog && catalog.find((s) => s.id === stId);
        if (!st) return;
        const cancel = armed;
        setArmed(false);
        if (lock && !cancel) { say(lock, true); return; }
        if (mode === "all") {
          if (!cancel && inGame) { say(`${st.name} ${route} は取ってあります。取り消すときは［取消］を押してから`, true); return; }
          if (cancel && !inGame) { say(`${st.name} ${route} は、手動介入でも自動進路構成でも取っていません`, true); return; }
          run(st.interlock, route, !cancel);
          return;
        }
        if (!q("train").value) { say("先に列車を選んでください（列番の札を押すか、プルダウンで）", true); return; }
        if (!cancel && inGame) { say(`${q("train").value} のゲームに ${st.name} ${route} は入っています。取り消すときは［取消］を押してから`, true); return; }
        run(st.interlock, route, !cancel);
      }
    });

    // 着発線変更（配線図の番線のボタン）: 選んだ列車のその駅の番線を変える（列車別設定の番線と同じ。取ってある進路はサーバーが取り直す）。
    // 変えたあと、新しい番線への進路をほかの列車の自動の進路がふさいでいれば、その列車の進路の取り直しを持ちかける
    async function changeTrack(stId, track) {
      const t = trains.find((x) => x.train === q("train").value);
      const st = catalog && catalog.find((s) => s.id === stId);
      if (!t || !st) return;
      const s = (t.stations || []).find((x) => x.stationId === stId);
      const from = s && s.track != null ? `${s.track}番線` : "通過";
      // track 0 は本線通過（番線を使わずに本線を通り抜ける。通過できる駅だけ。サーバーの CentralControl.ThroughTrack）
      const nm = track === 0 ? "本線通過" : `${track}番線`;
      // 番線を変えるとき・抑止を外すときは、出発をすぐ取るか、出発を抑止にするかをその都度選ぶ（2026-12-07 ユーザーの頼み）。
      // 番線を変えたあとに出発順序を入れ替える間に、出発の進路を取られると困るため（新野崎で準急を 1番線に入れて特急を先に出す、
      // 山線で交換の番線を変える）。先頭（標準）は、発車時機が勝手に決まらない「出発抑止」の側。
      // ・出発抑止: その駅の出発抑止を入れ（出所は司令員。自動では外れない）、場内の抑止は外す。場内（その番線への進路）だけ取る
      // ・出発もすぐ取る: 抑止をすべて外す（場内・出発とも自動進路構成が取る）
      // ・抑止のまま（抑止中の列車だけ）: 番線だけ変え、抑止はそのまま
      // 抑止を外すのは司令員の操作なので、出所（司令員の手・手動進路の取消）を問わず外す。出発抑止を解くのは、オレンジの番線のボタンか列車別設定
      const held = !!(s && s.held);
      const hold = (kind, on) => api("POST", "/route/hold", { train: t.train, station: stId, hold: on, kind });
      // 出発抑止を先に入れてから場内の抑止を外す（その間に出発の進路を取られないように）
      const apply = async (pick) => {
        if (pick === "depart") { await hold("depart", true); await hold("arrive", false); }
        else if (pick === "go") await hold("both", false);
      };
      const done = { depart: "場内だけ取り、出発は抑止にしました", go: "抑止はなしで、場内・出発とも自動で取ります", keep: "抑止のままです" };
      const departLabel = held ? "出発抑止（場内の抑止は解除）" : "出発抑止";
      if (s && (track === 0 ? s.track == null : String(s.track) === String(track))) {
        if (!held) return;
        const pick = await choose("抑止を解除して開通しますか？", `${t.train} ${st.name} ${nm}: 抑止を外します。自動進路構成が、この進路を取ります（ほかの列車がいれば、あくのを待ちます）`,
          [{ value: "depart", label: "場内だけ開通（出発は抑止）", primary: true }, { value: "go", label: "抑止解除+開通" }]);
        if (!pick) { say("取りやめました"); return; }
        try {
          await apply(pick);
          say(`${t.train} ${st.name} ${nm}: ${done[pick]}`);
          after && (await after());
        } catch (e) { say(e.message, true); }
        return;
      }
      const detail = `${t.train} ${st.name}: ${from} → ${nm}（取ってある進路は、列車がまだ入っていなければ取り直します）${held ? `\n${t.train} はこの駅で抑止中です` : ""}`;
      const pick = await choose("番線を変えますか？", detail,
        [{ value: "depart", label: `番線変更+${departLabel}`, primary: true }, { value: "go", label: held ? "番線変更+抑止解除" : "番線変更（出発もすぐ取る）" },
          ...(held ? [{ value: "keep", label: "番線変更（抑止のまま）" }] : [])]);
      if (!pick) { say("取りやめました"); return; }
      try {
        // 出発抑止は番線を変える前に入れる（変えた直後の周期で出発を取られないように）
        if (pick === "depart") await hold("depart", true);
        await api("POST", "/route/track", { train: t.train, station: stId, track });
        if (pick === "depart") await hold("arrive", false);
        else if (pick === "go" && held) await hold("both", false);
        say(`${t.train} ${st.name} を ${nm}に変えました。${done[pick]}`);
        after && (await after());
      } catch (e) { say(e.message, true); return; }
      setTimeout(() => checkBlocked(t.train, stId, track), 1500);   // 自動進路構成が次の周期で判断してから見る
    }

    async function checkBlocked(train, stId, track) {
      let list;
      try { list = (await api("GET", "/trains")).trains || []; } catch (e) { return; }
      const s = ((list.find((x) => x.train === train) || {}).stations || []).find((x) => x.stationId === stId);
      if (!s || String(s.track) !== String(track)) return;
      const name = s.name || stId;
      const disp = /司令員の進路（([^）]+)）/.exec(s.status || "");
      if (disp) { say(`${train} ${name} ${track}番線: 取ってある進路 ${disp[1]} が先です（手動介入で取り消すと、自動で取ります）`, true); return; }
      const m = /進路が重なる（([^）]+)）/.exec(s.status || "");
      if (!m) return;
      const other = m[1];
      if (!(await ask(`${other} の進路がふさいでいます`, `${train} の ${name} ${track}番線への進路を、${other} の自動の進路がふさいでいます。${other} の ${name}の進路を取り消して、自動進路構成に今の指示で取り直させますか？`))) {
        say(`${train} は ${other} の進路が解けるのを待ちます`);
        return;
      }
      const go = async (confirmed) => api("POST", "/route/retake", { train: other, station: stId, kind: "both", confirmed });
      try {
        let r = await go(false);
        if (r.needConfirm) {
          if (!(await ask("通告は完了したか？", r.message))) { say("取りやめました"); return; }
          r = await go(true);
        }
        say(r.message, !r.ok);
        after && (await after());
      } catch (e) { say(e.message, true); }
    }

    // 全員に送っている進路（司令員の進路）を読む
    async function loadDispatch() {
      if (!map) return;
      try { dispatch = await api("GET", "/route/dispatch"); } catch (e) { /* 次の読み込みで */ }
      // 自動進路構成が取っている進路（手動介入の［取消］で「取消」・「取消+抑止」を選んで取り消せる。/route/retake の一覧）
      try {
        const rows = (await api("GET", "/route/retake")).rows || [];
        const ilOf = (id) => (catalog.find((s) => s.id === id) || {}).interlock;
        autoTaken = rows.flatMap((x) => [...x.arrive.routes, ...x.depart.routes].map((route) => ({ interlock: ilOf(x.stationId), route, train: x.train })));
      } catch (e) { /* 次の読み込みで */ }
    }
    if (map) { showMode(); say(hint()); }

    // 配線図が読めたら、進路の行き先と今の状態を渡す（進路の一覧がまだなら、読めてから）
    let mapReady = false;
    function sendInfo() {
      if (!mapReady || !catalog) return;
      mapReady = false;
      post({ gokkoManualInfo: Object.fromEntries(catalog.map((s) => [s.id, Object.fromEntries(s.routes.map((r) => [r.name, [r.from, r.to].filter(Boolean).join("→")]))])) });
      tell();
      if (q("train").value) post({ gokkoManualFocus: q("train").value });
    }

    return {
      async update(list) {
        trains = list || [];
        if (!catalog) { try { catalog = await api("GET", "/route/catalog"); } catch (e) { return; } sendInfo(); }
        await loadDispatch();
        if (el.contains(document.activeElement) && document.activeElement.tagName === "SELECT") return;
        draw();
      }
    };
  }

  // 自動運転列車（にぎやかし。サーバーだけで走る列車）: アリ/ナシの切り替え・手で出す・一覧（管理画面と司令用管理画面で共通）。
  // showSpeed: 走っている速さを出すか（管理画面だけ）。api(method, path, body) はその画面の API（/api/admin か /api/dia）を呼ぶ
  let aiPanelSeq = 0;
  // onTrains: 一覧を読むたびに、走っている列車の一覧を渡す（司令用管理画面が、運休の候補を上に出すのに使う）
  // title: 見出し（司令用管理画面はメニューと同じ「自動運転列車」にする）
  function aiTrainPanel({ el, api, showSpeed = false, onTrains = null, title = "自動運転列車（にぎやかし）" }) {
    const name = "aiMode" + (++aiPanelSeq);
    el.innerHTML = `<h2 title="サーバーだけで走る列車。ロープレ時刻が動いている間だけ走ります。運転画面を出た継続乗務の列車は、3分たつと自動運転が引き継ぎます">${esc(title)}</h2>
      <div class="row"><b>自動運転列車</b>
        <label title="ダイヤの列車を時刻に合わせて出します（プレイヤーが運転している列車は除く）"><input type="radio" name="${name}" value="on"> アリ</label>
        <label><input type="radio" name="${name}" value="off"> ナシ</label>
      </div>
      <div class="row"><b title="走らせる運行番号に印を付けます。再起動すると「なし」に戻ります">試運転</b>
        <span data-ai="trialNone"></span>
      </div>
      <div data-ai="trial" style="margin:0 0 8px 1.5em"></div>
      <h3 style="margin:12px 0 4px">手で出す</h3>
      <div class="row">
        <input data-ai="train" placeholder="列番（例: 1651）" size="12" title="打つと、下の一覧をその列番で絞り込みます">
        <input data-ai="cars" type="number" min="1" max="10" placeholder="運行" title="空なら運行ごとの両数（表にない運行は6両）" style="width:4em"><span>両</span>
        <select data-ai="station" title="出す場所"><option value="">次の駅</option></select>
        <button data-ai="add" class="primary">手で出す</button>
        <button data-ai="clear">全部消す</button>
      </div>
      <div data-ai="msg" class="two" style="height:34px;margin:2px 0 6px;font-weight:bold"></div>
      <div class="muted one" data-ai="candsHead"></div>
      <div data-ai="cands" style="height:200px;overflow:auto;margin-bottom:8px"></div>
      <h3 style="margin:12px 0 4px">走っている自動運転列車</h3>
      <div data-ai="list"></div>
      <div data-ai="carsProblems" class="muted" style="margin-top:8px"></div>`;
    const q = (k) => el.querySelector(`[data-ai="${k}"]`);
    let cands = [];

    // 出す場所: 駅（出す番線は時刻表のとおり）と、駅の引上げ線。引上げ線の値は「#軌道回路」
    function showPlaces(places) {
      const sel = q("station");
      if (sel.options.length > 1) return;
      sel.innerHTML = `<option value="">次の駅</option>` + places.map((p) => `<option>${esc(p.name)}</option>`
        + p.sidings.map((s) => `<option value="#${esc(s.circuit)}">${esc(p.name)} ${esc(s.label)}</option>`).join("")).join("");
    }

    // 結果の表示: 手入力の欄のすぐ下に、次の操作をするまで出したままにする（すぐ消える通知だと読めないため）
    function setMsg(text, ok) {
      const m = q("msg");
      if (!text) { m.textContent = ""; return; }
      const d = new Date(), p = (x) => String(x).padStart(2, "0");
      m.textContent = `${p(d.getHours())}:${p(d.getMinutes())}:${p(d.getSeconds())}　${text}`;
      m.style.color = ok ? "var(--ok)" : "var(--danger)";
    }

    // 手で出せる列車（走っていない、これから発車する列車）の一覧。列番の欄に打った文字で絞り込む
    function showCands() {
      const f = q("train").value.trim();
      const shown = f ? cands.filter((c) => c.train.includes(f)) : cands;
      q("candsHead").textContent = cands.length === 0 ? "走らせられる列車はありません（ロープレ時刻が止まっている・これから1時間に発車する列車がない）"
        : `走らせられる列車（走っていない、これから1時間に発車する列車。早い順）${f ? `：「${f}」を含む ${shown.length}本` : `：${cands.length}本`}`;
      const html = shown.length === 0 ? (cands.length && f ? `<div class="muted">一覧にありません。列番を確かめて［手で出す］を押すと、出せない理由が出ます。</div>` : "")
        : `<table class="ft">${cols(80, 60, 0, 110, 46, 100, 78)}${shown.map((c) => `<tr data-k="${esc(c.train)}"><td><b>${esc(c.train)}</b></td><td class="muted">${esc(c.type)}</td>`
          + `<td>${esc(c.station)} ${esc(c.dep)}発</td><td class="muted">${esc(c.dest)}行</td><td class="muted">${c.cars}両</td>`
          + `<td class="muted">${c.pending ? "自動で出る予定" : ""}</td>`
          + `<td><button class="primary" data-ai-run="${esc(c.train)}" data-ai-station="${esc(c.station)}">走らせる</button></td></tr>`).join("")}</table>`;
      patch(q("cands"), html);
    }

    // 試運転: 運行番号ごとの印（いくつでも選べる。どれも付いていなければ「なし」）
    let trialBusy = false;
    // 運行番号（"24"・"24S"）の並べ方: 数字の順、同じ数字ならアルファベットなし→あり
    const unyoCmp = (a, b) => (parseInt(a, 10) - parseInt(b, 10)) || (a < b ? -1 : a > b ? 1 : 0);
    function showTrials(trials, on) {
      const box = q("trial");
      if (trialBusy) return; // 送っている最中は書き換えない
      patch(box, trials.length === 0 ? `<div class="muted">時刻表に試運転はありません</div>` : trials.map((t) =>
        `<div class="one"><label><input type="checkbox" data-trial="${esc(t.unyo)}"${on.map(String).includes(String(t.unyo)) ? " checked" : ""}> <b>運行${esc(t.unyo)}</b> ${esc(t.trains.join("・"))}`
        + ` <span class="muted">${esc(t.from)} ${esc(t.dep || "")}発〜${esc(t.to)} ${esc(t.arr || "")}着</span></label></div>`).join(""));
      q("trialNone").textContent = on.length === 0 ? "なし" : `運行 ${[...on].map(String).sort(unyoCmp).join("・")}`;
    }

    // 前の読み込みが終わっていなければ重ねて投げず、終わったらもう1回だけ読む（遅いとき、古い答えがあとから来て表示が戻らないように）
    let refreshing = false, refreshAgain = false;
    async function refresh() {
      if (refreshing) { refreshAgain = true; return; }
      refreshing = true;
      try { do { refreshAgain = false; await refreshOnce(); } while (refreshAgain); } finally { refreshing = false; }
    }
    async function refreshOnce() {
      try {
        const d = await api("GET", "/ai-trains");
        for (const r of el.querySelectorAll(`input[name="${name}"]`)) r.checked = (r.value === "on") === !!d.enabled;
        const probs = d.carsProblems || [];
        patch(q("carsProblems"), probs.length ? `<b>両数の表（Data/UnyoCars.csv・TrainCars.csv）のおかしな所:</b> ${probs.map(esc).join("　")}` : "");
        showTrials(d.trials || [], d.trialsOn || []);
        showPlaces(d.places || []);
        cands = d.candidates || [];
        showCands();
        const list = d.trains || [];
        const html = list.length === 0 ? `<div class="muted">走っていません</div>`
          : `<table class="ft tall">${showSpeed ? cols(120, 44, 140, 64, 0, 110, 60) : cols(120, 44, 140, 0, 110, 60)}${list.map((t) => `<tr data-k="${esc(t.id)}"><td>${trainTag(t.train)}${t.auto ? ` <span class="muted">自動</span>` : ""}</td><td class="muted">${t.cars}両</td>`
            + `<td><div class="two">${esc(t.where)}</div></td>${showSpeed ? `<td style="text-align:right">${Number(t.speedKmh).toFixed(0)}km/h</td>` : ""}`
            + `<td class="muted"><div class="two">${esc(t.status)}</div></td>`
            // 運休の候補: 遅れが10分を超えたが、司令員の出勤中なのでサーバーは消していない（AiTrains.RemoveIfLate）。消すかは司令員が決める
            + `<td>${t.cancelCandidate ? `<div class="two"><b class="ng">運休の候補（${t.lateMinutes}分遅れ）</b></div>` : ""}</td>`
            + `<td><button data-ai-remove="${esc(t.id)}">消す</button></td></tr>`).join("")}</table>`;
        patch(q("list"), html);
        if (onTrains) onTrains(list);
      } catch (e) { console.warn("自動運転列車の欄を読めませんでした", e); } // 接続の失敗は画面の上の表示に出る
    }

    // 送って、結果を手入力の欄の下に出す。うまくいったら true
    async function call(method, path, body) {
      setMsg("");
      let ok = false;
      try { const r = await api(method, path, body); ok = true; setMsg((r && r.message) || "", true); }
      catch (e) { setMsg(e.message || "うまくいきませんでした", false); }
      refresh();
      return ok;
    }

    q("trial").addEventListener("change", async () => {
      const unyos = [...q("trial").querySelectorAll("input[data-trial]:checked")].map((c) => c.dataset.trial);
      trialBusy = true;
      try { await call("POST", "/ai-trains/trial", { unyos }); } finally { trialBusy = false; }
      refresh();
    });
    el.addEventListener("change", async (ev) => {
      if (ev.target.name !== name) return;
      const on = ev.target.value === "on";
      if (!on && !(await ask("自動運転列車をナシにしますか？", "走っている自動運転の列車は、全部すぐに消えます。"))) { refresh(); return; }
      await call("POST", "/ai-trains/mode", { on });
    });
    // 列番の欄は、出せたときだけ空にする（出せなかったら、そのまま直して押し直せる）
    let adding = false;
    async function addTrain(train, place) {
      const siding = place && place[0] === "#" ? place.slice(1) : null;
      if (adding) return;
      adding = true;
      try {
        if (await call("POST", "/ai-trains/add", { train, cars: Number(q("cars").value) || 0, station: siding ? null : place, siding })) {
          if (q("train").value.trim() === train) q("train").value = "";
          showCands();
        }
      } finally { adding = false; }
    }
    q("add").onclick = () => {
      const train = q("train").value.trim();
      if (!train) { setMsg("列番を入れてください", false); return; }
      addTrain(train, q("station").value || null);
    };
    q("train").addEventListener("keydown", (ev) => { if (ev.key === "Enter") q("add").click(); });
    q("train").addEventListener("input", showCands);
    q("clear").onclick = async () => {
      if (await ask("自動運転の列車を全部消しますか？", "在線もすぐ消えます（アリのままなら、時刻が来た列車はまた出ます）。")) await call("POST", "/ai-trains/remove", {});
    };
    el.addEventListener("click", async (ev) => {
      const run = ev.target.closest("button[data-ai-run]");
      if (run) { addTrain(run.dataset.aiRun, run.dataset.aiStation || null); return; } // 一覧に出ている駅に出す
      const b = ev.target.closest("button[data-ai-remove]");
      if (b) await call("POST", "/ai-trains/remove", { id: b.dataset.aiRemove });
    });

    refresh();
    setInterval(refresh, 1000);
    return { refresh };
  }

  window.GokkoDia = { openPopup, closePopup, isOpen: popupOpen, orderEditor, trainEditor, diagramView, queuePanel, continuePanel, blockSignalPanel, modePanel, stationModePanel, passingPanel, manualRoutePanel, aiTrainPanel, ask, cols, patch, linkTrains, trainTag, TYPE_COLORS, esc, hhmm };
})();
