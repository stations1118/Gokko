// 列車無線の音（Opus）の共通部分。列車無線（radio.html）・無線モニター（radio-monitor.html）・交信の記録（radio-log.html）で使う。
// ・音声は Opus（16kHz・モノラル・40ms ごと・24kbps）。PC のクライアントと同じ形式。
//   圧縮と展開は libopus の WebAssembly（libopus-wasm）で行う（iPhone の Safari でも同じように動くように、WebCodecs は使わない）
// ・内線電話（extension/extphone.js）は読み込み方が違うので、同じ作りを自分で持っている
// 使い方:
//   GokkoVoice.loadOpus()                       … libopus-wasm を読む（2回目からはブラウザが覚えている）
//   GokkoVoice.newContext() / unlock(ctx)       … 音の出口を作る / 無音を鳴らして iPhone で音が出る状態にする
//   await GokkoVoice.openMic(ctx, onFrame)      … マイクを開き、16kHz・640 サンプル（40ms）ずつ onFrame(pcm) に渡す。{ stream, node, encoder, opus } を返す
//   GokkoVoice.player({ ctx, opus, input, canPlay, onPcm }) … 話す人ごとに展開して流す。push(話した人, bytes)・sweep(ms)・clear()
//   GokkoVoice.toBase64 / fromBase64            … 送り受けの形
(() => {
  const OPUS_URL = "https://cdn.jsdelivr.net/npm/libopus-wasm@0.4.1/dist/index.js";
  const RATE = 16000, FRAME = 640, BITRATE = 24000, MAX_PACKET = 400;

  const loadOpus = () => import(OPUS_URL);
  const newContext = () => new (window.AudioContext || window.webkitAudioContext)();
  // 先に無音を鳴らして、iPhone で音が出る状態にする
  function unlock(ctx) {
    const silent = ctx.createBufferSource(); silent.buffer = ctx.createBuffer(1, 1, ctx.sampleRate); silent.connect(ctx.destination); silent.start();
  }

  function toBase64(bytes) { let s = ""; for (let i = 0; i < bytes.length; i++) s += String.fromCharCode(bytes[i]); return btoa(s); }
  function fromBase64(text) { const s = atob(text); const b = new Uint8Array(s.length); for (let i = 0; i < s.length; i++) b[i] = s.charCodeAt(i); return b; }

  // マイクの音を 16kHz・640 サンプル（40ms）ずつにまとめる（AudioWorklet。入力の速さは端末による）
  const CAPTURE = `
    class Capture extends AudioWorkletProcessor {
      constructor() {
        super();
        this.ratio = sampleRate / ${RATE};
        // 折り返し雑音を防ぐ低域通過（7kHz、2次のバターワース）
        const w = 2 * Math.PI * Math.min(7000, sampleRate * 0.45) / sampleRate, q = Math.SQRT1_2;
        const a = Math.sin(w) / (2 * q), c = Math.cos(w), a0 = 1 + a;
        this.b0 = (1 - c) / 2 / a0; this.b1 = (1 - c) / a0; this.b2 = this.b0; this.a1 = -2 * c / a0; this.a2 = (1 - a) / a0;
        this.x1 = this.x2 = this.y1 = this.y2 = 0;
        this.pos = 0; this.prev = 0;
        this.out = new Float32Array(${FRAME}); this.n = 0;
      }
      process(inputs) {
        const ch = inputs[0] && inputs[0][0];
        if (!ch) return true;
        for (let i = 0; i < ch.length; i++) {
          const x = ch[i];
          const y = this.b0 * x + this.b1 * this.x1 + this.b2 * this.x2 - this.a1 * this.y1 - this.a2 * this.y2;
          this.x2 = this.x1; this.x1 = x; this.y2 = this.y1; this.y1 = y;
          // 入力 1 サンプルぶん進むあいだに、出力の位置（pos）を越えたら、前後をつないで 1 つ取る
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
    registerProcessor("gokko-capture", Capture);`;

  // マイク（エコー除去・雑音除去・自動音量を入）を開いて、圧縮器も作る
  async function openMic(ctx, onFrame) {
    const stream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true, channelCount: 1 } });
    let encoder = null;
    try {
      const opus = await loadOpus();
      encoder = await opus.createEncoder({
        sampleRate: RATE, channels: 1, frameSize: FRAME, application: opus.Application.Voip, signal: opus.Signal.Voice,
        bitrate: BITRATE, vbr: true, complexity: 5
      });
      const url = URL.createObjectURL(new Blob([CAPTURE], { type: "application/javascript" }));
      await ctx.audioWorklet.addModule(url);
      URL.revokeObjectURL(url);
      const source = ctx.createMediaStreamSource(stream);
      const node = new AudioWorkletNode(ctx, "gokko-capture", { numberOfInputs: 1, numberOfOutputs: 1, outputChannelCount: [1] });
      node.port.onmessage = (e) => onFrame(e.data);
      const sink = ctx.createGain(); sink.gain.value = 0; // 処理を動かし続けるため、無音で出力につなぐ
      source.connect(node); node.connect(sink); sink.connect(ctx.destination);
      return { stream, node, encoder, opus };
    } catch (e) {
      // 途中で開けなかったら、開いたマイクを閉じてから知らせる
      try { stream.getTracks().forEach((t) => t.stop()); } catch (x) {}
      try { encoder && encoder.free(); } catch (x) {}
      throw e;
    }
  }

  // 受けた声を流す。展開器は話す人ごと（前の音を覚えている）
  // ctx・opus・input は関数で渡す（音を開き直すと替わるので）。canPlay が false のあいだは流さない。onPcm は展開した音（音量の目盛りなど）
  function player({ ctx, opus, input, canPlay = () => true, onPcm = null }) {
    const voices = new Map(); // 話した人 → { decoder, waiting, next, last }

    function play(v, bytes) {
      const c = ctx();
      if (!c || !canPlay()) return;
      let pcm;
      try { pcm = v.decoder.decodeFloat(bytes); } catch (e) { return; }
      if (!pcm || pcm.length === 0) return;
      if (onPcm) onPcm(pcm);
      const buffer = c.createBuffer(1, pcm.length, RATE);
      buffer.getChannelData(0).set(pcm);
      const src = c.createBufferSource(); src.buffer = buffer; src.connect(input());
      // 少し貯めてから流す（届く間隔のゆれを吸収する）。遅れすぎたら詰め直す
      const t = c.currentTime;
      if (v.next < t + 0.02 || v.next > t + 0.6) v.next = t + 0.12;
      src.start(v.next);
      v.next += buffer.duration;
      v.last = performance.now();
    }

    function push(sender, bytes) {
      if (bytes.length === 0 || bytes.length > MAX_PACKET) return;
      let v = voices.get(sender);
      if (!v) {
        // できるまでに届いたものは貯めておく
        v = { decoder: null, waiting: [bytes], next: 0, last: performance.now() };
        voices.set(sender, v);
        opus().createDecoder({ sampleRate: RATE, channels: 1 }).then((d) => {
          v.decoder = d;
          for (const b of v.waiting.splice(0)) play(v, b);
        }).catch(() => voices.delete(sender));
        return;
      }
      if (!v.decoder) { if (v.waiting.length < 10) v.waiting.push(bytes); return; }
      play(v, bytes);
    }

    // しばらく声の来ない人の展開器を片づける
    function sweep(idleMs) {
      const now = performance.now();
      for (const [id, v] of voices) if (v.decoder && now - v.last > idleMs) { try { v.decoder.free(); } catch (e) {} voices.delete(id); }
    }

    function clear() {
      for (const v of voices.values()) { try { v.decoder && v.decoder.free(); } catch (e) {} }
      voices.clear();
    }

    return { push, sweep, clear };
  }

  window.GokkoVoice = { RATE, FRAME, BITRATE, MAX_PACKET, loadOpus, newContext, unlock, openMic, player, toBase64, fromBase64 };
})();
