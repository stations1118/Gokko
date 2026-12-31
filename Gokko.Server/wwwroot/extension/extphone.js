// 内線電話（ブラウザの電話機）。信号制御盤（relaypanel.html）の卓上電話機、電話機のページ（phone.html）、スマホ（radio.html）の携帯電話で共通。
// ・接続は /extension（SignalR）。station: その駅の信号扱所の電話機、phone: 番号帳から選んだ番号の電話機（どちらもログインした人なら誰でも）、handset: PC で参加している本人の受話器
// ・音声は列車無線と同じ形式（Opus 16kHz・モノラル・40ms・24kbps）。libopus-wasm で圧縮・展開する
// ・呼出音・呼出中の音（リングバック）・保留音・キャッチホンの音・ボタンの音（DTMF）は、ここで作る（音のファイルは使わない）
// ・受けた声と、回線の向こうから聞こえる音（呼出中の音・保留音など）は、電話の帯域に絞って鳴らす（voicefx.js）。電話機のベルはそのまま
// ・このファイルは接続・音・状態・操作。電話機の描画は phoneface.js（ここから読み込む）
// 使い方: const phone = GokkoExtPhone.create({ el, skin: "desk" | "keitai", kind: "station" | "phone" | "handset", station（駅ID。phone なら 番号・場所・電話機 を改行で区切ったもの）, token: () => "…",
//          host: 列車無線の音を共有するとき { ctx, out, opus, tap(fn) }（省くと自分でマイクを開く）, onNeedLogin })
//        await phone.start()（ボタンを押したときに呼ぶ。音とマイクを開く）、phone.stop()
(() => {
  const OPUS_URL = "https://cdn.jsdelivr.net/npm/libopus-wasm@0.4.1/dist/index.js";
  const SIGNALR_URL = "https://cdnjs.cloudflare.com/ajax/libs/microsoft-signalr/8.0.7/signalr.min.js";
  const RATE = 16000, FRAME = 640, BITRATE = 24000, MAX_PACKET = 400;
  const GATE = 0.02, GATE_HOLD = 400;
  const DIAL_WAIT = 2500; // 卓上: 番号を押し終えてからかかるまで（ms）
  const RING_LEVELS = [0.35, 0.65, 1, 1.5]; // 着信音量 1〜4
  const HISTORY_MAX = 30;
  const BASE = document.currentScript.src;
  const toBase64 = (b) => { let s = ""; for (let i = 0; i < b.length; i++) s += String.fromCharCode(b[i]); return btoa(s); };
  const fromBase64 = (t) => { const s = atob(t); const b = new Uint8Array(s.length); for (let i = 0; i < s.length; i++) b[i] = s.charCodeAt(i); return b; };

  function loadScript(src) {
    return new Promise((ok, ng) => { const s = document.createElement("script"); s.src = src; s.onload = ok; s.onerror = () => ng(new Error("読み込めません: " + src)); document.head.appendChild(s); });
  }

  let faceReady = null;
  function loadFace() {
    if (!faceReady) faceReady = (window.GokkoPhoneFace ? Promise.resolve() : loadScript(new URL("phoneface.js", BASE).href)).catch((e) => { faceReady = null; throw e; });
    return faceReady;
  }

  // ---- マイクと音（自分で開くとき。列車無線の画面と同じ作り） ----
  const CAPTURE = `
    class Capture extends AudioWorkletProcessor {
      constructor() {
        super();
        this.ratio = sampleRate / ${RATE};
        const w = 2 * Math.PI * Math.min(7000, sampleRate * 0.45) / sampleRate, q = Math.SQRT1_2;
        const a = Math.sin(w) / (2 * q), c = Math.cos(w), a0 = 1 + a;
        this.b0 = (1 - c) / 2 / a0; this.b1 = (1 - c) / a0; this.b2 = this.b0; this.a1 = -2 * c / a0; this.a2 = (1 - a) / a0;
        this.x1 = this.x2 = this.y1 = this.y2 = 0; this.pos = 0; this.prev = 0;
        this.out = new Float32Array(${FRAME}); this.n = 0;
      }
      process(inputs) {
        const ch = inputs[0] && inputs[0][0];
        if (!ch) return true;
        for (let i = 0; i < ch.length; i++) {
          const x = ch[i];
          const y = this.b0 * x + this.b1 * this.x1 + this.b2 * this.x2 - this.a1 * this.y1 - this.a2 * this.y2;
          this.x2 = this.x1; this.x1 = x; this.y2 = this.y1; this.y1 = y;
          while (this.pos <= 1) {
            this.out[this.n++] = this.prev + (y - this.prev) * this.pos;
            this.pos += this.ratio;
            if (this.n === ${FRAME}) { this.port.postMessage(this.out, [this.out.buffer]); this.out = new Float32Array(${FRAME}); this.n = 0; }
          }
          this.pos -= 1; this.prev = y;
        }
        return true;
      }
    }
    registerProcessor("gokko-ext-capture", Capture);`;

  async function openOwnAudio() {
    const ctx = new (window.AudioContext || window.webkitAudioContext)();
    await ctx.resume();
    const out = ctx.createGain(); out.connect(ctx.destination);
    const stream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true, channelCount: 1 } });
    const opus = await import(OPUS_URL);
    const url = URL.createObjectURL(new Blob([CAPTURE], { type: "application/javascript" }));
    await ctx.audioWorklet.addModule(url);
    URL.revokeObjectURL(url);
    const node = new AudioWorkletNode(ctx, "gokko-ext-capture", { numberOfInputs: 1, numberOfOutputs: 1, outputChannelCount: [1] });
    const taps = new Set();
    node.port.onmessage = (e) => { for (const f of taps) f(e.data); };
    const sink = ctx.createGain(); sink.gain.value = 0;
    ctx.createMediaStreamSource(stream).connect(node); node.connect(sink); sink.connect(ctx.destination);
    return {
      ctx, out, opus,
      tap(fn) { taps.add(fn); return () => taps.delete(fn); },
      close() {
        try { stream.getTracks().forEach((t) => t.stop()); } catch (e) {}
        try { node.disconnect(); } catch (e) {}
        try { ctx.close(); } catch (e) {}
      }
    };
  }

  const DTMF = { "1": [697, 1209], "2": [697, 1336], "3": [697, 1477], "4": [770, 1209], "5": [770, 1336], "6": [770, 1477], "7": [852, 1209], "8": [852, 1336],
    "9": [852, 1477], "*": [941, 1209], "0": [941, 1336], "#": [941, 1477] };

  function readJson(key) { try { return JSON.parse(localStorage.getItem(key) || "null"); } catch (e) { return null; } }
  function writeText(key, value) { try { localStorage.setItem(key, value); } catch (e) {} }

  function readSettings() {
    const s = readJson("gokkoExtSet") || {};
    const pick = (v, list, fallback) => (list.includes(v) ? v : fallback);
    return { tone: pick(s.tone, [0, 1, 2], 0), lamp: s.lamp !== false, bright: pick(s.bright, [-2, -1, 0, 1, 2], 0), ringVol: pick(s.ringVol, [1, 2, 3, 4], 3) };
  }

  // 電話帳の場所と電話機の名前は、表示名（「場所 電話機」。司令・信号扱所は場所だけ）から分ける
  const placeOf = (d) => { if (d.place) return d.place; const i = d.label.indexOf(" "); return i < 0 ? d.label : d.label.slice(0, i); };
  const phoneOf = (d) => { const i = d.label.indexOf(" "); return i >= 0 ? d.label.slice(i + 1) : d.kind === "dispatcher" ? "司令" : "信号扱所"; };
  const whenText = (at) => {
    const d = new Date(at), today = d.toDateString() === new Date().toDateString();
    return today ? d.toLocaleTimeString("ja-JP", { hour: "2-digit", minute: "2-digit" }) : `${d.getMonth() + 1}/${d.getDate()}`;
  };

  function create(opts) {
    const el = opts.el, skin = opts.skin || "desk", desk = skin !== "keitai";
    let audio = null, ownAudio = false, encoder = null, untap = null, line = null, lineOut = null; // line: 電話の帯域にする（受けた声・回線の音）
    let conn = null, closed = true, state = null, face = null;
    let buffer = "", message = "", messageUntil = 0;
    let muted = false, gateUntil = 0;
    // 卓上: 受話器（"hand"）かスピーカー（"spk"）を上げている。null は置いている
    let lift = null, dialTimer = null;
    let transferArmed = false; // 転送先の番号を待っている
    let screen = null; // 電話帳・履歴・設定。{ type, index, place, filter, back }
    // 携帯: 開いているか、最後に操作した時刻、通話終了の表示
    let open = false, lastTouch = 0, ended = null;
    let lastActive = null, lastSeconds = 0, keepLift = null, pickupId = null, rungIntercom = null;
    const seen = new Map(); // 履歴を付けるための、前の状態の通話
    let volume = 1, lastNumber = "", settings = readSettings();
    let historyList = [], historyKey = "";
    try { volume = Number(localStorage.getItem("gokkoExtVolume") || "1"); lastNumber = localStorage.getItem("gokkoExtRedial") || ""; } catch (e) {}
    if (!(volume >= 0 && volume <= 2)) volume = 1;
    if (!/^[0-9*#]{1,12}$/.test(lastNumber)) lastNumber = "";
    const voices = new Map();
    const tones = { ring: { next: 0, nodes: [] }, back: { next: 0, nodes: [] }, hold: { next: 0, nodes: [] }, wait: { next: 0, nodes: [] }, dial: { next: 0, nodes: [] } };
    let timer = null;

    // ---- 状態の読み方（古いサーバーにない項目は空にする） ----
    const calls = () => (state && state.calls) || [];
    const active = () => calls().find((c) => c.status === "talking" || c.status === "outgoing") || null;
    const incoming = () => calls().find((c) => c.status === "incoming") || null;
    const held = () => calls().filter((c) => c.status === "held");
    const nearby = () => (state && state.nearby) || [];
    const intercomState = () => (state && state.intercom) || null;
    const directory = () => (state && state.directory) || [];
    const crew = () => (state && state.crew) || [];
    const usable = () => !!state && state.kind && state.kind !== "replaced" && state.canUse;
    const dialing = () => desk && !!lift && !active() && !incoming();

    function say(text, ms = 3500) { message = text || ""; messageUntil = performance.now() + ms; render(); }

    async function invoke(name, ...args) {
      if (!conn || conn.state !== signalR.HubConnectionState.Connected) { say("つながっていません"); return null; }
      try {
        const r = await conn.invoke(name, ...args);
        if (r && !r.ok) say(r.message);
        return r;
      } catch (e) { say("送れませんでした: " + e.message); return null; }
    }

    // ---- 発着信の履歴（番号ごと。新しい順に30件） ----
    function loadHistory() {
      const key = state && state.number ? "gokkoExtHistory:" + state.number : "";
      if (!key || key === historyKey) return;
      historyKey = key;
      const list = readJson(key);
      historyList = Array.isArray(list)
        ? list.filter((h) => h && ["in", "out", "missed"].includes(h.dir) && typeof h.number === "string" && typeof h.label === "string" && typeof h.at === "number").slice(0, HISTORY_MAX)
        : [];
    }
    function addHistory(dir, c) {
      historyList.unshift({ dir, number: c.number, label: c.label, at: Date.now() });
      historyList.length = Math.min(historyList.length, HISTORY_MAX);
      if (historyKey) writeText(historyKey, JSON.stringify(historyList));
    }
    // 通話の変わり方から履歴を付ける。内線と一斉呼出は入れない
    function trackHistory() {
      const now = new Set();
      for (const c of calls()) {
        if (c.isPage || c.isIntercom || !c.peerNumber) continue;
        now.add(c.id);
        const before = seen.get(c.id), entry = { number: c.peerNumber, label: c.peer || "", status: c.status };
        if (!before && c.status === "outgoing") addHistory("out", entry);
        else if (!before && c.status === "talking" && c.id === pickupId) addHistory("in", entry);
        else if (before && before.status === "incoming" && c.status !== "incoming") addHistory("in", entry);
        seen.set(c.id, entry);
      }
      for (const [id, c] of seen) {
        if (now.has(id)) continue;
        if (c.status === "incoming") addHistory("missed", c);
        seen.delete(id);
      }
    }

    // ---- 操作 ----
    function clearDial() { clearTimeout(dialTimer); dialTimer = null; }
    function cancelInput() { buffer = ""; transferArmed = false; clearDial(); render(); }
    function backspace() {
      buffer = buffer.slice(0, -1);
      clearDial();
      if (buffer && desk && (dialing() || transferArmed)) dialTimer = setTimeout(fire, DIAL_WAIT);
      render();
    }
    // 卓上: 受話器かスピーカーを上げて番号を押すと、押し終えて少し待つか # でかかる（転送先も同じ）
    function fire() {
      clearDial();
      if (!buffer) return;
      if (transferArmed) sendTransfer(); else if (dialing()) dial();
    }
    function press(d) {
      tone(DTMF[d], 0.09, 0.08);
      if (screen) screen = null;
      const waiting = desk && (dialing() || transferArmed);
      if (waiting && d === "#" && buffer) { fire(); return; }
      if (buffer.length < 12) buffer += d;
      if (waiting) { clearDial(); dialTimer = setTimeout(fire, DIAL_WAIT); }
      render();
    }
    async function dial() {
      const n = buffer;
      if (!n) return;
      buffer = ""; clearDial();
      const r = await invoke("ExtDial", n);
      if (r && r.ok) {
        lastNumber = n;
        writeText("gokkoExtRedial", n);
        say(r.message, 2000);
      }
    }
    function dialNumber(n) {
      screen = null;
      buffer = n;
      if (transferArmed) return sendTransfer();
      if (desk) lift = lift || "hand";
      return dial();
    }
    async function answer() {
      const inc = incoming();
      if (!inc) return;
      cancelInput();
      screen = null;
      if (desk) lift = lift || "hand";
      await invoke("ExtAnswer", inc.id);
    }
    async function resumeHeld() {
      if (!held().length) return;
      if (desk) lift = lift || "hand";
      await invoke("ExtHold", held()[0].id, false);
    }
    async function hangup() {
      const act = active();
      if (act) await invoke("ExtHangup", act.id);
      else if (held().length) await invoke("ExtHangup", held()[0].id);
    }
    async function hold() {
      const act = active();
      if (act && act.status === "talking" && !act.isIntercom) { await invoke("ExtHold", act.id, true); return; }
      if (held().length) { await resumeHeld(); return; }
      say(act && act.isIntercom ? "内線は保留にできません" : "保留にできる通話がありません");
    }
    // 同じ場所のほかの番号への着信を取る。取るのは［転送］だけ
    async function pickup() {
      const n = nearby()[0];
      if (!n) return;
      const before = lift;
      cancelInput();
      screen = null;
      if (desk) lift = lift || "hand";
      pickupId = n.callId;
      const r = await invoke("ExtPickup", n.callId);
      if (!(r && r.ok)) { lift = before; render(); }
    }
    async function transfer() {
      if (transferArmed) { screen = null; if (buffer) await sendTransfer(); else cancelInput(); return; }
      const act = active();
      if (!act && !incoming() && nearby().length) { await pickup(); return; }
      if (!act || act.status !== "talking") return;
      if (act.isIntercom) { say("内線は転送できません"); return; }
      if (act.isPage) { say("一斉呼出は転送できません"); return; }
      screen = null;
      if (buffer) await sendTransfer();
      else { transferArmed = true; render(); }
    }
    async function sendTransfer() {
      const act = active(), n = buffer;
      if (!n) return;
      buffer = ""; transferArmed = false; clearDial();
      if (!act || act.status !== "talking") { render(); return; }
      const r = await invoke("ExtTransfer", act.id, n);
      if (r && r.ok) say(r.message);
    }
    // 内線: 参加中なら抜ける。それ以外は呼び出すか参加する
    async function intercom() {
      const act = active();
      if (act && act.isIntercom) { await invoke("ExtHangup", act.id); return; }
      if (!state || state.canIntercom === undefined) { say("この電話機では内線の呼び出しを使えません"); return; }
      const before = lift;
      cancelInput();
      screen = null;
      if (desk) lift = lift || "spk";
      const r = await invoke("ExtIntercom");
      if (!(r && r.ok)) { lift = before; render(); }
    }
    async function page() {
      const act = active();
      if (act && act.isPage) { await invoke("ExtHangup", act.id); return; }
      const r = await invoke("ExtPage");
      if (r && r.ok) say(r.message);
    }
    function redial() {
      if (!lastNumber) { say("再呼できる番号がありません"); return; }
      if (active() && !transferArmed) { say("通話中は再呼できません"); return; }
      dialNumber(lastNumber);
    }
    // 卓上の受話器・スピーカー。上げる: 着信に出る・押してあった番号にかける・保留に戻る・何もなければ発信音。
    // 同じほうをもう一度押すと置く（切る）。違うほうを押すと切り替える
    function hook(kind) {
      const act = active();
      transferArmed = false;
      screen = null;
      if (incoming() && !act) { lift = kind; answer(); return; }
      if (lift === kind) {
        lift = null;
        buffer = ""; clearDial();
        if (act) hangup();
      } else {
        const switching = !!lift || !!act;
        lift = kind;
        if (!switching) { if (buffer) dial(); else if (held().length) resumeHeld(); }
      }
      render();
    }
    // フック: 受話器を戻さずに切り、発信音に戻る。番号を押している途中なら消す
    function flash() {
      if (!lift) return;
      const act = active();
      if (buffer || transferArmed) { cancelInput(); return; }
      if (act) { keepLift = act.id; hangup(); }
    }
    function toggleMute() { muted = !muted; render(); }
    function saveSettings() { writeText("gokkoExtSet", JSON.stringify(settings)); }
    function setVolume(v) {
      volume = Math.round(Math.min(2, Math.max(0, v)) * 100) / 100;
      if (lineOut) lineOut.gain.value = volume;
      writeText("gokkoExtVolume", String(volume));
      say(`受話音量 ${Math.round(volume * 100)}%`, 1500);
    }
    function setRingVolume(v) {
      settings.ringVol = Math.min(4, Math.max(1, v));
      saveSettings();
      say(`着信音量 ${settings.ringVol}`, 1500);
    }

    // ---- 電話帳・履歴・設定の一覧 ----
    const openBook = () => { screen = { type: "places", index: 0 }; render(); };
    const openCrew = () => { screen = { type: "crew", index: 0 }; render(); };
    const openHistory = (filter) => { screen = { type: "history", index: 0, filter }; render(); };
    const openMenu = () => { screen = { type: "menu", index: 0 }; render(); };
    const enter = (next) => { screen = { ...next, index: 0, back: screen }; render(); };
    function back() { screen = (screen && screen.back) || null; render(); }

    function menuItems() {
      const ringItems = [
        { text: "着信音色", sub: String(settings.tone + 1), change: () => { settings.tone = (settings.tone + 1) % 3; saveSettings(); ringOnce(); } },
        { text: "着信音量", sub: String(settings.ringVol), change: () => { settings.ringVol = settings.ringVol % 4 + 1; saveSettings(); ringOnce(); } }
      ];
      if (desk) return [ringItems[0],
        { text: "着信ランプ", sub: settings.lamp ? "入" : "切", change: () => { settings.lamp = !settings.lamp; saveSettings(); } },
        { text: "画面の明るさ", sub: String(settings.bright + 3), change: () => { settings.bright = settings.bright >= 2 ? -2 : settings.bright + 1; saveSettings(); } },
        ringItems[1]];
      return [
        { text: "電話帳", go: { type: "places" } },
        { text: "発着信履歴", go: { type: "history" } },
        ...(state && state.canIntercom ? [{ text: "内線", run: intercom }] : []),
        ...ringItems,
        { text: "マイク", sub: muted ? "切" : "入", change: () => { muted = !muted; } }
      ];
    }

    // いま開いている一覧（title と items）
    function listView() {
      if (!screen) return null;
      let title = "電話帳", items = [], empty = "電話帳は空です";
      const person = (d, text) => ({ text, sub: d.number, number: d.number, off: !d.present });
      if (screen.type === "places") {
        items = [{ text: "乗務員", go: { type: "crew" } }, ...[...new Set(directory().map(placeOf))].map((place) => ({ text: place, go: { type: "phones", place } }))];
      } else if (screen.type === "phones") {
        title = screen.place;
        items = directory().filter((d) => placeOf(d) === screen.place).map((d) => person(d, phoneOf(d)));
      } else if (screen.type === "crew") {
        title = "乗務員"; empty = "参加している乗務員はいません";
        items = crew().map((d) => person(d, d.label));
      } else if (screen.type === "history") {
        title = screen.filter === "in" ? "着信履歴" : screen.filter === "out" ? "発信履歴" : "発着信履歴"; empty = "履歴はありません";
        items = historyList.filter((h) => !screen.filter || (screen.filter === "out") === (h.dir === "out"))
          .map((h) => ({ mark: h.dir === "out" ? "→" : h.dir === "in" ? "←" : "不在", text: h.label || h.number, sub: whenText(h.at), number: h.number }));
      } else {
        title = desk ? "設定" : "メニュー";
        items = menuItems();
      }
      screen.index = Math.max(0, Math.min(screen.index, items.length - 1));
      return { title, items, index: screen.index, empty };
    }
    function move(step) {
      const v = listView();
      if (!v || !v.items.length) return;
      screen.index = (v.index + step + v.items.length) % v.items.length;
      render();
    }
    function select() {
      const v = listView(), item = v && v.items[v.index];
      if (!item) return;
      if (item.go) enter(item.go);
      else if (item.change) { item.change(); render(); }
      else if (item.run) { screen = null; item.run(); }
      else if (item.number) dialNumber(item.number);
    }
    const selectLabel = () => { const v = listView(), item = v && v.items[v.index]; return !item ? "" : item.go ? "開く" : item.change ? "変更" : transferArmed ? "転送" : "発信"; };

    // ---- ソフトキー（液晶の下の段）。[名前, 動き] ----
    function deskSofts() {
      const act = active(), inc = incoming();
      if (screen) return [["戻る", back], ["▲", () => move(-1)], ["▼", () => move(1)], [selectLabel(), select]];
      if (inc && !act) return [["応答", answer]];
      if (transferArmed) return buffer ? [["転送", fire], ["1字消去", backspace], ["取消", cancelInput]] : [["取消", cancelInput], ["電話帳", openBook], ["乗務員", openCrew]];
      if (act) {
        const talking = act.status === "talking" && !act.isIntercom;
        return [["切断", hangup], talking ? ["保留", hold] : null, talking && !act.isPage ? ["転送", transfer] : null, inc ? ["応答", answer] : ["ミュート", toggleMute]];
      }
      if (buffer) return [["発信", () => { lift = lift || "hand"; dial(); }], ["1字消去", backspace], ["取消", cancelInput]];
      if (intercomState()) return [["参加", intercom]];
      return [["履歴", () => openHistory()], ["乗務員", openCrew]];
    }
    function keitaiSofts() {
      const act = active(), inc = incoming();
      const left = state && state.canIntercom ? ["内線", intercom] : null;
      const right = transferArmed || (act && act.status === "talking" && !act.isIntercom && !act.isPage) || (!act && !inc && nearby().length) ? [transferArmed && !buffer ? "取消" : "転送", transfer] : null;
      const center = screen ? ["決定", select] : inc && !act ? ["応答", answer] : transferArmed ? (buffer ? ["転送", sendTransfer] : null)
        : buffer && !act ? ["発信", dial] : !act && held().length ? ["再開", resumeHeld] : !act ? ["メニュー", openMenu] : act.status === "talking" ? ["ミュート", toggleMute] : null;
      return [left, center, right];
    }
    const softs = () => (closed ? [] : desk ? deskSofts() : keitaiSofts());

    // ---- キー ----
    function deskKey(name) {
      const act = active(), inc = incoming();
      if (/^line\d+$/.test(name)) { shortcutKey(Number(name.slice(4))); return; }
      // 上下: 一覧は移動、着信中は呼び出し音、発信音・通話中は受話音量、待受は液晶の明るさ
      const arrow = (step) => {
        if (screen) move(-step);
        else if (inc) setRingVolume(settings.ringVol + step);
        else if (act || lift) setVolume(volume + 0.25 * step);
        else { settings.bright = Math.min(2, Math.max(-2, settings.bright + step)); saveSettings(); render(); }
      };
      const keys = {
        handset: () => hook("hand"), speaker: () => hook("spk"),
        book: () => (screen && screen.type !== "menu" && screen.type !== "history" ? (screen = null, render()) : openBook()),
        redial, mute: toggleMute, flash, intercom, transfer, hold,
        up: () => arrow(1), down: () => arrow(-1),
        volup: () => setVolume(volume + 0.25), voldown: () => setVolume(volume - 0.25),
        menu: () => (screen ? back() : openMenu()),
        right: () => { if (!screen) { openBook(); return; } const v = listView(), item = v.items[v.index]; if (item && (item.go || item.change)) select(); },
        center: () => { if (screen) select(); else if (inc && !act) answer(); else if (transferArmed) fire(); else if (buffer && !act) { lift = lift || "hand"; dial(); } }
      };
      if (keys[name]) keys[name]();
    }
    function shortcutList() {
      if (state && state.shortcuts) return state.shortcuts.slice(0, 23);
      return directory().slice(0, 23);
    }
    function shortcutKey(i) {
      if (i === 23) { if (state && state.kind === "dispatcher") page(); return; }
      const s = shortcutList()[i];
      if (!s || !directory().some((d) => d.number === s.number && d.present)) return;
      dialNumber(s.number);
    }
    function keitaiKey(name) {
      const act = active(), inc = incoming();
      if (name === "body") { open = true; if (inc) answer(); else render(); return; }
      if (!open) return;
      // 通話中の上下は受話音量、着信中は着信音量（転送先を選ぶ間は、待受と同じ）
      const arrow = (step) => {
        if (screen) move(-step);
        else if (inc && !act) setRingVolume(settings.ringVol + step);
        else if (act && !transferArmed) setVolume(volume + 0.25 * step);
        else if (step > 0) openBook();
        else openHistory();
      };
      const home = !screen && !act && !inc && !buffer;
      const soft = (i) => { const s = keitaiSofts()[i]; if (s) s[1](); };
      const keys = {
        menu: () => (screen && screen.type === "menu" ? back() : openMenu()),
        up: () => arrow(1), down: () => arrow(-1),
        left: () => { if (home) openHistory("in"); }, right: () => { if (home) openHistory("out"); },
        center: () => { if (screen || !act || transferArmed) soft(1); },
        call: () => {
          if (screen) select();
          else if (inc) answer();
          else if (transferArmed) sendTransfer();
          else if (buffer) dial();
          else if (act && act.status === "talking") hold();
          else if (!act) resumeHeld();
        },
        clear: () => { if (screen) back(); else if (buffer) backspace(); },
        end: () => {
          if (transferArmed || buffer) cancelInput();
          else if (screen) { screen = null; render(); }
          else if (act || (!inc && held().length)) hangup();
          else { open = false; ended = null; render(); }
        },
        book: () => (screen && screen.type === "places" ? back() : openBook()),
        history: () => (screen && screen.type === "history" ? back() : openHistory()),
        hold: () => { screen = null; hold(); },
        // Ⅰ・Ⅱ・Ⅲ は、液晶の下の帯の左・中・右
        f1: () => soft(0), f2: () => soft(1), f3: () => soft(2)
      };
      if (keys[name]) keys[name]();
    }
    function key(name) {
      lastTouch = performance.now();
      if (ended) { ended = null; render(); }
      if (DTMF[name]) { if (desk || open) press(name); return; }
      if (name.startsWith("soft")) {
        const s = softs()[Number(name.slice(4))];
        if (s && (desk || open)) s[1]();
        return;
      }
      if (name.startsWith("row")) { // 携帯: 一覧の行を押して選んで決定
        const i = Number(name.slice(3));
        if (screen && open) { screen.index = i; select(); }
        return;
      }
      if (desk) deskKey(name); else keitaiKey(name);
    }

    // ---- 音 ----
    function ctxOk() { return audio && audio.ctx && audio.ctx.state !== "closed"; }
    // viaLine: 回線の向こうから聞こえる音（受話器から出る音）。電話の帯域に絞る
    function tone(freqs, seconds, gain, at, list, viaLine) {
      if (!ctxOk() || !freqs) return;
      const ctx = audio.ctx, t = at ?? ctx.currentTime + 0.01;
      const g = ctx.createGain();
      g.gain.setValueAtTime(0, t); g.gain.linearRampToValueAtTime(gain, t + 0.008);
      g.gain.setValueAtTime(gain, t + seconds - 0.012); g.gain.linearRampToValueAtTime(0, t + seconds);
      g.connect(viaLine && line ? line.input : audio.out);
      for (const f of freqs) {
        const o = ctx.createOscillator(); o.frequency.value = f; o.type = "sine"; o.connect(g); o.start(t); o.stop(t + seconds + 0.02);
        if (list) list.push(o);
      }
    }
    // くり返す音を、先の分まで少しずつ並べる
    function loop(name, on, period, schedule) {
      const t = tones[name];
      if (!on || !ctxOk()) {
        if (t.next) { for (const o of t.nodes) { try { o.stop(); } catch (e) {} } t.nodes = []; t.next = 0; }
        return;
      }
      const now = audio.ctx.currentTime;
      if (t.next < now) t.next = now + 0.05;
      t.nodes = t.nodes.filter((o) => o.__end > now);
      while (t.next < now + 0.5) {
        const list = [];
        schedule(t.next, list);
        for (const o of list) { o.__end = t.next + period; t.nodes.push(o); }
        t.next += period;
      }
    }
    // 着信音色。卓上・携帯で3種ずつ（どれも約1秒）
    const RINGS = {
      desk: [
        (ring) => { for (let i = 0; i < 16; i++) ring([i % 2 ? 1300 : 1600], 0.0625, 0.16, i * 0.0625); },
        (ring) => { for (let i = 0; i < 4; i++) ring([i % 2 ? 800 : 1000], 0.22, 0.14, i * 0.25); },
        (ring) => { for (let i = 0; i < 3; i++) ring([1400, 1750], 0.2, 0.09, i * 0.33); }
      ],
      keitai: [
        (ring) => [1318.5, 1568, 2093, 1568, 1318.5, 1568, 2093, 2637].forEach((f, i) => ring([f], 0.11, 0.15, i * 0.13)),
        (ring) => [784, 987.8, 1174.7, 1568].forEach((f, i) => ring([f], 0.22, 0.15, i * 0.24)),
        (ring) => [0, 0.13, 0.5, 0.63].forEach((at) => ring([2093], 0.09, 0.14, at))
      ]
    };
    function ringBell(at, list) {
      const level = RING_LEVELS[settings.ringVol - 1];
      RINGS[desk ? "desk" : "keitai"][settings.tone]((freqs, seconds, gain, offset) => tone(freqs, seconds, gain * level, at + offset, list));
    }
    function ringOnce() { if (ctxOk()) ringBell(audio.ctx.currentTime + 0.02); }
    function ringBack(at, list) { tone([392, 408], 1.0, 0.07, at, list, true); } // 400Hz を 16Hz でゆらした呼出音（1秒鳴って2秒休む）
    function holdMusic(at, list) {
      // 保留音（短い旋律のくり返し。オリジナル）
      const m = [[523.3, .3], [659.3, .3], [784, .3], [659.3, .3], [698.5, .3], [880, .3], [784, .6], [587.3, .3], [698.5, .3], [880, .3], [784, .3], [659.3, .6]];
      let t = at; for (const [f, d] of m) { tone([f, f * 2], d * 0.9, 0.045, t, list, true); t += d; }
    }
    function waitBeep(at, list) { tone([440], 0.12, 0.08, at, list, true); tone([440], 0.12, 0.08, at + 0.25, list, true); }

    function updateSounds() {
      const act = active(), inc = incoming(), ic = intercomState();
      loop("ring", !!inc && !act && usable(), 3, ringBell);
      loop("wait", !!inc && !!act, 4, waitBeep);
      loop("back", !!act && act.status === "outgoing", 3, ringBack);
      loop("hold", !!act && act.status === "talking" && act.peerHeld, 4.2, holdMusic);
      // 発信音（ツーツーツー）: 卓上で受話器かスピーカーを上げて、まだ番号を押していないとき
      loop("dial", dialing() && !buffer && usable(), 0.5, (at, list) => tone([400], 0.25, 0.04, at, list, true));
      // 内線: 声が流れてくる前に、呼び出し音を1回だけ鳴らす
      if (ic && ic.hear && ic.callId !== rungIntercom && ctxOk()) { rungIntercom = ic.callId; ringOnce(); }
    }

    // ---- 音声 ----
    function onFrame(pcm) {
      let peak = 0;
      for (let i = 0; i < pcm.length; i++) peak = Math.max(peak, Math.abs(pcm[i]));
      const now = performance.now();
      if (peak >= GATE) gateUntil = now + GATE_HOLD;
      const act = active();
      if (!act || act.status !== "talking" || muted || now >= gateUntil || !encoder || !conn || conn.state !== signalR.HubConnectionState.Connected) return;
      let packet;
      try { packet = encoder.encodeFloat(pcm, { maxPacketBytes: MAX_PACKET }); } catch (e) { return; }
      if (!packet || packet.length === 0) return;
      conn.send("ExtSendAudio", { sessionId: act.id, senderId: "", opus: toBase64(packet) }).catch(() => {});
    }

    // 通話の相手の声と、参加していない内線の呼び出しの声だけを鳴らす
    function allowed(packet) {
      const call = calls().find((c) => c.id === packet.sessionId && c.status === "talking");
      if (call) return (call.parties || []).some((p) => p.id === packet.senderId);
      const ic = intercomState();
      return !!ic && ic.hear && ic.callId === packet.sessionId && (ic.speakers || []).includes(packet.senderId);
    }

    function receive(packet) {
      if (!state || !ctxOk() || !packet || !packet.opus || packet.senderId === state.selfId || !allowed(packet)) return;
      const bytes = fromBase64(packet.opus);
      if (bytes.length === 0 || bytes.length > MAX_PACKET) return;
      let v = voices.get(packet.senderId);
      if (!v) {
        v = { decoder: null, waiting: [bytes], next: 0, last: performance.now() };
        voices.set(packet.senderId, v);
        audio.opus.createDecoder({ sampleRate: RATE, channels: 1 }).then((d) => { v.decoder = d; for (const b of v.waiting.splice(0)) play(v, b); }).catch(() => voices.delete(packet.senderId));
        return;
      }
      if (!v.decoder) { if (v.waiting.length < 10) v.waiting.push(bytes); return; }
      play(v, bytes);
    }

    function play(v, bytes) {
      if (!ctxOk() || !line) return;
      let pcm;
      try { pcm = v.decoder.decodeFloat(bytes); } catch (e) { return; }
      if (!pcm || !pcm.length) return;
      const ctx = audio.ctx, buf = ctx.createBuffer(1, pcm.length, RATE);
      buf.getChannelData(0).set(pcm);
      const src = ctx.createBufferSource(); src.buffer = buf; src.connect(line.input);
      const t = ctx.currentTime;
      if (v.next < t + 0.02 || v.next > t + 0.6) v.next = t + 0.12;
      src.start(v.next); v.next += buf.duration; v.last = performance.now();
    }

    // ---- 接続 ----
    let joinedId = ""; // 電話機として参加した接続の ID
    async function connect() {
      joinedId = "";
      if (!window.signalR) await loadScript(SIGNALR_URL);
      const c = conn = new signalR.HubConnectionBuilder().withUrl("/extension")
        .withAutomaticReconnect({ nextRetryDelayInMilliseconds: (c) => closed ? null : Math.min(10000, [0, 1000, 2000, 5000][c.previousRetryCount] ?? 10000) })
        .build();
      // 閉じたあとに届いた分は捨てる（返却を送ってから切るまでの間がある）
      conn.on("ReceiveExtensionState", (s) => { if (c !== conn) return; state = s; onState(); });
      conn.on("ReceiveExtensionAudio", receive);
      conn.onreconnecting(() => say("つなぎ直しています…", 60000));
      conn.onreconnected(() => { say(""); join(); });
      conn.onclose(() => { if (!closed) { state = null; say("切れました。電話機を開き直してください", 600000); } });
      await conn.start();
      await join();
    }

    async function join() {
      const token = opts.token ? opts.token() : "";
      seen.clear();
      if (!token) { state = null; say("ログインしてください", 600000); opts.onNeedLogin && opts.onNeedLogin(); return false; }
      // つなぎ直したときは前の接続ID を付ける（その間に別の画面で開いた携帯電話を取り返さない）
      const resume = opts.kind === "phone" && joinedId ? "\n" + joinedId : "", id = conn.connectionId;
      const r = await conn.invoke("ExtJoin", token, opts.kind, (opts.station || "") + resume);
      if (!r.ok) {
        state = null; say(r.message, 600000);
        if (/ログイン/.test(r.message)) opts.onNeedLogin && opts.onNeedLogin();
        else opts.onRefused && opts.onRefused(r.message);
        return false;
      }
      joinedId = id;
      say("");
      return true;
    }

    function onState() {
      // ほかの端末に替わった: 接続だけでなく、マイク・音・時計も片づける（開き直せるように）。「切れました」の表示は残す
      if (state && state.kind === "replaced") { const s = state; stop(); state = s; open = true; render(); return; }
      loadHistory();
      trackHistory();
      const act = active();
      if (lastActive && !act && !held().some((c) => c.id === lastActive)) { // 切れた
        tone([480, 620], 0.25, 0.08, undefined, null, true);
        if (keepLift !== lastActive) lift = null;
        keepLift = null;
        if (!desk) { ended = { seconds: lastSeconds, at: performance.now() }; screen = null; }
      }
      if (act) {
        if (act.id !== lastActive) { open = true; ended = null; if (desk && !lift) lift = act.isIntercom ? "spk" : "hand"; }
        lastSeconds = act.status === "talking" ? act.seconds : 0;
      }
      lastActive = act ? act.id : null;
      if (transferArmed && (!act || act.status !== "talking")) { transferArmed = false; buffer = ""; clearDial(); }
      updateSounds();
      render();
    }

    // ---- 描画（phoneface.js）に渡す ----
    function model() {
      const now = performance.now();
      return {
        state, closed, calls: calls(), act: active(), inc: incoming(), held: held(), nearby: nearby(), intercom: intercomState(),
        directory: directory(), shortcuts: desk ? shortcutList() : [], buffer, muted, lift, transferArmed, settings,
        message: now < messageUntil ? message : "",
        list: listView(), softs: softs().map((s) => (s ? s[0] : "")),
        // 携帯は、使えないときは開いて、わけを見せる
        open: open || (!!state && !state.kind), ended: ended && now - ended.at < 3000 ? ended : null
      };
    }
    function render() { if (face) face.update(model()); }

    // 携帯: 通話が終わって3秒、または操作がなく60秒たったら閉じる
    function autoClose() {
      if (desk || !open || calls().length || !state || !state.kind || state.kind === "replaced") return;
      const now = performance.now();
      if ((ended && now - ended.at >= 3000 && lastTouch < ended.at) || now - Math.max(lastTouch, ended ? ended.at : 0) > 60000) {
        open = false; ended = null; screen = null; buffer = "";
      }
    }

    function onKey(e) {
      if (closed || /INPUT|TEXTAREA|SELECT/.test((e.target && e.target.tagName) || "")) return;
      if (opts.keyboard === false) return;
      if (DTMF[e.key]) { open = true; key(e.key); e.preventDefault(); }
      else if (e.key === "Backspace" && buffer) { backspace(); e.preventDefault(); }
    }

    // ---- 開く・閉じる ----
    async function start() {
      if (!closed) return;
      closed = false;
      say("つないでいます…", 60000);
      lastTouch = performance.now();
      try {
        if (!window.isSecureContext) throw new Error("https:// で開いてください（マイクは https でないと使えません）");
        if (opts.host) audio = await opts.host();
        else { audio = await openOwnAudio(); ownAudio = true; }
        if (!window.GokkoVoiceFx) await loadScript("/voicefx.js");
        line = GokkoVoiceFx.phone(audio.ctx);
        lineOut = audio.ctx.createGain(); lineOut.gain.value = volume;
        line.output.connect(lineOut); lineOut.connect(audio.out);
        encoder = await audio.opus.createEncoder({ sampleRate: RATE, channels: 1, frameSize: FRAME, application: audio.opus.Application.Voip,
          signal: audio.opus.Signal.Voice, bitrate: BITRATE, vbr: true, complexity: 5 });
        untap = audio.tap(onFrame);
        await loadFace();
        await connect();
      } catch (e) {
        stop();
        say((e && e.name === "NotAllowedError") ? "マイクの使用が許可されませんでした" : "開けませんでした: " + (e && e.message || e), 600000);
        throw e;
      }
      if (closed) return; // つなぐ間に閉じた（断られた・ログインが切れた）
      timer = setInterval(() => {
        updateSounds(); autoClose(); render();
        const now = performance.now();
        for (const [id, v] of voices) if (v.decoder && now - v.last > 30000) { try { v.decoder.free(); } catch (e) {} voices.delete(id); }
      }, 200);
      document.addEventListener("keydown", onKey);
    }

    // 電話機のページは、返却（ExtReturn）を送ってから切る。送れなくても切る
    function disconnect() {
      const c = conn;
      conn = null;
      if (!c) return;
      const end = () => { try { c.stop(); } catch (e) {} };
      try {
        if (opts.kind !== "phone" || c.state !== signalR.HubConnectionState.Connected) { end(); return; }
        setTimeout(end, 3000);
        c.invoke("ExtReturn").catch(() => {}).then(end);
      } catch (e) { end(); }
    }

    function stop() {
      closed = true;
      disconnect();
      state = null;
      for (const k of Object.keys(tones)) loop(k, false);
      if (untap) { untap(); untap = null; }
      try { encoder && encoder.free(); } catch (e) {}
      encoder = null;
      for (const v of voices.values()) { try { v.decoder && v.decoder.free(); } catch (e) {} }
      voices.clear();
      if (line) { line.close(); line = null; }
      if (lineOut) { try { lineOut.disconnect(); } catch (e) {} lineOut = null; }
      if (ownAudio && audio) audio.close();
      audio = null; ownAudio = false;
      clearInterval(timer); timer = null;
      clearDial();
      buffer = ""; lift = null; transferArmed = false; screen = null; open = false; ended = null; lastActive = null; keepLift = null; rungIntercom = null;
      seen.clear();
      document.removeEventListener("keydown", onKey);
      render();
    }

    // ログインし直したとき（盤の右上のログイン）に参加し直す
    async function rejoin() { if (!closed && conn && conn.state === signalR.HubConnectionState.Connected) await join(); }

    loadFace().then(() => { face = GokkoPhoneFace.create(el, skin, BASE, key); render(); }).catch((e) => { el.textContent = e.message; });
    return {
      start, stop, rejoin,
      get running() { return !closed; },
      get ringing() { return !!incoming(); },
      get inCall() { return !!active() || held().length > 0; },
      get notice() { return nearby().length > 0 || !!intercomState(); },
      resume: () => audio && audio.ctx.resume()
    };
  }

  window.GokkoExtPhone = { create };
})();
