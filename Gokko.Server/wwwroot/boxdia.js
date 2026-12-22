// 行路の箱ダイヤ（出勤簿・運用表で共通）。横に駅、縦に時刻の順の列車を並べる（/api/tid/duties/box）。
// GokkoBoxDia.show(入れ物, 行路番号) で中に出し、data-box="行路番号" の付いた要素を押すと上に重ねて出す。common.js のあとに読む。
(() => {
  const css = `
  .bx-modal { position: fixed; inset: 0; background: rgba(0,0,0,.6); display: grid; place-items: center; padding: 10px; z-index: 20; }
  .bx-sheet { background: #22304a; border: 1px solid #33445c; border-radius: 12px; width: min(820px, 100%); max-height: 100%; overflow: auto; padding: 12px 14px; }
  .bx-head { display: flex; flex-wrap: wrap; align-items: baseline; gap: 4px 14px; }
  .bx-head h3 { margin: 0; font-size: 18px; }
  .bx-head span { color: #93a3b8; font-size: 12px; }
  .bx-head button { margin-left: auto; font: inherit; font-size: 13px; border: 1px solid #33445c; background: #26354b; color: #e8eef6; border-radius: 6px; padding: 2px 12px; cursor: pointer; }
  .bx-svg { display: block; margin-top: 8px; font-family: "Yu Gothic UI", "Meiryo", "Hiragino Sans", sans-serif; font-variant-numeric: tabular-nums; }
  .bx-svg .st { fill: #e8eef6; font-size: 13px; font-weight: 700; }
  .bx-svg .grid { stroke: #33445c; }
  .bx-svg .run { stroke: #4aa3ff; stroke-width: 2.5; fill: none; }
  .bx-svg .run.ride { stroke: #93a3b8; stroke-dasharray: 5 4; }
  .bx-svg .run.shunt { stroke: #35b86b; }
  .bx-svg .run.off { stroke: #ff8a80; stroke-dasharray: 2 4; }
  .bx-svg .join { stroke: #4aa3ff; stroke-width: 2.5; }
  .bx-svg .join.other { stroke-dasharray: 3 4; stroke-width: 1.5; }
  .bx-svg .tm { fill: #e8eef6; font-size: 12.5px; }
  .bx-svg .no { fill: #e8eef6; font-size: 12.5px; font-weight: 700; paint-order: stroke; stroke: #22304a; stroke-width: 4px; }
  .bx-svg .gap { fill: #ffd479; font-size: 11.5px; paint-order: stroke; stroke: #22304a; stroke-width: 4px; }
  .bx-svg .off-t { fill: #ff8a80; font-size: 11px; }
  .bx-svg .band { fill: #2a3a58; }
  .bx-svg .box rect { fill: #0c111a; stroke: #e8eef6; stroke-width: .8; }
  .bx-svg .box text { fill: #fff; font-size: 11px; font-weight: 700; }
  .bx-svg .badge rect { fill: #1f8a4c; }
  .bx-svg .badge text { fill: #fff; font-size: 11px; font-weight: 700; }
  .bx-legend { color: #93a3b8; font-size: 11.5px; margin-top: 6px; }
  .bx-none { color: #93a3b8; font-size: 13px; }`;
  const style = document.createElement("style");
  style.textContent = css;
  document.head.appendChild(style);

  const esc = (s) => Gokko.esc(s);
  // 時刻は「649」の書き方（秒は出さない）
  const hm = (t) => { if (!t) return ""; const [h, m] = t.split(":"); return `${Number(h) % 24}${m}`; };
  const hhmm = (t) => { if (!t) return ""; const [h, m] = t.split(":"); return `${Number(h) % 24}:${m}`; };
  const text = (x, y, cls, s, anchor = "middle") => `<text x="${x}" y="${y}" class="${cls}" text-anchor="${anchor}">${esc(s)}</text>`;
  const box = (x, y, s) => `<g class="box"><rect x="${x - 9}" y="${y - 9}" width="18" height="17" rx="2"/>${text(x, y + 3.5, "", s)}</g>`;

  function svg(d, width) {
    const n = d.stations.length, pad = 40;
    const step = n > 1 ? (width - pad * 2) / (n - 1) : 0;
    const X = (name) => { const i = d.stations.indexOf(name); return n > 1 ? pad + Math.max(i, 0) * step : width / 2; };
    const head = Math.max(1, ...d.stations.map((s) => [...s].length)) * 15 + 12; // 駅名は縦書き
    let y = head + 26, out = "", prev = null;
    const rows = [];
    for (const r of d.rows) {
      const a = X(r.from), b = X(r.to), rev = b < a;
      // 短い線は「取」「渡」の箱が列番を隠すので、列番を箱の上に上げる分だけ行をあける
      const lift = (r.take || r.hand) && Math.abs(a - b) < 80 ? 16 : 0;
      // 前の列車との間
      if (prev) {
        const join = prev.to === r.from && r.mark !== "休憩";
        const extra = (r.mark === "休憩" ? 30 : r.shunt ? 22 : join ? 0 : 8) + lift;
        const y0 = y - 36, y1 = y + extra;
        const min = r.wait != null ? `${r.wait}分` : "";
        const label = r.mark === "休憩" ? `${r.nap ? "仮眠" : "休憩"} ${min}` : r.mark === "－" || !r.mark ? "" : `${r.mark} ${min}`;
        if (r.mark === "休憩") out += `<rect class="band" x="4" y="${(y0 + y1) / 2 - 11}" width="${width - 8}" height="22" rx="6"/>${text(width / 2, (y0 + y1) / 2 + 4, "gap", label)}`;
        else {
          const x = X(r.from), left = x > width / 2;
          if (join) out += `<line class="join${r.mark === "－" ? "" : " other"}" x1="${x}" y1="${y0}" x2="${x}" y2="${y1}"/>`;
          const lx = join ? x + (left ? -14 : 14) : width / 2; // 「取」「渡」の箱の外に出す
          const anchor = join ? (left ? "end" : "start") : "middle";
          if (label) out += text(lx, lift ? y0 + 16 : (y0 + y1) / 2 + 4, "gap", label, anchor);
          if (r.shunt) {
            const bx = x + (left ? -70 : 70), by = (y0 + y1) / 2;
            out += `${text(bx + (left ? 24 : -24), by + 4, "tm", hm(r.shunt), left ? "start" : "end")}<g class="badge"><rect x="${bx - 18}" y="${by - 9}" width="36" height="18" rx="3"/>${text(bx, by + 4, "", "入換")}</g>`;
          }
        }
        y += extra;
      } else y += lift;

      const cls = r.cancel ? " off" : r.kind === "便乗" ? " ride" : r.kind === "入換" ? " shunt" : "";
      if (a === b) out += `<circle cx="${a}" cy="${y}" r="4" fill="${r.kind === "入換" ? "#35b86b" : "#4aa3ff"}"/>`;
      else out += `<line class="run${cls}" x1="${a}" y1="${y}" x2="${b}" y2="${y}"/>`;
      // 発の時刻は発の駅の外側、着の時刻は着の駅の外側
      const same = a === b;
      out += text(a + (rev ? 5 : -5), y + 4, "tm", hm(r.dep), rev ? "start" : "end");
      out += text(b + (rev ? -5 : 5), y + (same ? 18 : 4), "tm", hm(r.arr), rev ? "end" : "start");
      const no = r.train + (r.kind === "便乗" ? "（便）" : r.kind === "入換" ? "（入換）" : "");
      const mid = Math.min(width - 30, Math.max(30, (a + b) / 2));
      out += text(mid, y - 7 - (lift ? 18 : 0), "no", no);
      if (r.cancel) out += text(mid, y + 15, "off-t", r.cancel);
      if (r.take) out += box(a, y - 12, "取");
      if (r.hand) out += box(b, y - 12, "渡");
      prev = r;
      y += 42;
    }

    const height = y - 16;
    const cols = d.stations.map((s) => {
      const x = X(s);
      return `<line class="grid" x1="${x}" y1="${head}" x2="${x}" y2="${height}"/>` + [...s].map((c, i) => text(x, 14 + i * 15, "st", c)).join("");
    }).join("");
    return `<svg class="bx-svg" width="${width}" height="${height}" viewBox="0 0 ${width} ${height}">${cols}<line class="grid" x1="0" y1="${head}" x2="${width}" y2="${head}"/>${out}</svg>`;
  }

  function summary(d) {
    const h = `${Math.floor(d.handleMinutes / 60)}:${String(d.handleMinutes % 60).padStart(2, "0")}`;
    return `${hhmm(d.start)}〜${hhmm(d.end)}　ハンドル ${h}　列車 ${d.rows.length}本`;
  }

  async function load(id) {
    const res = await fetch(`/api/tid/duties/box?duty=${encodeURIComponent(id)}`, { cache: "no-store" });
    if (!res.ok) throw new Error(res.status === 404 ? "この行路はありません" : "箱ダイヤを読めませんでした");
    return res.json();
  }

  // 入れ物の幅に合わせて描く（スマホでも横にはみ出さない）
  async function show(el, id, close) {
    el.dataset.boxId = id;
    el.innerHTML = `<span class="bx-none">読み込み中…</span>`;
    let d;
    try { d = await load(id); }
    catch (e) { if (el.dataset.boxId === id) el.innerHTML = `<span class="bx-none">${esc(e.message)}</span>`; return; }
    if (el.dataset.boxId !== id) return; // 読んでいる間に、ほかの行路が選ばれた
    el.innerHTML = `<div class="bx-head"><h3>第 ${esc(d.id)} 行路</h3><span>${esc(summary(d))}</span>${close ? `<button type="button" data-box-close>閉じる</button>` : ""}</div>
      <div class="bx-body"></div>
      <div class="bx-legend">渡＝この列車をほかの行路に渡す　取＝ほかの行路から取る　待＝次の列車を待って受け取る　交＝乗務員と列車を取り替える　換＝ほかの列車に移る　（便）＝便乗</div>`;
    const body = el.querySelector(".bx-body");
    const draw = () => { body.innerHTML = d.rows.length ? svg(d, Math.max(300, body.clientWidth)) : `<span class="bx-none">列車がありません</span>`; };
    draw();
    draw(); // 1回目で縦のスクロールバーが出ると幅が変わるので、その幅で描き直す
    el.boxDraw = draw;
  }

  let modal = null;
  function closeModal() { if (modal) { modal.remove(); modal = null; } }
  function open(id) {
    closeModal();
    modal = document.createElement("div");
    modal.className = "bx-modal";
    modal.innerHTML = `<div class="bx-sheet" role="dialog" aria-label="箱ダイヤ"></div>`;
    document.body.appendChild(modal);
    show(modal.firstChild, id, true);
  }

  document.addEventListener("click", (ev) => {
    const b = ev.target.closest("[data-box]");
    if (b) { open(b.dataset.box); return; }
    if (modal && (ev.target === modal || ev.target.closest("[data-box-close]"))) closeModal();
  });
  document.addEventListener("keydown", (ev) => { if (ev.key === "Escape") closeModal(); });
  window.addEventListener("resize", () => { for (const el of document.querySelectorAll("[data-box-id]")) el.boxDraw?.(); });

  window.GokkoBoxDia = { show, open };
})();
