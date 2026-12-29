// 特発臨（運転整理のために、司令員がその場で立てる臨時列車）。司令用管理画面（diasettings.html）の欄と、ダイヤグラムの◆の窓（diapanel.js）で使う。
// 走っている列車を選び、止まっている駅か、これから通る駅を発駅にしてスジ（列番・種別・行先・停車駅・時刻）を立てる。
// 時刻は標準運転時分から引いた案を、表で直してから立てる。元の列車は発駅で打ち切りになる。
// 自動運転の列車は、発駅に着いて止まったら特発臨の列番に変わって走る。ユーザーの列車は、タブレットに特発臨が出る（列番を入れ直してもらう）。
// 終点のあと「次運用も特発臨」を選ぶと、立てたあと、その終点で折り返す次の特発臨を続けて立てられる（いくつでもつなげる）。
// ほかの欄から列車を選んで開くときは GokkoRinji.pick(列番)。◆の窓では「打ち切り」を選ぶと、後運用の下に出る（GokkoRinji.popupHtml / popupEvent）。
window.GokkoRinji = (() => {
  const esc = Gokko.esc;
  const suffix = { 特急: "A", 急行: "B", 準急: "C", 区急: "D", 快急: "K" };
  let picker = null;

  // 列番の案: 元の列車の数字を使い、向きに合わせて最後の桁を奇数（下り）・偶数（上り）にする。回送は「臨回」、ほかは「臨」を頭に付ける
  // 出庫（元の列車がない）は、今のロープレ時刻の時分（13:47 → 1347）を使う
  function suggest(from, type, down) {
    if (!from) from = window.GokkoClock && GokkoClock.isSet() ? GokkoClock.fmt(GokkoClock.now()).replace(/\D/g, "") : "";
    const m = String(from || "").match(/(\d+)(?!.*\d)/);
    if (!m) return "";
    let d = m[1];
    const last = Number(d[d.length - 1]);
    if ((last % 2 === 1) !== down) d = d.slice(0, -1) + (last === 9 ? 8 : last + 1);
    return (type === "回送" ? "臨回" : "臨") + d + (suffix[type] || "");
  }

  const zoneOf = (data, id) => ((data && data.stations || []).find((s) => s.id === id) || {}).zone;

  // 行先の選択肢（発駅を除き、発駅から見た向きを添える）
  function destOptions(data, station, pick) {
    const hz = zoneOf(data, station);
    return [`<option value="">行先</option>`].concat((data.stations || []).filter((s) => s.id !== station).map((s) =>
      `<option value="${esc(s.id)}" ${s.id === pick ? "selected" : ""}>${esc(s.name)}${hz == null ? "" : s.zone > hz ? "（下り）" : "（上り）"}</option>`)).join("");
  }

  // 構内入換の選択肢（行先の欄に並べる。値は「#入換の key」）。circuit は列車がいる（終わる）所の軌道回路、まだ着いていなければ向き dir の列車が着ける番線からのもの
  const shuntsAt = (data, station, circuit, dir) => ((data && data.shunts || {})[station] || []).filter((s) => circuit ? s.circuit === circuit : s.arrive.includes(dir));
  const shuntOptions = (list, pick) => list.map((s) => `<option value="#${esc(s.key)}" ${"#" + s.key === pick ? "selected" : ""}>構内入換 ${esc(s.from)} → ${esc(s.to)}</option>`).join("");
  const destBody = (dest) => dest[0] === "#" ? { dest: null, shunt: dest.slice(1) } : { dest, shunt: null };
  const spotName = (h) => `${h.name} ${h.siding || `${h.track}番線`}`;
  // 列番の案の向き（下りなら true）。構内入換は、できる向きのうち元の列車と同じほうを先に
  function isDown(data, station, dest, shunts, dir) {
    if (dest[0] !== "#") return zoneOf(data, dest) > zoneOf(data, station);
    const dirs = (shunts.find((s) => "#" + s.key === dest) || { dirs: [] }).dirs;
    return (dirs.includes(dir) ? dir : dirs[0]) === "下り";
  }
  // 立ててある特発臨と重ならない列番の案（向きを変えずに 2 ずつ足す）
  function suggestFree(data, from, type, down) {
    let no = suggest(from, type, down);
    for (let i = 0; i < 20 && no && (data.list || []).some((r) => r.number === no); i++) no = no.replace(/\d+/, (d) => String(Number(d) + 2).padStart(d.length, "0"));
    return no;
  }

  const setNames = (sets) => (sets || []).map((s) => s.replace(/ \d+両$/, "")).join("+"); // 編成番号のない車両は「4300形 4両」→「4300形」
  const startTrack = (plan) => plan.track != null ? `${plan.track}番線` : "着いた番線";
  const fromLabel = (plan) => plan.depot ? `出庫（${plan.depot}・${(plan.sets || []).length ? `${plan.sets.join("+")}・${plan.cars}両` : "編成を選んでください"}）`
    : plan.split ? `解放（${plan.split} から${plan.cars}両を切り離す）`
    : plan.after ? `折返（${plan.after} の終点から${plan.cars ? `・${plan.cars}両` : ""}）` : `${plan.train}${plan.cars ? `（${plan.cars}両）` : ""}`;

  // スジの案の表（停車駅・時刻・番線を直せる）。attr は欄ごとの印（data-xx-）
  function planTable(plan, number, linkTurn, a, couple, chain) {
    const n = plan.stops.length;
    if (plan.shunt) return `<div style="margin:6px 0">${esc(fromLabel(plan))} → <b>${esc(number || "（列番）")}</b>（${esc(plan.type)}・${esc(plan.dir)}）
        ${esc(plan.stationName)} 構内入換 ${esc(plan.shunt.from)} → ${esc(plan.shunt.to)}</div>
      <div class="row" style="margin-top:6px"><span data-${a}i="0"><label>入換の時刻 <input data-${a}dep size="8" value="${esc(plan.stops[0].dep || "")}"></label></span>
        ${a === "" ? afterSelect(plan, false, "", chain) : ""}
        <button data-${a}create class="primary">特発臨を立てる</button>
        <button data-${a}clear>やめる</button></div>`;
    return `<div style="margin:6px 0">${esc(fromLabel(plan))} → <b>${esc(number || "（列番）")}</b>（${esc(plan.type)}・${esc(plan.dir)}）
        ${esc(plan.stationName)} ${plan.siding ? `${esc(plan.siding)}から${plan.track}番線に入れて発車` : `${startTrack(plan)}から`}${plan.afterShunt ? `<span class="muted">（${esc(plan.after)} は ${plan.afterShunt.end}番線に着き、${esc(plan.afterShunt.via || "引上線")}への入換で折り返します）</span>` : ""}${plan.afterBusy ? `<div style="color:var(--danger)">${esc(plan.stationName)}は、この時間、時刻表ではどの番線もほかの列車が使っています。折り返す番線と時刻を確かめてください</div>` : ""}${plan.arriving ? `<span class="muted">（${esc(plan.train)} をこの番線に入れ、止まったら変わります）</span>` : ""}</div>
      <div><table class="ft">${cols(120, 60, 120, 120, 0)}
      <tr class="muted"><td>駅</td><td>停車</td><td>着</td><td>発・通過</td><td>番線</td></tr>
      ${plan.stops.map((s, i) => {
        const fixed = i === 0 && !plan.outside || i === n - 1; // 長野区からの出庫は、三郷を通過にもできる
        return `<tr data-${a}i="${i}"><td>${esc(s.name)}</td>
          <td><label><input type="checkbox" data-${a}stop ${s.stop === "停" ? "checked" : ""} ${fixed ? "disabled" : ""}> ${s.stop === "停" ? "停" : "通"}</label></td>
          <td>${i === 0 || s.stop !== "停" ? "" : `<input data-${a}arr size="8" value="${esc(s.arr || "")}">`}</td>
          <td>${i === n - 1 ? "" : `<input data-${a}dep size="8" value="${esc(s.dep || "")}">`}</td>
          <td>${i === 0 ? startTrack(plan) : s.control && s.stop === "停" ? `<input data-${a}track size="3" value="${s.track ?? ""}" placeholder="自動">` : ""}</td></tr>`;
      }).join("")}</table></div>
      <div class="row" style="margin-top:6px">
        ${a === "" ? afterSelect(plan, linkTurn, couple, chain)
          : plan.depot ? "" : `<label><input type="checkbox" data-${a}link ${linkTurn ? "checked" : ""}> 元の列車の後運用につなぐ（終点が同じ駅のとき）</label>`}
        <button data-${a}create class="primary">特発臨を立てる</button>
        <button data-${a}clear>やめる</button></div>`;
  }

  // 終点のあと（司令用管理画面の欄）: なし・元の列車の後運用につなぐ・次運用も特発臨（終点で折り返して、続けて立てる）・
  // 連結（終点に停車し、あとから着く列車に増結する）
  function afterSelect(plan, linkTurn, couple, chain) {
    const link = !plan.depot && !plan.split && !plan.after && !plan.shunt;
    const next = !!(plan.stops[plan.stops.length - 1] || {}).control; // 終点が進路を扱う駅なら折り返せる
    return `<select data-after title="終点のあと" style="width:380px">
      <option value="" ${!couple && !chain && !(link && linkTurn) ? "selected" : ""}>終点のあと: なし</option>
      ${link ? `<option value="link" ${!couple && !chain && linkTurn ? "selected" : ""}>終点のあと: 元の列車の後運用につなぐ（終点が同じ駅のとき）</option>` : ""}
      ${next ? `<option value="next" ${chain && !couple ? "selected" : ""}>終点のあと: 次運用も特発臨（${plan.shunt ? "" : "終点で折り返す"}特発臨を続けて立てる）</option>` : ""}
      ${(plan.couple || []).map((c) => `<option value="c:${esc(c.train)}" ${couple === c.train ? "selected" : ""}>終点のあと: 連結 ${esc(c.train)}（${esc(c.type)}・${esc((c.time || "").slice(0, 5))}着・${c.track}番線）</option>`).join("")}
    </select>${couple ? ` <span class="muted two" style="order:9; flex:1">終点に着いたら、その番線で増結車「連${esc(couple)}」に変わって待ちます</span>`
      : ""}`;
  }

  // 表で直した時刻・番線を、案に書き戻す
  function readPlan(root, plan, a) {
    if (!plan) return;
    for (const tr of root.querySelectorAll(`[data-${a}i]`)) {
      const s = plan.stops[Number(tr.getAttribute(`data-${a}i`))];
      const ar = tr.querySelector(`[data-${a}arr]`), d = tr.querySelector(`[data-${a}dep]`), t = tr.querySelector(`[data-${a}track]`);
      if (ar) s.arr = ar.value.trim() || null;
      if (d) s.dep = d.value.trim() || null;
      if (t) s.track = t.value.trim() === "" ? null : Number(t.value);
    }
  }

  const cols = (...w) => GokkoDia.cols(...w); // 列の幅（diapanel.js）

  const createBody = (plan, number, linkTurn, couple) => ({
    train: plan.split || plan.after ? null : plan.train, station: plan.station, number, type: plan.type, linkTurn: !plan.depot && !plan.split && !plan.after && !plan.shunt && !couple && linkTurn, shunt: plan.shunt ? plan.shunt.key : null,
    depot: plan.depot || null, split: plan.split || null, after: plan.after || null, couple: couple || null, cars: plan.depot || plan.split ? plan.cars : null, sets: plan.depot ? plan.sets || [] : null,
    stops: plan.stops.map((s) => ({ st: s.st, stop: s.stop, arr: s.arr, dep: s.dep, track: s.track }))
  });

  const confirmText = (plan, number, user) => plan.shunt
    ? `${plan.after || plan.split || plan.train} は ${plan.stationName} で ${number}（${plan.type}）に変わり、${plan.stops[0].dep} に ${plan.shunt.from}から${plan.shunt.to}へ入換をします。`
      + (plan.after ? `${plan.after} の後運用を ${number} にします。` : plan.split ? `切り離すのは${plan.cars}両です。` : `${plan.train} は ${plan.stationName} で打ち切りになります。`)
      + (user ? "ユーザーの列車なので、運転士に列番の入れ直しを伝えてください。" : "")
    : plan.after
    ? `${plan.after} が ${plan.stationName} ${plan.afterShunt ? `${plan.afterShunt.end}番線に着いたら入換で ${plan.track}番線へ移って` : plan.siding ? `${plan.siding}から ${plan.track}番線へ入換をして` : `${plan.track}番線に着いたら`}折り返し、${number}（${plan.type}）として ${plan.stops[0].dep} に ${plan.stops[plan.stops.length - 1].name} へ向けて出します。`
      + `${plan.after} の後運用を ${number} にします。`
    : plan.split
    ? `${plan.split} が ${plan.stationName} ${plan.track}番線に着いたら${plan.cars}両を切り離し、${number}（${plan.type}）として ${plan.stops[0].dep} に ${plan.stops[plan.stops.length - 1].name} へ向けて出します。`
      + `${plan.split} は残りの両数で先へ進みます。`
    : plan.depot
    ? `${plan.outside ? `${plan.depot}（${plan.stationName} ${plan.track}番線から入る）` : `${plan.depot} の ${plan.track}番線`}から ${number}（${plan.type}・${(plan.sets || []).join("+")}・${plan.cars}両）を出庫させ、${plan.stops[0].dep} に ${plan.stops[plan.stops.length - 1].name} へ向けて出します。`
      + (plan.outside ? `自動運転の列車は、時刻の少し前に ${plan.stationName} に現れます。` : "自動運転の列車は、発車時刻の少し前に車庫の番線に出ます。") + "ユーザーが運転するなら、その列番を入れてもらってください。"
    : `${plan.train} は ${plan.stationName} で打ち切りになり、${number}（${plan.type}）として ${plan.stops[0].dep} に ${plan.stops[plan.stops.length - 1].name} へ向けて出ます。`
    + (plan.arriving ? `${plan.train} が ${plan.stationName} に着いて止まったら変わります。` : "")
    + (user ? "ユーザーの列車なので、運転士に列番の入れ直しを伝えてください。" : "");

  // =========================================================================================
  // 司令用管理画面の欄
  // =========================================================================================
  // title: 見出し（司令用管理画面はメニューと同じ「特発臨」にする）
  function panel({ el, api, act, onMessage, title = "特発臨（運転整理の臨時列車）" }) {
    let data = { candidates: [], list: [], types: [], stations: [] };
    const form = { train: "", depot: "", split: "", after: "", chain: false, couple: "", cars: 2, sets: [], station: "", type: "普通", number: "", numberTouched: false, dest: "", dep: "", linkTurn: true };
    let plan = null; // スジの案（表で直す）
    const msg = (m, ok) => onMessage && onMessage(m, ok); // ok: 断りではなく、結果・次の手順

    el.innerHTML = `<h2 title="立てた特発臨は、ロープレ時刻を設定するか、サーバーを再起動すると消えます">${title}</h2>
      <div class="rj-form">
        <select data-f="train"></select>
        <select data-f="station" title="発駅（止まっている駅か、これから通る駅）"></select>
        <select data-f="type"></select>
        <select data-f="dest"></select>
        <label>列番 <input data-f="number" placeholder="臨1347"></label>
        <label>発車 <input data-f="dep" placeholder="3分後"></label>
        <button data-draft class="primary">時刻を引く</button>
        <div class="rj-sub">
          <label data-cars-box style="display:none">両数 <input data-f="cars" type="number" min="1" max="10" value="2" style="width:4em"></label>
          <span data-sets-box style="display:none">充当編成 <span data-sets></span></span></div>
      </div>
      <div data-plan></div>
      <div data-list style="margin-top:8px"></div>`;
    const $ = (sel) => el.querySelector(sel);
    const f = (k) => el.querySelector(`[data-f="${k}"]`);
    const cand = () => data.candidates.find((c) => c.train === form.train);

    // 発駅の選択肢: 止まっている駅、これから通る駅（近い順）
    function stationChoices(c) {
      if (!c) return [];
      return (c.here ? [{ id: c.here.id, label: `${c.here.name}（いま ${c.here.siding || `${c.here.track}番線`}に停車中）` }] : [])
        .concat((c.ahead || []).map((s, i) => ({ id: s.id, label: `${s.name}（${i === 0 ? "次の駅" : "この先"}）` })));
    }

    const depot = () => (data.depots || []).find((d) => d.name === form.depot);
    const splitCand = () => form.split ? data.candidates.find((c) => c.train === form.split) : null;
    const afterRow = () => form.after ? data.list.find((r) => r.number === form.after) : null;
    // 発駅でできる構内入換（出庫にはない）
    function shunts() {
      const c = cand(), sc = splitCand(), ar = afterRow();
      if (form.depot) return [];
      if (ar) return shuntsAt(data, form.station, ar.endCircuit, ar.dir);
      if (sc) return shuntsAt(data, form.station, ((sc.split || []).find((x) => x.id === form.station) || {}).circuit, sc.dir);
      return c ? shuntsAt(data, form.station, c.here && c.here.id === form.station ? c.here.circuit : null, c.dir) : [];
    }

    function fillSelects() {
      const c = cand();
      const setOpts = (sel, html) => { if (document.activeElement !== sel && sel.dataset.html !== html) { sel.innerHTML = html; sel.dataset.html = html; } };
      // 出庫（車庫から出す）は、元の列車の代わりに選ぶ。値は「@車庫の名前」
      const depotOpts = (data.depots || []).map((d) => `<option value="@${esc(d.name)}" ${d.name === form.depot ? "selected" : ""}>出庫（${esc(d.name)}）</option>`);
      // 解放（走っている列車から切り離して出す）は、値が「~元の列番」
      const splitOpts = data.candidates.filter((x) => (x.split || []).length > 0).map((x) =>
        `<option value="~${esc(x.train)}" ${x.train === form.split ? "selected" : ""}>解放: ${esc(x.train)} から切り離す</option>`);
      // 折返（立てた特発臨の終点で折り返して、次の特発臨を続けて立てる）は、値が「^特発臨の列番」
      const afterOpts = data.list.filter((r) => r.chain || r.number === form.after).map((r) =>
        `<option value="^${esc(r.number)}" ${r.number === form.after ? "selected" : ""}>折返: 特発臨 ${esc(r.number)} の終点（${r.shunt ? `${esc(r.station)} ${esc(r.dest)}` : `${esc(r.dest)} ${esc((r.arr || "").slice(0, 5))}着`}）から</option>`);
      const trainOpts = [`<option value="">元の列車を選ぶ（または出庫・解放・折返）</option>`].concat(depotOpts, splitOpts, afterOpts, data.candidates.map((x) =>
        `<option value="${esc(x.train)}" ${x.train === form.train ? "selected" : ""}>${esc(x.train)}（${x.ai ? "自動運転" : "ユーザー"}・${
          x.here ? `${esc(spotName(x.here))}に停車中` : `${esc(x.where || "")}を走行中`}${x.rinji ? `・特発臨 ${esc(x.rinji)} 待ち` : ""}）</option>`));
      if (form.train && !c && !form.depot && !form.split && !form.after) trainOpts.push(`<option value="${esc(form.train)}" selected>${esc(form.train)}（いまは走っていません）</option>`);
      setOpts(f("train"), trainOpts.join(""));
      const dp = depot();
      const sc = splitCand();
      const ar = afterRow();
      const choices = ar ? [{ id: ar.destId, label: `${ar.shunt ? `${ar.station} ${ar.dest}` : ar.dest}（${ar.number} の終点で折り返す）` }]
        : dp ? [{ id: dp.station, label: `${dp.name}（${dp.stationName}）` }]
        : sc ? (sc.split || []).map((x) => ({ id: x.id, label: `${x.name}（${x.track}番線で切り離す）` }))
        : stationChoices(c);
      if ((c || dp || sc || ar) && !choices.some((s) => s.id === form.station)) form.station = choices.length ? choices[0].id : "";
      el.querySelector("[data-cars-box]").style.display = form.split ? "" : "none";
      drawSets();
      setOpts(f("station"), choices.length ? choices.map((s) => `<option value="${esc(s.id)}" ${s.id === form.station ? "selected" : ""}>発駅 ${esc(s.label)}</option>`).join("")
        : `<option value="">発駅</option>`);
      setOpts(f("type"), data.types.map((t) => `<option ${t === form.type ? "selected" : ""}>${esc(t)}</option>`).join(""));
      const sh = shunts();
      if (form.dest[0] === "#" && !plan && !sh.some((s) => "#" + s.key === form.dest)) form.dest = ""; // 列車が動いて、できなくなった
      setOpts(f("dest"), destOptions(data, form.station, form.dest) + shuntOptions(sh, form.dest));
    }

    // ---- 出庫に充てる編成（車両の割り当てと同じ選び方。両数は編成で決まる） ----
    let cars = null; // 選ぶウィンドウを開いたときに読む車両の一覧（catalog・fleet）
    // 編成を選ぶ対象。sets は選んでいる車両、set は選んだあとの処理、own は使用中に数えない運行・特発臨
    const newRinji = () => ({ title: `${form.depot}から出庫`, nagano: form.depot === "長野区", sets: form.sets, set: setSets, own: "" });
    const pop = document.createElement("div");
    pop.hidden = true;
    pop.style.cssText = "position:fixed;z-index:50;max-width:min(520px,94vw);max-height:70vh;overflow:auto;background:var(--panel);color:var(--text);border:1px solid var(--line);border-radius:8px;box-shadow:0 6px 24px rgba(0,0,0,.25);padding:10px 12px;font-size:12px";
    document.body.appendChild(pop);
    const closePop = () => { pop.hidden = true; pop.innerHTML = ""; };
    document.addEventListener("mousedown", (ev) => { if (!pop.hidden && !pop.contains(ev.target)) closePop(); });
    document.addEventListener("keydown", (ev) => { if (ev.key === "Escape" && !pop.hidden) closePop(); });

    function drawSets() {
      $("[data-sets-box]").style.display = form.depot ? "" : "none";
      const html = form.sets.map((s, i) => `<button data-set="${i}" title="押すと差し替える編成を選べます" style="min-width:5.5em">${esc(s.set)}</button>`).join(" ")
        + (form.sets.length ? ` <button data-set="-1" title="枠を足す（併結する編成を選ぶ）">＋</button> <b>${setCars()}両</b>` : `<button data-set="-1">編成を選ぶ</button>`);
      const box = $("[data-sets]");
      GokkoDia.patch(box, html);
    }
    const setCars = () => form.sets.reduce((n, s) => n + s.cars, 0);
    function setSets(list) {
      form.sets = list;
      if (plan && plan.depot) { readPlan($("[data-plan]"), plan, ""); applySets(); }
      drawSets(); drawPlan(); closePop();
    }
    const applySets = () => { plan.sets = form.sets.map((s) => s.set); plan.cars = setCars(); };

    function placePop(at) {
      pop.style.left = Math.max(4, Math.min(at.left, innerWidth - pop.offsetWidth - 8)) + "px";
      const below = at.bottom + 4;
      pop.style.top = (below + pop.offsetHeight > innerHeight - 8 ? Math.max(4, at.top - pop.offsetHeight - 4) : below) + "px";
    }

    // 立てた特発臨の編成を変える。元の列車から立てた特発臨は、元の運行の編成を変える
    async function openEdit(btn, number) {
      const at = btn.getBoundingClientRect();
      const src = (data.formations || []).find((x) => x.number === number);
      if (!src) return;
      try { cars = await api("GET", "/cars"); } catch (e) { msg(e.message); return; }
      const count = Object.fromEntries([...cars.catalog.literals.map((x) => [x.value, x.cars]), ...cars.catalog.nagano.literals.map((x) => [x.value, x.cars]), ...cars.catalog.sets.map((x) => [x.set, x.cars])]);
      const target = {
        title: src.unyo ? `運行${src.unyo} の編成` : `特発臨 ${src.rinji} の編成`, nagano: src.nagano, own: src.unyo || `特発臨 ${src.rinji}`,
        sets: src.parts.map((s) => ({ set: s, cars: count[s] || 0 })), set: (list) => { target.sets = list; draw(); }
      };
      const before = src.parts.join("+");
      const text = () => target.sets.map((s) => s.set).join("+");
      function draw() {
        pop.innerHTML = `<div style="display:flex;gap:8px;align-items:center;margin-bottom:6px"><b>${esc(target.title)}</b><span style="flex:1"></span><button data-pop-close>×</button></div>
          <div>${target.sets.map((s, i) => `<button data-edit="${i}" style="min-width:5.5em">${esc(s.set)}</button>`).join(" ")} <button data-edit="-1" title="併結する編成を足す">＋</button> <b>${target.sets.reduce((n, s) => n + s.cars, 0)}両</b></div>
          ${src.rinji === number ? "" : `<div style="margin-top:8px">${src.unyo ? `運行${esc(src.unyo)}` : `特発臨 ${esc(src.rinji)}`} のほかの列車も変わります</div>`}
          <div style="margin-top:8px"><button data-edit-save class="primary" ${!target.sets.length || text() === before ? "disabled" : ""}>変更する</button></div>`;
        pop.hidden = false;
        pop.onclick = async (ev) => {
          const b = ev.target.closest("button");
          if (!b || b.disabled) return;
          if (b.dataset.popClose !== undefined) return closePop();
          if (b.dataset.edit !== undefined) return drawPicker(target, Number(b.dataset.edit), at);
          if (b.dataset.editSave === undefined) return;
          b.disabled = true;
          try {
            await api("POST", "/rinji/cars", { number, text: text() });
            closePop(); msg(`${target.title}を ${text()} に変えました`, true); await refresh();
          } catch (e) { b.disabled = false; msg(e.message); }
        };
        placePop(at);
      }
      draw();
    }

    async function openSets(btn, index) {
      const at = btn.getBoundingClientRect(); // 読む間に描き直されてもよいように、先に場所を取る
      try { cars = await api("GET", "/cars"); } catch (e) { msg(e.message); return; }
      drawPicker(newRinji(), index, at);
    }

    function drawPicker(target, index, at) {
      const total = target.sets.reduce((n, s) => n + s.cars, 0);
      const cur = index >= 0 ? target.sets[index] : null;
      const want = cur ? cur.cars : 4;
      const base = total - (cur ? cur.cars : 0);
      const fleet = Object.fromEntries((cars.fleet || []).map((x) => [x.set, x]));
      // 選べない理由: いま選んでいる・検査や修繕・ほかの運行や特発臨で使っている
      const why = (x) => target.sets.some((s) => s.set === x.set) ? "もう選んでいます" : fleet[x.set] && fleet[x.set].out ? fleet[x.set].where
        : x.usedBy && x.usedBy !== target.own ? (x.usedBy.startsWith("特発臨") ? `${x.usedBy} に充てています` : `運行${x.usedBy} で走行中です`) : "";
      const item = (value, n, sub, busy) => `<button data-pick="${esc(value)}" data-n="${n}" ${busy ? `disabled title="${esc(busy)}" style="opacity:.4;margin:2px"`
        : base + n > 6 ? `title="選ぶと ${base + n}両になります（6両を超えます）" style="margin:2px;border-color:#e08a00;color:#b36b00"` : `style="margin:2px"`}>${esc(value)}${sub ? `<span class="muted" style="font-size:10px"> ${esc(sub)}</span>` : ""}</button>`;
      const nagano = target.nagano ? cars.catalog.nagano : null; // 長野区からは、長野区の車両だけ
      const literals = (nagano || cars.catalog).literals;
      const sets = nagano ? cars.catalog.sets.filter((x) => nagano.pools.includes(x.pool)) : cars.catalog.sets;
      const sizes = [...new Set(sets.map((x) => x.cars))].sort((a, b) => (a === want ? -1 : b === want ? 1 : a - b));
      // 車庫にいて選べる編成を先に並べる
      pop.innerHTML = `<div style="display:flex;gap:8px;align-items:center;margin-bottom:6px"><b>${esc(target.title)}</b>
          <span class="muted">${cur ? `「${esc(cur.set)}」を差し替える編成を選ぶ` : target.sets.length ? "足す編成を選ぶ" : "充当する編成を選ぶ"}（いま ${total}両。灰色は使用中・検査中、橙は6両を超えます）</span><span style="flex:1"></span><button data-pop-close>×</button></div>`
        + sizes.map((n) => {
          const list = sets.filter((x) => x.cars === n).map((x) => ({ x, busy: why(x) })).sort((a, b) => !!a.busy - !!b.busy);
          return `<div style="margin-top:6px"><b>${n}両の編成</b> <span class="muted">空き ${list.filter((v) => !v.busy).length}本</span></div><div>${list.map((v) => item(v.x.set, n, v.x.model, v.busy)).join("")}</div>`;
        }).join("")
        + (literals.length ? `<div style="margin-top:6px"><b>編成番号のない車両</b></div><div>${literals.map((x) => item(x.value, x.cars, `${x.cars}両`, "")).join("")}</div>` : "")
        + (cur ? `<div style="margin-top:8px"><button data-pop-remove>この枠を外す</button></div>` : "");
      pop.hidden = false;
      pop.onclick = (ev) => {
        const b = ev.target.closest("button");
        if (!b || b.disabled) return;
        if (b.dataset.popClose !== undefined) return closePop();
        if (b.dataset.popRemove !== undefined) return target.set(target.sets.filter((_, i) => i !== index));
        if (b.dataset.pick === undefined) return;
        const v = { set: b.dataset.pick, cars: Number(b.dataset.n) };
        target.set(index >= 0 ? target.sets.map((s, i) => (i === index ? v : s)) : [...target.sets, v]);
      };
      placePop(at);
    }

    function autoNumber() {
      if (form.numberTouched || !(form.train || form.depot || form.split || form.after) || !form.dest || !form.station) return;
      form.number = suggestFree(data, form.train || form.split || form.after, form.type, isDown(data, form.station, form.dest, shunts(), (cand() || splitCand() || afterRow() || {}).dir));
      f("number").value = form.number;
    }

    // 編成のボタン（変えられる特発臨だけ）。元の列車から立てた特発臨は、元の運行番号を添える
    function carsButton(number) {
      const s = (data.formations || []).find((x) => x.number === number);
      return s ? `${s.unyo ? `運行${esc(s.unyo)} ` : s.rinji !== number ? `特発臨 ${esc(s.rinji)} ` : ""}<button data-edit-cars="${esc(number)}" title="編成を変える">${esc(s.parts.join("+") || "編成を選ぶ")}</button>` : "";
    }

    function drawList() {
      const html = data.list.length === 0 ? `<div class="muted">立てた特発臨はありません</div>`
        : `<table class="ft">${cols(76, 52, 132, 132, 104, 88, 0, 70)}<tr class="muted"><td>列番</td><td>種別</td><td>元の列車</td><td>発</td><td>行先</td><td>後運用</td><td>状態</td><td></td></tr>${data.list.map((r) => `
          <tr data-k="${esc(r.number)}"><td><b>${esc(r.number)}</b></td><td>${esc(r.type)}</td><td>${esc(r.from)}${r.depot ? `<br><b>${carsButton(r.number) || !(r.sets || []).length ? "" : `${esc(setNames(r.sets))}・`}${r.cars}両</b>` : ""}<div>${carsButton(r.number)}</div></td>
            <td>${esc(r.station)} ${r.shunt ? esc(r.shunt.split(" → ")[0]) : r.track != null ? `${r.track}番線` : "（着いた番線）"}<br>${esc(r.dep)}</td><td>${r.shunt ? `${esc(r.dest)}<br>構内入換` : `${esc(r.dest)}<br>${esc(r.arr)}着`}</td>
            <td>${r.couple ? `連結 ${esc(r.couple)}` : r.turn ? esc(r.turn) : `<span class="muted">なし</span>`}</td>
            <td><div class="two">${r.started ? `<span class="ok">${r.depot ? "出庫しました" : r.split ? "切り離して走り出しました" : r.after ? "折り返して走り出しました" : "列番を変えて走り出しました"}</span>`
              : r.after ? `<span class="muted">${esc(r.after)} が ${esc(r.station)} で折り返すのを待っています</span>`
              : r.depot ? `<span class="muted">発車時刻の少し前に出ます</span>`
              : r.split ? `<span class="muted">${esc(r.split)} が ${esc(r.station)} で${r.cars}両を切り離すのを待っています</span>`
              : `<span class="muted">${esc(r.from)} が ${esc(r.station)} で変わるのを待っています</span>`}</div></td>
            <td><button data-cancel="${esc(r.number)}" class="danger">取消</button></td></tr>`).join("")}</table>`;
      const box = $("[data-list]");
      GokkoDia.patch(box, html);
    }

    const drawPlan = () => { $("[data-plan]").innerHTML = plan ? planTable(plan, form.number, form.linkTurn, "", form.couple, form.chain) : ""; };

    async function draft(stopAt) {
      try {
        plan = await api("POST", "/rinji/draft", { train: form.depot || form.split || form.after ? null : form.train, depot: form.depot || null, split: form.split || null, after: form.after || null,
          cars: form.split ? form.cars : form.depot && form.sets.length ? setCars() : null,
          station: form.station, type: form.type, number: form.number, ...destBody(form.dest), dep: form.dep || null, stopAt: stopAt || null });
        if (plan.depot) applySets();
        msg("");
      } catch (e) { plan = null; msg(e.message); }
      drawPlan();
    }

    el.addEventListener("change", (ev) => {
      const t = ev.target;
      if (t.dataset.f === "train") {
        const v = t.value;
        form.depot = v.startsWith("@") ? v.slice(1) : ""; form.split = v.startsWith("~") ? v.slice(1) : ""; form.after = v.startsWith("^") ? v.slice(1) : "";
        form.train = form.depot || form.split || form.after ? "" : v;
        form.chain = false;
        form.sets = [];
        if (form.split) { form.cars = 2; f("cars").value = form.cars; }
        form.station = ""; form.dest = ""; form.couple = ""; form.numberTouched = false; plan = null; drawPlan(); fillSelects();
      }
      // 両数・列番を変えても、表で直した時刻・番線は残す（表を描き直す前に読み取る）
      else if (t.dataset.f === "cars") { form.cars = Math.max(1, Math.min(10, Number(t.value) || 2)); t.value = form.cars; if (plan) { readPlan($("[data-plan]"), plan, ""); plan.cars = form.cars; } drawPlan(); }
      else if (t.dataset.f === "station") { form.station = t.value; form.dest = ""; plan = null; drawPlan(); fillSelects(); }
      else if (t.dataset.f === "type") { form.type = t.value; autoNumber(); if (plan) { readPlan($("[data-plan]"), plan, ""); draft(); } }
      else if (t.dataset.f === "dest") {
        form.dest = t.value; form.couple = "";
        if (form.dest[0] === "#") { form.type = "回送"; form.chain = false; }
        autoNumber(); plan = null; drawPlan(); fillSelects();
      }
      else if (t.dataset.f === "number") { form.number = t.value.trim(); form.numberTouched = form.number !== ""; readPlan($("[data-plan]"), plan, ""); drawPlan(); }
      else if (t.dataset.f === "dep") form.dep = t.value.trim();
      else if (t.dataset.link !== undefined) form.linkTurn = t.checked;
      else if (t.dataset.after !== undefined) {
        // 終点のあと: 連結なら、特発臨は自分の列番で走り、終点で増結車（連＋相手の列番）に変わる
        const v = t.value;
        form.couple = v.startsWith("c:") ? v.slice(2) : "";
        form.linkTurn = v === "link";
        form.chain = v === "next";
        readPlan($("[data-plan]"), plan, "");
        drawPlan();
      }
      else if (t.dataset.stop !== undefined && plan) {
        // 停車駅を変えたら、時刻を引き直す（発車時刻は今の表のまま）
        readPlan($("[data-plan]"), plan, "");
        plan.stops[Number(t.closest("tr").dataset.i)].stop = t.checked ? "停" : "通";
        form.dep = plan.stops[0].dep || form.dep;
        f("dep").value = form.dep;
        draft(plan.stops.filter((s) => s.stop === "停").map((s) => s.st));
      }
    });

    el.addEventListener("click", async (ev) => {
      const b = ev.target.closest("button");
      if (!b) return;
      if (b.dataset.set !== undefined) {
        await openSets(b, Number(b.dataset.set));
      } else if (b.dataset.editCars !== undefined) {
        await openEdit(b, b.dataset.editCars);
      } else if (b.dataset.draft !== undefined) {
        form.number = f("number").value.trim(); form.dep = f("dep").value.trim();
        if (!form.train && !form.depot && !form.split && !form.after) { msg("元の列車か、出庫・解放・折返を選んでください"); return; }
        if (!form.dest) { msg("行先を選んでください"); return; }
        await draft();
      } else if (b.dataset.clear !== undefined) {
        plan = null; drawPlan();
      } else if (b.dataset.create !== undefined && plan) {
        readPlan($("[data-plan]"), plan, "");
        form.number = f("number").value.trim();
        if (!form.number) { msg("列番を入れてください"); return; }
        if (form.depot && !form.sets.length) { msg("充当する編成を選んでください"); return; }
        const c = cand();
        if (!(await GokkoDia.ask(`特発臨 ${form.number} を立てますか？`, confirmText(plan, form.number, c && !c.ai)
          + (form.couple ? `終点に着いたら連${form.couple}に変わり、${form.couple} に連結します。` : "")
          + (form.chain && !form.couple ? `立てたあと、${plan.shunt ? `${plan.stationName} ${plan.shunt.to}から出る` : `${plan.stops[plan.stops.length - 1].name}で折り返す`}次の特発臨を続けて入れます。` : "")))) return;
        try {
          const made = form.number;
          await api("POST", "/rinji", createBody(plan, form.number, form.linkTurn, form.couple));
          // 次運用も特発臨: 立てた特発臨の終点で折り返す次の特発臨を、続けて入れる（発駅はその終点。種別は引き継ぐ）
          const chainFrom = form.chain && !form.couple ? { number: form.number, station: plan.stops[plan.stops.length - 1].st } : null;
          plan = null; form.sets = []; drawSets(); form.couple = ""; form.chain = false; form.numberTouched = false; form.number = ""; f("number").value = ""; form.dep = ""; f("dep").value = "";
          if (chainFrom) { form.after = chainFrom.number; form.train = ""; form.depot = ""; form.split = ""; form.station = chainFrom.station; form.dest = ""; form.linkTurn = false; }
          drawPlan(); msg(chainFrom ? `特発臨 ${made} を立てました。続けて、次の特発臨の行先・列番を入れ、［時刻を引く］を押してください` : `特発臨 ${made} を立てました`, true); await refresh();
        } catch (e) { msg(e.message); }
      } else if (b.dataset.cancel) {
        const r = data.list.find((x) => x.number === b.dataset.cancel);
        // 折り返してつないだ特発臨（そのあとにつないだものも）は、一緒に取り消す
        const chained = [];
        for (let no = b.dataset.cancel, n; (n = data.list.find((x) => x.after === no)) && !chained.includes(n.number);) { chained.push(n.number); no = n.number; }
        if (!(await GokkoDia.ask(`特発臨 ${b.dataset.cancel} を取り消しますか？`,
          (r && r.started ? "もう走り出しています。自動運転の列車なら消えます。" : r && r.depot ? "出庫をやめます。" : r && r.split ? "切り離しをやめます。"
            : r && r.after ? `${r.after} の折り返しをやめます（${r.after} の後運用はなしに戻ります）。` : `${r ? r.from : ""} の打ち切りも外し、元の時刻表に戻します。`)
          + (chained.length ? `折り返してつないだ特発臨 ${chained.join("・")} も取り消します。` : "")))) return;
        await act("POST", "/rinji/cancel", { number: b.dataset.cancel });
        await refresh();
      }
    });

    async function refresh() {
      try { data = await api("GET", "/rinji"); } catch (e) { return; }
      fillSelects();
      drawList();
    }

    picker = (train) => {
      form.train = String(train || "").toUpperCase(); form.depot = ""; form.sets = []; form.split = ""; form.after = ""; form.chain = false; form.couple = ""; form.station = ""; form.dest = ""; form.numberTouched = false; plan = null; drawPlan(); fillSelects();
      if (window.GokkoLayout) GokkoLayout.show(el); else el.scrollIntoView({ behavior: "smooth" }); // 司令用管理画面では、特発臨の欄を枠に出す
    };

    refresh();
    setInterval(refresh, 2000);
    return { refresh };
  }

  // =========================================================================================
  // ◆の窓（diapanel.js）: 「打ち切り」を選んだ駅を発駅にして立てる。後運用の下に出す
  // p.rinji にこの窓の入力を持つ。redraw() で窓を描き直す
  // =========================================================================================
  function popupState(p, train, station, redraw) {
    let st = p.rinji;
    if (!st || st.train !== train || st.station !== station) {
      st = p.rinji = { train, station, data: null, loading: false, type: "普通", dest: "", number: "", numberTouched: false, dep: "", plan: null, linkTurn: true, err: "" };
    }
    if (!st.data && !st.loading && p.api) {
      st.loading = true;
      p.api("GET", "/rinji").then((d) => { st.data = d; }).catch((e) => { st.err = e.message; }).finally(() => { st.loading = false; redraw(); });
    }
    return st;
  }

  const popupCand = (st) => (st.data.candidates || []).find((c) => c.train === st.train);
  function popupShunts(st) {
    const c = popupCand(st);
    return c ? shuntsAt(st.data, st.station, c.here && c.here.id === st.station ? c.here.circuit : null, c.dir) : [];
  }

  function popupHtml(p, tr, m, redraw) {
    if (!p.api) return "";
    const st = popupState(p, tr.train, m.stationId, redraw);
    const head = `<div class="ttl">特発臨（${esc(m.name)} を発駅にして、運転整理の臨時列車を立てる）</div>`;
    const err = st.err ? `<div style="color:var(--danger)">${esc(st.err)}</div>` : "";
    if (!st.data) return `<div class="grp">${head}${err}<div class="muted">読み込み中…</div></div>`;
    const mine = (st.data.list || []).find((r) => r.from === tr.train && !r.started);
    if (mine) return `<div class="grp">${head}${err}
      <div><b>${esc(mine.number)}</b>（${esc(mine.type)}）${esc(mine.station)} ${mine.shunt ? `構内入換 ${esc(mine.shunt)} ${esc(mine.dep)}` : `${esc(mine.dep)}発 → ${esc(mine.dest)} ${esc(mine.arr)}着`}
        <span class="muted">${esc(tr.train)} が ${esc(mine.station)} で変わるのを待っています</span></div>
      <div class="row" style="margin:4px 0 0"><button data-rj-cancel="${esc(mine.number)}" class="danger">特発臨を取消</button></div></div>`;
    const types = (st.data.types || []).map((t) => `<option ${t === st.type ? "selected" : ""}>${esc(t)}</option>`).join("");
    return `<div class="grp">${head}${err}
      <div class="row" style="margin:0">
        <select data-rj-f="type">${types}</select>
        <select data-rj-f="dest">${destOptions(st.data, m.stationId, st.dest)}${shuntOptions(popupShunts(st), st.dest)}</select>
        <input data-rj-f="number" size="9" placeholder="列番" value="${esc(st.number)}">
        <input data-rj-f="dep" size="8" placeholder="発車（3分後）" value="${esc(st.dep)}">
        <button data-rj-draft class="primary">時刻を引く</button></div>
      ${st.plan ? planTable(st.plan, st.number, st.linkTurn, "rj-") : ""}</div>`;
  }

  // ◆の窓の操作（特発臨のものなら true）。ctx: { win, redraw, refresh }
  async function popupEvent(ev, p, ctx) {
    const st = p.rinji;
    if (!st) return false;
    const root = ev.currentTarget;
    const draft = async (stopAt) => {
      try {
        st.plan = await p.api("POST", "/rinji/draft", { train: st.train, station: st.station, type: st.type, number: st.number, ...destBody(st.dest), dep: st.dep || null, stopAt: stopAt || null });
        st.err = "";
      } catch (e) { st.plan = null; st.err = e.message; }
      ctx.redraw();
    };
    const suggested = () => suggestFree(st.data, st.train, st.type, isDown(st.data, st.station, st.dest, popupShunts(st), (popupCand(st) || {}).dir));
    const auto = () => {
      if (st.numberTouched || !st.dest) return;
      st.number = suggested();
    };
    const t = ev.target;
    if (ev.type === "change") {
      const k = t.getAttribute && t.getAttribute("data-rj-f");
      if (k === "type") { st.type = t.value; auto(); if (st.plan) { readPlan(root, st.plan, "rj-"); await draft(); } else ctx.redraw(); return true; }
      if (k === "dest") { st.dest = t.value; if (st.dest[0] === "#") st.type = "回送"; st.plan = null; auto(); ctx.redraw(); return true; }
      if (k === "number") { st.number = t.value.trim(); st.numberTouched = st.number !== ""; return true; }
      if (k === "dep") { st.dep = t.value.trim(); return true; }
      if (t.hasAttribute && t.hasAttribute("data-rj-link")) { st.linkTurn = t.checked; return true; }
      if (t.hasAttribute && t.hasAttribute("data-rj-stop") && st.plan) {
        readPlan(root, st.plan, "rj-");
        st.plan.stops[Number(t.closest("tr").getAttribute("data-rj-i"))].stop = t.checked ? "停" : "通";
        st.dep = st.plan.stops[0].dep || st.dep;
        await draft(st.plan.stops.filter((s) => s.stop === "停").map((s) => s.st));
        return true;
      }
      return false;
    }
    const b = t.closest && t.closest("button");
    if (!b) return false;
    if (b.hasAttribute("data-rj-draft")) {
      const n = root.querySelector("[data-rj-f=number]"), d = root.querySelector("[data-rj-f=dep]");
      if (n) { st.number = n.value.trim(); st.numberTouched = st.numberTouched || (st.number !== "" && st.number !== suggested()); }
      if (d) st.dep = d.value.trim();
      if (!st.dest) { st.err = "行先を選んでください"; ctx.redraw(); return true; }
      await draft();
      return true;
    }
    if (b.hasAttribute("data-rj-clear")) { st.plan = null; ctx.redraw(); return true; }
    if (b.hasAttribute("data-rj-create") && st.plan) {
      readPlan(root, st.plan, "rj-");
      const n = root.querySelector("[data-rj-f=number]");
      if (n) st.number = n.value.trim();
      if (!st.number) { st.err = "列番を入れてください"; ctx.redraw(); return true; }
      if (!ctx.win.confirm(`特発臨 ${st.number} を立てますか？\n${confirmText(st.plan, st.number, false)}`)) return true;
      try {
        await p.api("POST", "/rinji", createBody(st.plan, st.number, st.linkTurn));
        st.plan = null; st.err = ""; st.data = null; // 読み直す
      } catch (e) { st.err = e.message; }
      await ctx.refresh();
      return true;
    }
    if (b.hasAttribute("data-rj-cancel")) {
      const no = b.getAttribute("data-rj-cancel");
      if (!ctx.win.confirm(`特発臨 ${no} を取り消しますか？\n打ち切りも外し、元の時刻表に戻します。`)) return true;
      try { await p.api("POST", "/rinji/cancel", { number: no }); st.err = ""; st.data = null; } catch (e) { st.err = e.message; }
      await ctx.refresh();
      return true;
    }
    return false;
  }

  return { panel, suggest, popupHtml, popupEvent, pick: (train) => picker && picker(train) };
})();
