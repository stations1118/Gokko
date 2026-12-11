// 放送装置（車内放送・車外放送・連絡。駅係員は「放送」1つ）の欄。乗務タブレット（tablet.html）の放送装置と同じしくみを、ほかのページから使う形にしたもの。
// ・PC のクライアントで運転士・車掌として乗っているときだけ出す（/api/tid/onboard を 1 秒ごとに読む）
// ・押すたびに入・切（POST /api/tid/onboard）。車内・車外・連絡はどれか1つ（サーバーが切り替える）
// ・「スマホのマイク」を入にすると、このブラウザのマイクの声を /onboard-phone へ送る（入の間は PC のマイクの放送装置の声は捨てる）。
//   声を出すと、そのとき選んでいる車内・車外・連絡に自動で送る（小さい音は送らない）。16kHz・40ms ごとの Opus。マイクは https でないと使えない
// 使い方: GokkoOnboard.mount(箱, () => 合い札, { onShow(見えるか) })。箱の中に欄を作る
window.GokkoOnboard = (() => {
  const OPUS_URL = "https://cdn.jsdelivr.net/npm/libopus-wasm@0.4.1/dist/index.js";
  const SIGNALR_URL = "https://cdnjs.cloudflare.com/ajax/libs/microsoft-signalr/8.0.7/signalr.min.js";
  const RATE = 16000, FRAME = 640, MAX_PACKET = 400, GATE = 0.02, GATE_HOLD = 400;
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
    registerProcessor("gokko-onboard-capture", Capture);`;

  function loadScript(url) {
    return new Promise((ok, ng) => { const s = document.createElement("script"); s.src = url; s.onload = ok; s.onerror = () => ng(new Error("読み込めませんでした")); document.head.appendChild(s); });
  }
  function base64(bytes) { let s = ""; for (let i = 0; i < bytes.length; i++) s += String.fromCharCode(bytes[i]); return btoa(s); }

  function mount(root, getToken, opts = {}) {
    root.innerHTML = `
      <div class="ob-head"><b>放送</b><span class="ob-train"></span><span class="ob-other"></span></div>
      <div class="ob-buttons"><button data-ob="Inside">車内</button><button data-ob="Outside">車外</button><button data-ob="Intercom">連絡</button><button data-ob="Station" style="display:none">放送</button></div>
      <div class="ob-mic"><button class="ob-micbtn">スマホのマイク</button><div class="ob-meter"><i></i></div></div>
      <div class="ob-msg"></div>`;
    const q = (sel) => root.querySelector(sel);
    let busy = false, msgUntil = 0, reading = false, seq = 0, state = null, mic = null, shown = null, active = true;

    function msg(text, ms = 4000) { q(".ob-msg").textContent = text; msgUntil = Date.now() + ms; }
    function show(s) {
      state = s;
      const on = !!(s && s.aboard);
      if (on !== shown) { shown = on; opts.onShow?.(on); }
      if (!on) return;
      q(".ob-train").textContent = `${s.train}　${s.role}`;
      q(".ob-other").textContent = s.otherBroadcast || "";
      // 駅係員は「放送」のボタン1つ
      q(".ob-buttons").style.gridTemplateColumns = s.staff ? "1fr" : "";
      for (const b of root.querySelectorAll("[data-ob]")) {
        const k = b.dataset.ob, v = k === "Inside" ? s.inside : k === "Outside" ? s.outside : k === "Station" ? s.station : s.intercom;
        b.style.display = (k === "Station") === !!s.staff ? "" : "none";
        b.style.background = k === "Station" && v ? "#dc2626" : "";
        b.style.color = k === "Station" && v ? "#fff" : "";
        b.className = v ? "on-" + k.toLowerCase() : "";
        b.disabled = busy || (!v && k !== "Intercom" && !!s.otherBroadcast); // ほかの人が放送している間は、放送のボタンは押せない
      }
      if (Date.now() > msgUntil) q(".ob-msg").textContent = (s.members || []).join("／");
      micView();
    }
    // 読み直しは1つずつ。読んでいる間にボタンを押したら、その読みの結果は捨てる
    async function refresh() {
      const token = getToken();
      if (!active || document.hidden) return;
      if (!token) { show(null); return; }
      if (busy || reading) return;
      reading = true;
      const my = seq;
      try {
        const res = await fetch("/api/tid/onboard", { cache: "no-store", headers: { "X-Crew-Token": token } });
        const s = res.ok ? await res.json() : null;
        if (my === seq && !busy) show(s);
      } catch (e) { /* つながらなければ、そのまま */ }
      finally { reading = false; }
    }
    root.addEventListener("click", async (ev) => {
      const b = ev.target.closest("[data-ob]");
      if (!b || busy) return;
      busy = true; seq++;
      try {
        const j = await Gokko.post("/api/tid/onboard", { action: b.dataset.ob }, { "X-Crew-Token": getToken() });
        msg(j.message || "");
        busy = false;
        show(j.state);
      } catch (e) { msg(e.message); }
      finally { busy = false; }
    });
    setInterval(refresh, 1000);
    refresh();

    // ---- スマホのマイク ----
    const channel = () => !state || !state.aboard ? 0 : state.inside ? 1 : state.outside ? 2 : state.intercom ? 3 : state.station ? 4 : 0;
    function micView() {
      const b = q(".ob-micbtn");
      b.className = "ob-micbtn" + (mic ? " on" : "");
      b.textContent = mic ? "スマホのマイク 入" : "スマホのマイク";
    }
    async function startMic() {
      if (!window.isSecureContext) throw new Error("https:// で開いてください（マイクは https でないと使えません）");
      if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) throw new Error("このブラウザではマイクを使えません");
      const m = { gateUntil: 0, level: 0 };
      try {
        m.ctx = new (window.AudioContext || window.webkitAudioContext)();
        await m.ctx.resume();
        m.stream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true, channelCount: 1 } });
        if (!window.signalR) await loadScript(SIGNALR_URL);
        const opus = await import(OPUS_URL);
        m.encoder = await opus.createEncoder({ sampleRate: RATE, channels: 1, frameSize: FRAME, application: opus.Application.Voip, signal: opus.Signal.Voice, bitrate: 24000, vbr: true, complexity: 5 });
        const url = URL.createObjectURL(new Blob([CAPTURE], { type: "application/javascript" }));
        await m.ctx.audioWorklet.addModule(url);
        URL.revokeObjectURL(url);
        const source = m.ctx.createMediaStreamSource(m.stream);
        m.node = new AudioWorkletNode(m.ctx, "gokko-onboard-capture", { numberOfInputs: 1, numberOfOutputs: 1, outputChannelCount: [1] });
        m.node.port.onmessage = (e) => frame(m, e.data);
        const sink = m.ctx.createGain(); sink.gain.value = 0; // 処理を動かし続けるため、無音で出力につなぐ
        source.connect(m.node); m.node.connect(sink); sink.connect(m.ctx.destination);
        m.conn = new signalR.HubConnectionBuilder().withUrl("/onboard-phone").withAutomaticReconnect().build();
        // つなぎ直しても入れなかったとき・切れたときは、スマホのマイクを切る（「入」のまま声を捨て続けない）
        const lost = (text) => { if (mic !== m) return; stopMic(m); micView(); msg(text, 5000); };
        m.conn.onreconnected(async () => {
          try {
            const r = await m.conn.invoke("Join", getToken());
            if (!r.ok) { lost("スマホのマイクを切りました: " + (r.message || "入れませんでした")); return; }
            await m.conn.invoke("SetMic", true);
          } catch (e) {}
        });
        m.conn.onclose(() => lost("サーバーとの接続が切れたので、スマホのマイクを切りました（PC のマイクに戻しました）"));
        await m.conn.start();
        const j = await m.conn.invoke("Join", getToken());
        if (!j.ok) throw new Error(j.message);
        await m.conn.invoke("SetMic", true);
        mic = m;
      } catch (e) { stopMic(m); throw e; }
    }
    function stopMic(m) {
      m = m || mic;
      if (!m) return;
      try { m.conn && m.conn.invoke("SetMic", false).finally(() => m.conn.stop()); } catch (e) {}
      try { m.stream && m.stream.getTracks().forEach((t) => t.stop()); } catch (e) {}
      try { m.node && m.node.disconnect(); } catch (e) {}
      try { m.ctx && m.ctx.close(); } catch (e) {}
      try { m.encoder && m.encoder.free(); } catch (e) {}
      if (m === mic) mic = null;
    }
    function frame(m, pcm) {
      let peak = 0;
      for (let i = 0; i < pcm.length; i++) peak = Math.max(peak, Math.abs(pcm[i]));
      m.level = Math.max(m.level, Math.min(peak, 1));
      const now = performance.now();
      if (peak >= GATE) m.gateUntil = now + GATE_HOLD;
      const ch = channel();
      m.tx = ch > 0 && now < m.gateUntil;
      if (!m.tx || !m.conn || m.conn.state !== signalR.HubConnectionState.Connected) return;
      let packet;
      try { packet = m.encoder.encodeFloat(pcm, { maxPacketBytes: MAX_PACKET }); } catch (e) { return; }
      if (packet && packet.length > 0) m.conn.send("SendAudio", { channel: ch, senderId: "", opus: base64(packet) }).catch(() => {});
    }
    setInterval(() => { // マイクの大きさ（送っている間は赤）
      const meter = q(".ob-meter");
      const level = mic ? mic.level : 0;
      if (mic) mic.level *= 0.7;
      meter.firstElementChild.style.width = Math.round(level * 100) + "%";
      meter.classList.toggle("tx", !!(mic && mic.tx));
    }, 100);
    q(".ob-micbtn").addEventListener("click", async (ev) => {
      const b = ev.currentTarget;
      if (b.disabled) return;
      b.disabled = true;
      try {
        if (mic) { stopMic(); msg("PC のマイクに戻しました", 5000); }
        else { await startMic(); msg("スマホのマイクで話します（車内・車外・連絡のどれかを入にして、声を出すと送ります）", 5000); }
      } catch (e) {
        msg((e && e.name === "NotAllowedError") ? "マイクの使用が許可されませんでした。ブラウザの設定で許可してください" : "マイクを開けませんでした: " + (e && e.message || e), 5000);
      } finally { b.disabled = false; micView(); }
    });
    window.addEventListener("pagehide", () => stopMic());

    return {
      /** 読み直すか（運転士の画面に替わったときなどは止める）。止めたらマイクも切る */
      setActive(on) { active = on; if (!on) stopMic(); else refresh(); },
      stopMic: () => stopMic(),
    };
  }

  return { mount };
})();
