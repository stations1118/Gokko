// 乗務タブレットの運転通告券（D4）。tablet.html の後に読む（tablet.html の token・train・data を使う）。
// ・3秒ごとに /api/tid/notices を読み、その乗務員の列車（運転していればその列車だけ。運転していなければ、タブレットに出している列車・行路のこれからの列車・折返しで続けて走る列車）あての
//   運転通告券を出す。新しい券が来たら、券を画面の前に出し、音を鳴らす
// ・［受領］で司令に届く（だれが・いつ）。受領していない券があれば、上の帯の「通告券」の札が点滅する
// ・［一覧］で、その日の券を新しい順に。取り消された券は赤い「取消」の印と取り消し線
// 書式は D2 でユーザーと決めた見本どおり（黒い地に緑と水色の枠・変えた値は黄・所定は小さく灰色・下の表は 宛先・発行者・発令 の3行）
(() => {
  const esc = Gokko.esc;
  let tickets = [], canReceive = false, busy = false;
  let view = null; // null（閉じている）・"list"・券の番号
  const ALERTED = "gokkoTicketAlerted";
  const alerted = new Set((() => { try { return JSON.parse(sessionStorage.getItem(ALERTED) || "[]"); } catch (e) { return []; } })());
  const saveAlerted = () => { try { sessionStorage.setItem(ALERTED, JSON.stringify([...alerted].slice(-200))); } catch (e) {} };

  const tok = () => (typeof token !== "undefined" ? token : "") || "";
  const shown = () => (typeof data !== "undefined" && data && data.train) || (typeof train !== "undefined" ? train : "") || "";
  // 受領していない券（取り消された券は受領しなくてよい）
  const pending = (t) => !t.receipt && !t.cancelled;
  // 新着の印: ログインしている人は、受領していない券（ログインしていない人は受領できないので、印を出さない）
  const isNew = (t) => canReceive && pending(t);

  // ---- 音（Web Audio。ブラウザは、画面を一度さわるまで鳴らせないことがある。クライアントの窓では鳴る） ----
  let audio = null;
  const unlock = () => { try { audio = audio || new (window.AudioContext || window.webkitAudioContext)(); if (audio.state === "suspended") audio.resume(); } catch (e) {} };
  document.addEventListener("pointerdown", unlock);
  document.addEventListener("keydown", unlock);
  function chime() {
    unlock();
    if (!audio) return;
    const t0 = audio.currentTime + 0.05;
    // 「ピン・ポン」を2回
    [[0, 988], [0.28, 784], [0.9, 988], [1.18, 784]].forEach(([dt, f]) => {
      const o = audio.createOscillator(), g = audio.createGain();
      o.type = "sine"; o.frequency.value = f;
      g.gain.setValueAtTime(0, t0 + dt);
      g.gain.linearRampToValueAtTime(0.35, t0 + dt + 0.02);
      g.gain.exponentialRampToValueAtTime(0.001, t0 + dt + 0.55);
      o.connect(g).connect(audio.destination);
      o.start(t0 + dt); o.stop(t0 + dt + 0.6);
    });
    try { navigator.vibrate && navigator.vibrate([200, 100, 200]); } catch (e) {}
  }

  // ---- 文面: 変えた値を黄（chg）、所定を小さく灰色（old） ----
  function body(b) {
    let m;
    if ((m = /^(第.+?号を)(取消)$/.exec(b))) return esc(m[1]) + `<span class="chg">${esc(m[2])}</span>`;
    if ((m = /^(.+?)(に変更)$/.exec(b))) return `<span class="chg">${esc(m[1])}</span>${esc(m[2])}`;
    if ((m = /^(.+?)(（.+）)$/.exec(b))) return `<span class="chg">${esc(m[1])}</span>${esc(m[2])}`;
    return `<span class="chg">${esc(b)}</span>`;
  }
  const line = (l) => `<li>${l.head ? esc(l.head) + " " : ""}${body(l.body || l.text)}${l.note ? ` <span class="old">${esc(l.note)}</span>` : ""}</li>`;

  function card(t, i) {
    const tag = t.cancelled ? `<span class="tk-tag cancel">取消</span>` : isNew(t) ? `<span class="tk-tag new">新着</span>` : `<span class="tk-tag">受信</span>`;
    const ack = t.receipt ? `<button class="tk-ack done" disabled>受領済 ${esc(t.receipt.gameTime)}</button>`
      : t.cancelled ? `<button class="tk-ack done" disabled>取消（第 ${esc(t.cancelledBy)} 号）</button>`
      : canReceive ? `<button class="tk-ack" data-tk-ack="${esc(t.number)}" ${busy ? "disabled" : ""}>受領</button>`
      : `<button class="tk-ack done" disabled title="ログインすると受領できます">受領（ログインが要ります）</button>`;
    return `<div class="tk${t.cancelled ? " is-cancelled" : ""}">
      <div class="tk-top">${tag}<span class="tk-title">運転通告券</span><span class="tk-tag">${i + 1}/${tickets.length}</span></div>
      <div class="tk-meta"><span class="tk-no">${esc(t.title)}</span><span>受信時間 ${esc(t.received)}</span></div>
      <div class="tk-msg"><ul>${t.lines.map(line).join("")}</ul></div>
      <table><tr><th>宛先</th><td>${esc(t.to)}</td></tr><tr><th>発行者</th><td>${esc(t.issuer)}</td></tr><tr><th>発令</th><td>${esc(t.issued)}</td></tr></table>
      <div class="tk-btns"><button class="tk-list" data-tk-view="list">一覧</button>${ack}</div>
    </div>`;
  }

  // 一覧の1枚（新しい順。押すと開く）
  const row = (t, i) => `<button class="tk-row${t.cancelled ? " is-cancelled" : ""}" data-tk-view="${esc(t.number)}">
      <div class="tk-top">${t.cancelled ? `<span class="tk-tag cancel">取消</span>` : isNew(t) ? `<span class="tk-tag new">新着</span>` : t.receipt ? `<span class="tk-tag">受領済 ${esc(t.receipt.gameTime)}</span>` : `<span class="tk-tag">受信</span>`}
        <span class="tk-no">${esc(t.title)}</span><span class="tk-sub">${esc(t.train)}列車・受信 ${esc(t.received)}</span><span class="tk-tag">${i + 1}/${tickets.length}</span></div>
      <div class="tk-msg small"><ul>${t.lines.map(line).join("")}</ul></div></button>`;

  const box = document.createElement("div");
  box.id = "tk-overlay";
  document.body.appendChild(box);
  let lastHtml = "";
  function draw() {
    let html = "";
    if (view === "list") {
      html = `<div class="tk-panel"><div class="tk-head"><b>運転通告券 一覧</b><span class="tk-sub">${tickets.length}枚（新しい順）</span><button class="tk-x" data-tk-view="">閉じる</button></div>
        ${tickets.length ? tickets.map(row).join("") : `<div class="tk-empty">運転通告券はありません</div>`}</div>`;
    } else if (view) {
      const i = tickets.findIndex((t) => t.number === view);
      if (i < 0) view = null;
      else html = `<div class="tk-panel"><div class="tk-head"><span class="tk-sub">${pendingCount() > 1 ? `受領していない券があと ${pendingCount() - (pending(tickets[i]) ? 1 : 0)} 枚` : ""}</span><button class="tk-x" data-tk-view="">閉じる</button></div>${card(tickets[i], i)}</div>`;
    }
    box.classList.toggle("show", !!html);
    if (html !== lastHtml) { box.innerHTML = html; lastHtml = html; }
    // 上の帯の札・タブの名前
    const b = document.getElementById("tk-badge");
    const nb = badge();
    if (b && b.outerHTML !== nb) b.outerHTML = nb; // 変わったときだけ（押している途中で差し替えない）
  }
  const pendingCount = () => tickets.filter(isNew).length;

  // 上の帯の札（tablet-layout.xml の <Notices />）。券がなければ出さない
  function badge() {
    if (!tickets.length) return `<span id="tk-badge" hidden></span>`;
    const p = pendingCount();
    return `<button id="tk-badge" class="${p > 0 ? "on" : ""}" data-tk-view="${p > 0 ? esc(tickets.filter(isNew).pop().number) : "list"}">通告券${p > 0 ? ` <b>${p}</b>` : ` ${tickets.length}`}</button>`;
  }

  async function load() {
    if (busy) return;
    const q = new URLSearchParams();
    if (shown()) q.set("train", shown());
    if (!tok() && !shown()) { tickets = []; draw(); return; }
    let j;
    try {
      const res = await fetch("/api/tid/notices?" + q, { cache: "no-store", headers: tok() ? { "X-Crew-Token": tok() } : {} });
      if (!res.ok) return;
      j = await res.json();
    } catch (e) { return; }
    tickets = j.tickets || [];
    canReceive = !!j.canReceive;
    // 新しく来た券（このタブでまだ知らせていない、受領していない券）: 前に出して鳴らす
    const fresh = tickets.filter((t) => !t.cancelled && !t.receipt && !alerted.has(t.number));
    if (fresh.length) {
      fresh.forEach((t) => alerted.add(t.number));
      saveAlerted();
      if (!view || view === "list") view = fresh[fresh.length - 1].number; // いちばん古い新着から
      chime();
    }
    draw();
  }

  async function receive(number) {
    busy = true; draw();
    try {
      await Gokko.post(`/api/tid/notices/${encodeURIComponent(number)}/receive`, { train: shown() }, { "X-Crew-Token": tok() });
    } catch (e) { alert(e.message); }
    busy = false;
    await load();
    // 受領したら、次の受領していない券を出す（なければ閉じる）
    const next = tickets.filter(pending).pop();
    view = next ? next.number : null;
    draw();
  }

  document.addEventListener("click", (ev) => {
    const a = ev.target.closest("[data-tk-ack]");
    if (a) { ev.preventDefault(); receive(a.dataset.tkAck); return; }
    const v = ev.target.closest("[data-tk-view]");
    if (v) {
      ev.preventDefault();
      view = v.dataset.tkView || null;
      draw();
    }
  });
  // 外側（暗い所）を押したら閉じる
  box.addEventListener("click", (ev) => { if (ev.target === box) { view = null; draw(); } });

  // 受領した（取り消されていない）券で変えた番線。スタフの番線を書き換えるのは、これと同じ番線のときだけ（紙のスタフに書き込むのと同じ）
  function receivedTrack(trainNo, stationId, track) {
    return tickets.some((t) => t.train === trainNo && t.receipt && !t.cancelled
      && (t.tracks || []).some((x) => x.station === stationId && x.track === track));
  }

  // 受領した（取り消されていない）券の臨時停車・臨時通過・打ち切り（kind は「停車」・「運転停車」・「通過」・「打ち切り」）
  function receivedStop(trainNo, stationId, kind) {
    return tickets.some((t) => t.train === trainNo && t.receipt && !t.cancelled
      && (t.stops || []).some((x) => x.station === stationId && x.kind === kind));
  }

  window.GokkoTickets = { badge, load, receivedTrack, receivedStop };
  load();
  setInterval(load, 3000);
})();
