// 配線図に重ねる進路のボタンの置き場（人間卒業モード ctc.js と、司令用管理画面の手動進路構成 manualmap.js で共通）。
// ・ボタンの置き場は ctc-layout.json の stations。書いていない駅は、進路の始まり（信号機の場所）の手前に自動で置く（autoGroups）
// ・同じ信号機の進路は縦に積み、同じ場所のほかのてこは手前へ列を足す。総括制御で2つ取れる進路は、まとめたボタンの列を足す
// ・列番の札は、ボタンにも先に置いた札にも重ならない所に置く（labelAt）
(() => {
  // ボタンの大きさ（px）。名前（てこの名前は4文字まで）を1行で書ける幅の、正方形に近い形。まとめたボタン（総括制御）だけ幅を広く。
  // 進路の向きへ浅く尖った形で、尖りの頂点がボタンの端（幅に含む）
  const SIZE = { COLW: 34, COMBOW: 58, ROWH: 24, GAP: 2, TIP: 5 };
  const near = (a, b) => Math.abs(a[0] - b[0]) < 0.05 && Math.abs(a[1] - b[1]) < 0.05;

  // 点 p が、線分 a–b の上にあるか
  const between = (p, a, b) => {
    const dx = b[0] - a[0], dy = b[1] - a[1], n = dx * dx + dy * dy;
    const t = n ? Math.max(0, Math.min(1, ((p[0] - a[0]) * dx + (p[1] - a[1]) * dy) / n)) : 0;
    return near(p, [a[0] + dx * t, a[1] + dy * t]);
  };

  // 進路の始まり（信号機の場所）を、在線位置の画面の線から探す: 進路の最初の回路の端のうち、接近区間の回路に接する端。
  // 見つからなければ、次の回路に接しない端のうち、R の進路は左端・L の進路は右端。
  function signalPoint(r, layout) {
    const lines = (c) => layout.circuits[c] || [];
    const first = r.circuits.find((c) => lines(c).length);
    if (!first) return null;
    // 接近区間の線が、最初の回路の線の途中につながる所も端に数える（駒野の 25R。5番線は、6番線から上がる渡り線の途中につながる）
    const on = (p) => lines(first).some((l) => l.slice(1).some((b, i) => between(p, l[i], b)));
    const joins = (r.approach || []).flatMap(lines).flatMap((l) => [l[0], l[l.length - 1]]).filter(on);
    const ends = lines(first).flatMap((l) => [l[0], l[l.length - 1]]).concat(joins);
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

  // conf: ctc-layout.json、data: 駅 → 盤の駅データ（進路・てこ）、stations: 描く駅、kindOf(st, id): "main"・"shunt"
  // keep(id): 置く進路か（手動進路構成は、総括制御のまとめたボタンを置かない）。置かない進路を抜いて、空いた列は詰める
  // size: ボタンの大きさ（手動進路構成は小さくする）。書かなければ SIZE
  // row: 同じ信号機の進路を縦に積まず、線に沿って横1列に並べる（縦を詰めて小さく描く手動進路構成）。ctc-layout.json の手で決めた置き場は使わず、全駅を自動で置く
  function create({ conf, data, stations, kindOf, keep = () => true, size = SIZE, row = false }) {
    const { COLW, COMBOW, ROWH, GAP } = size;
    const colW = (c) => (c.some((x) => x.includes("+")) ? COMBOW : COLW);
    const colsW = (cols) => cols.reduce((a, c) => a + colW(c) + GAP, 0) - GAP;
    const trim = (cols) => cols.map((c) => c.filter(keep)).filter((c) => c.length);

    // ボタンは信号機の手前（R は左・L は右）に置き、尖った先を信号機に向ける。
    // 置き場は束（tid と同じ形 { at, grow, cols, side }）で返す。at は駅の左端からの座標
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
        const cols = row ? trim(g.cols).flat().map((id) => [id]) : trim(g.cols);
        const w = colsW(cols) / conf.unit;
        // R: 右の端（尖り）を信号機の少し左に。L: 左の端を信号機の少し右に。L の列は信号機に近い順に右へ並ぶので、並びを逆に持つ
        return g.side === "L"
          ? { at: [g.p[0] - stn.x0 + 0.1, g.p[1]], grow: "down", cols, side: "L", auto: true }
          : { at: [g.p[0] - stn.x0 - 0.1 - w, g.p[1]], grow: "down", cols: cols.slice().reverse(), side: "R", auto: true };
      }).filter((g) => g.cols.length);
      return autoCache[st];
    }

    // 横1列（row）の置き場: 進路ごとにボタン1つ（手動進路構成は信号機ごとにまとめた進路を渡す）。
    // ・ボタンは自分の駅の中に収める（単線区間は駅間が短く、信号機の手前に置くと隣の駅の所にはみ出すため）
    // ・駅の外から入る場内の信号機は、同じてこの反対向きの出発の信号機の隣（番線の端）に並べる（12L と 12R のように、番線ごとのてこの駅）
    // ・重なったときにずらす向き（away）: 場内は駅の内側へ、ほかは信号機から離れる向きへ
    // cache: false は、手動進路構成が駅を広げる前に、駅だけの座標で置き場を見積もるとき（覚えない）
    function rowGroups(st, layout, stn, cache = true) {
      if (cache && autoCache[st]) return autoCache[st];
      const d = data[st];
      if (!d) return [];
      const w = COLW / conf.unit, gap = GAP / conf.unit, width = stn.x1 - stn.x0;
      const sigs = [], seen = new Set();
      for (const r of d.routes) {
        if (!keep(r.name) || seen.has(r.name)) continue;
        const p = signalPoint(r, layout);
        if (!p) continue;
        seen.add(r.name);
        const entrance = !r.departure && kindOf(st, r.name) === "main" && (r.approach || []).some((c) => !String(c).startsWith(st + "_"));
        // track: 出発は列車が止まっている番線の回路（接近区間の最後の回路）。circuits: 場内の進路の回路（データの並びは順不同）
        const cs = r.circuits || [], ap = r.approach || [];
        sigs.push({ id: r.name, lever: r.lever, side: r.side, departure: !!r.departure, entrance, y: p[1],
          track: r.departure ? ap[ap.length - 1] : null, circuits: cs,
          left: r.side === "L" ? p[0] - stn.x0 + 0.1 : p[0] - stn.x0 - 0.1 - w });
      }
      for (const s of sigs) {
        if (!s.entrance) continue;
        const partner = sigs.find((o) => o !== s && o.departure && o.lever === s.lever && o.side !== s.side);
        if (!partner) continue;
        // 段は、場内の進路が入る番線（進路の回路に、出発の信号機の番線の回路が入っている）。相方の番線を先に見る。
        // 高見沢・水越の 12R は相方の 12L と同じ1番線。三郷の 12R は1番線（相方の 12L は2番線、1番線の出発は 13R）。
        // 西赤山の 13L は2番線（相方の 13R は1番線、2番線の出発は 12L）。分からなければ、信号機の建っている線の段のまま。横は相方の隣（番線の端）
        const into = [partner, ...sigs.filter((o) => o.departure && o !== partner)].find((o) => o.track && s.circuits.includes(o.track));
        if (into) s.y = into.y;
        s.left = s.side === "R" ? partner.left + w + gap : partner.left - gap - w;
      }
      const clamp = (x) => Math.max(0.05, Math.min(width - w - 0.05, x));
      // 場内をあとに置く（先に置いた出発の隣へ、重なったら内側へずらす）
      const out = sigs.sort((a, b) => a.entrance - b.entrance).map((s) => ({
        at: [clamp(s.left), s.y], grow: "down", cols: [[s.id]], side: s.side, auto: true,
        away: s.entrance ? (s.side === "R" ? 1 : -1) : (s.side === "L" ? 1 : -1)
      }));
      if (cache) autoCache[st] = out;
      return out;
    }

    // 置いたボタンの一覧 [{ st, id, left, top }]（px）
    function buttons(X, Y, layout) {
      const out = [], shared = [];   // shared: 横1列のとき、駅をまたいで重なりを避ける（隣の駅の端のボタンと重なるため）
      for (const st of stations) {
        const stn = layout.stations.find((x) => x.id === st);
        if (!stn) continue;
        const placed = row ? shared : [];   // 自動で置いた束の場所（重なったら、信号機から離れる向きへずらす）
        const groups = conf.stations[st] && !row ? conf.stations[st].map((g) => ({ ...g, cols: trim(g.cols) })).filter((g) => g.cols.length) : row ? rowGroups(st, layout, stn) : autoGroups(st, layout, stn);
        for (const g of groups) {
          let base = X(stn.x0 + g.at[0]);
          if (g.auto) {
            const w = colsW(g.cols), top = Y(g.at[1]) - ROWH / 2, bottom = top + Math.max(...g.cols.map((c) => c.length)) * (ROWH + GAP);
            const away = g.away || (g.side === "L" ? 1 : -1);
            for (let i = 0; i < (row ? 200 : 60) && placed.some((r) => base < r[2] && base + w > r[0] && top < r[3] && bottom > r[1]); i++) base += away * 4;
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

    return { buttons, labelAt, rowSpots: (st, layout, stn) => rowGroups(st, layout, stn, false) };
  }

  // 区間の駅だけにして大きく描く（tid.html が配線のデータを読んだときに呼ぶ）。両側の駅間も残す（列車が近づくのが見えるように）
  function prepare(raw, conf, stations) {
    const seq = raw.sequence, keep = new Set();
    seq.forEach((e, i) => {
      if (!e.yard || !stations.includes(e.yard)) return;
      keep.add(i);
      if (i > 0 && !seq[i - 1].yard) keep.add(i - 1);
      if (i + 1 < seq.length && !seq[i + 1].yard) keep.add(i + 1);
    });
    return {
      ...raw, unit: conf.unit || raw.unit, unitY: conf.unitY || raw.unitY, boxPad: conf.boxPad || 0,
      sequence: seq.filter((_, i) => keep.has(i)).map((e) => e.yard ? e : { ...e, gap: Math.max(6, Math.round(e.gap * (conf.gapScale || 1))) })
    };
  }

  window.GokkoRouteButtons = { SIZE, create, prepare };
})();
