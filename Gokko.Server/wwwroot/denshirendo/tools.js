// 電子連動装置（denshirendo.html）の小窓と時計。信号制御盤（relaypanel/engine.js）と同じ道具（floattools.js）を、画面の位置で置く版。
// ・下の帯の data-pop のボタンで小窓（在線位置・ダイヤグラム・乗務メニュー・無線モニター）を開く。「ほか…」はこのサーバーの好きな画面
// ・小窓は上の帯で動かし、右下の角で大きさを変える。－ でしまう（中の画面は動いたまま）。置き場所はこの画面ごとにこのブラウザへ覚える
// ・「時計」でデジタル時計（ロープレの時刻）を出す・しまう。絵は信号制御盤の時計と同じ（relaypanel/parts の clock-*）
(() => {
  const SCREEN = new URLSearchParams(location.search).get('screen') || 'TH61-TH59';
  const store = {
    get(k, d) { try { const v = JSON.parse(localStorage.getItem(k)); return v ?? d; } catch (e) { return d; } },
    set(k, v) { try { localStorage.setItem(k, JSON.stringify(v)); } catch (e) {} },
  };

  // 引っぱって動かす・大きさを変える。o は {x, y, w, h}（画面の px）
  const clampIn = o => { o.x = Math.min(Math.max(o.x, -o.w + 80), innerWidth - 80); o.y = Math.min(Math.max(o.y, 0), innerHeight - 40); };
  function drag(e, o, put, done, mode) {
    const sx = e.clientX, sy = e.clientY, ox = o.x, oy = o.y, ow = o.w, oh = o.h;
    document.body.classList.add('dragging');
    const move = ev => {
      const dx = ev.clientX - sx, dy = ev.clientY - sy;
      if (mode === 'move') { o.x = ox + dx; o.y = oy + dy; clampIn(o); }
      else if (mode === 'ratio') { o.w = Math.max(96, ow + Math.max(dx, dy * ow / oh)); o.h = o.w / 2; }
      else { o.w = Math.max(220, ow + dx); o.h = Math.max(120, oh + dy); }
      put();
    };
    const up = () => { document.body.classList.remove('dragging'); removeEventListener('pointermove', move); removeEventListener('pointerup', up); done(); };
    addEventListener('pointermove', move); addEventListener('pointerup', up);
  }
  const putBox = (box, o) => Object.assign(box.style, { left: o.x + 'px', top: o.y + 'px', width: o.w + 'px', height: o.h + 'px' });

  // ---- 小窓 ----
  const boxOf = new Map(); // 置いた小窓の覚え書き → 箱（引っぱるときに置き直す）
  const pops = GokkoFloat.pops({
    key: 'denshiPops:' + SCREEN,
    tools: '[data-pop]',
    popUrl: document.getElementById('popUrl'),
    stowTitle: 'しまう（中の画面は動いたまま。下のボタンでまた出す）',
    place: (box, p) => { boxOf.set(p, box); clampIn(p); putBox(box, p); return () => boxOf.delete(p); },
    move: (e, p, done) => drag(e, p, () => putBox(boxOf.get(p), p), done, 'move'),
    size: (e, p, done) => drag(e, p, () => putBox(boxOf.get(p), p), done, 'size'),
    newAt: (n, w, h) => ({ x: 60 + n * 30, y: 60 + n * 30, w, h }),
  });

  // ---- デジタル時計（ロープレの時刻。日付と曜日はこの PC の今日） ----
  const clockKey = 'denshiClock:' + SCREEN;
  const c = store.get(clockKey, { on: false, x: 24, y: 80, w: 240 });
  const saveClock = () => store.set(clockKey, c);
  let clockBox = null;
  function showClock() {
    const box = document.createElement('div');
    box.id = 'floatClock';
    box._stop = GokkoFloat.clockFace(box);
    const grip = document.createElement('div');
    grip.className = 'grip';
    box.appendChild(grip);
    c.h = c.w / 2;
    const put = () => putBox(box, c);
    box.addEventListener('pointerdown', e => { e.preventDefault(); drag(e, c, put, saveClock, e.target === grip ? 'ratio' : 'move'); });
    document.body.appendChild(box);
    clampIn(c); put();
    clockBox = box;
  }
  function hideClock() { if (clockBox) { clockBox._stop(); clockBox.remove(); clockBox = null; } }
  const clockBtn = document.getElementById('clockBtn');
  if (clockBtn) clockBtn.onclick = () => { c.on = !clockBox; c.on ? showClock() : hideClock(); saveClock(); };

  pops.restore();
  if (c.on) showClock();
})();
