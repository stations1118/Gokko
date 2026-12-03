// 盤の上に置く小窓と時計の共通部分。信号制御盤（relaypanel/engine.js）と電子連動装置（denshirendo/tools.js）で使う。
// 置き場所の決め方（盤の座標で覚えて盤と一緒に動くか、画面の位置で覚えるか）は、各画面が place・move・size・newAt で渡す。
// ・GokkoFloat.pops({ key, tools, popUrl, stowTitle, onForeign, place, move, size, newAt })
//     小窓（tid.html・ダイヤグラムなど）。tools は data-pop のボタンを選ぶ CSS の書き方、popUrl は「ほか…」のボタン。
//     place(box, p) は置いて、閉じたときの片づけの関数を返す。move・size(e, p, done) は引っぱり。newAt(n, w, h) は新しく開く場所と大きさ
//     { restore() }（覚えていた小窓を出し直す）を返す
// ・GokkoFloat.clockFace(box) … デジタル時計（ロープレの時刻。日付と曜日はこの PC の今日）の絵を box に描き、動かす。止める関数を返す
//     絵は relaypanel/parts の clock-*（枠は clock-face.svg（320×160）で、数字などの置き場所はその中の注記に合わせる）
(() => {
  const PARTS = 'relaypanel/parts/';
  const NS = 'http://www.w3.org/2000/svg';
  const store = {
    get(k, d) { try { const v = localStorage.getItem(k); return v == null ? d : (JSON.parse(v) ?? d); } catch (e) { return d; } },
    set(k, v) { try { localStorage.setItem(k, JSON.stringify(v)); } catch (e) {} },
  };

  function pops({ key, tools, popUrl, stowTitle, onForeign, place, move, size, newAt }) {
    let list = store.get(key, []), popZ = 40;
    const save = () => store.set(key, list);
    const buttons = () => document.querySelectorAll(tools);

    function openPop(p, isNew) {
      const box = document.createElement('div');
      box.className = 'pop';
      box.innerHTML = `<div class="bar"><span></span><input type="range" class="zoom" min="40" max="200" step="5" title="中の画面の大きさ"><button>－</button><button title="新しいタブで開く">↗</button><button title="閉じる">×</button></div><iframe></iframe><div class="grip" title="大きさを変える"></div>`;
      box.querySelector('span').textContent = p.title;
      const frame = box.querySelector('iframe');
      frame.src = p.url;
      // 中の画面の大きさ（%）。同じサーバーの画面なので、中の html に zoom をかける。読み直すたびにかけ直す
      const zoom = box.querySelector('.zoom');
      zoom.value = p.zoom || 100;
      const applyZoom = () => { try { frame.contentDocument.documentElement.style.zoom = (p.zoom || 100) / 100; } catch (e) {} };
      frame.addEventListener('load', applyZoom);
      zoom.addEventListener('input', () => { p.zoom = +zoom.value; applyZoom(); });
      zoom.addEventListener('change', save);
      zoom.addEventListener('pointerdown', e => e.stopPropagation());
      const [stowBtn, openBtn, closeBtn] = box.querySelectorAll('button');
      stowBtn.title = stowTitle;
      let unplace = null;
      stowBtn.onclick = () => { box.classList.add('stowed'); markStowed(); };
      openBtn.onclick = () => window.open(p.url, '_blank');
      closeBtn.onclick = () => { box.remove(); if (unplace) unplace(); list = list.filter(q => q !== p); save(); markStowed(); };
      box._pop = p;
      box.querySelector('.bar').addEventListener('pointerdown', e => { if (e.target.tagName !== 'BUTTON' && e.target.tagName !== 'INPUT') move(e, p, save); });
      // 右下の角で大きさを変える
      box.querySelector('.grip').addEventListener('pointerdown', e => { e.preventDefault(); e.stopPropagation(); size(e, p, save); });
      // 触った小窓を前へ（入れ替えると中の画面が読み直しになり、ボタンも押せなくなるので、重なりの順だけ変える）
      box.addEventListener('pointerdown', () => { box.style.zIndex = ++popZ; }, true);
      document.body.appendChild(box);
      unplace = place(box, p);
      if (isNew) { list.push(p); save(); }
    }
    // しまった小窓（中の画面は動いたまま）。同じ画面のボタンに印を付ける。しまったことは覚えない（読み直すと出る）
    function markStowed() {
      const urls = new Set([...document.querySelectorAll('.pop.stowed')].map(b => b._pop.url));
      const own = new Set([...buttons()].map(b => b.dataset.pop));
      for (const b of buttons()) b.classList.toggle('stowed', urls.has(b.dataset.pop));
      if (popUrl) popUrl.classList.toggle('stowed', [...urls].some(u => !own.has(u))); // 「ほか…」で開いたもの
    }
    // 初めの大きさは 720×420。ボタンに data-w・data-h があれば、その大きさ（画面の点で）
    // 同じ画面をしまってあれば、新しく開かずに、それを出す
    function newPop(url, title, w = 720, h = 420) {
      const stowed = [...document.querySelectorAll('.pop.stowed')].find(b => b._pop.url === url);
      if (stowed) { stowed.classList.remove('stowed'); stowed.style.zIndex = ++popZ; markStowed(); return; }
      openPop({ url, title, ...newAt(list.length, w, h) }, true);
    }
    for (const b of buttons()) b.onclick = () => newPop(b.dataset.pop, b.dataset.title, +b.dataset.w || 720, +b.dataset.h || 420);
    if (popUrl) popUrl.onclick = () => {
      // 「ほか…」で開いてしまった小窓があれば、先にそれを出す
      const own = new Set([...buttons()].map(b => b.dataset.pop));
      const others = [...document.querySelectorAll('.pop.stowed')].filter(b => !own.has(b._pop.url));
      if (others.length) { for (const b of others) { b.classList.remove('stowed'); b.style.zIndex = ++popZ; } markStowed(); return; }
      const u = prompt('小窓で開く画面（このサーバーの中の画面。例: tid.html?names=1）', 'tid.html');
      if (!u) return;
      const url = new URL(u, location.href);
      if (url.origin !== location.origin) { if (onForeign) onForeign(); return; }
      newPop(url.pathname.slice(1) + url.search, url.pathname.slice(1));
    };

    return { restore() { for (const p of list) openPop(p, false); } };
  }

  function clockFace(box) {
    const svg = document.createElementNS(NS, 'svg');
    svg.setAttribute('viewBox', '0 0 320 160');
    box.appendChild(svg);
    const part = (name, x, y, w, h) => {
      const e = document.createElementNS(NS, 'image');
      for (const [k, v] of Object.entries({ href: PARTS + name + '.svg', x, y, width: w, height: h, preserveAspectRatio: 'none' })) e.setAttribute(k, v);
      svg.appendChild(e); return e;
    };
    const setImg = (e, name) => { const h = PARTS + name + '.svg'; if (e.getAttribute('href') !== h) e.setAttribute('href', h); };
    part('clock-face', 0, 0, 320, 160);
    const digit = (x, y, w, h) => { const e = part('clock-digit-8', x, y, w, h); return v => v == null ? e.setAttribute('visibility', 'hidden') : (e.removeAttribute('visibility'), setImg(e, `clock-digit-${v}`)); };
    const D = {
      h: [digit(18, 18, 49, 84), digit(67, 18, 49, 84)],
      m: [digit(140.5, 18, 49, 84), digit(189.5, 18, 49, 84)],
      s: [digit(246.5, 54, 28, 48), digit(274.5, 54, 28, 48)],
      mo: [digit(24, 116, 15.75, 27), digit(41, 116, 15.75, 27)],
      d: [digit(72, 116, 15.75, 27), digit(89, 116, 15.75, 27)],
    };
    const colon = part('clock-colon', 116, 18, 24.5, 84);
    const wday = part('clock-wday-0', 268, 116, 27, 27);
    const two = (pair, n, blankTens) => { pair[0](blankTens && n < 10 ? null : Math.floor(n / 10)); pair[1](n % 10); };
    const tick = () => {
      const s = Math.floor(GokkoClock.daySec(GokkoClock.now()) + 0.002) % 86400;
      two(D.h, Math.floor(s / 3600)); two(D.m, Math.floor(s / 60) % 60); two(D.s, s % 60);
      colon.style.opacity = (Date.now() % 1000) < 500 ? 1 : 0.25;   // 点は 1 秒ごとに点滅
      const today = new Date();
      two(D.mo, today.getMonth() + 1, true); two(D.d, today.getDate());
      setImg(wday, `clock-wday-${today.getDay()}`);
    };
    tick();
    const timer = setInterval(tick, 250);
    return () => clearInterval(timer);
  }

  window.GokkoFloat = { pops, clockFace };
})();
