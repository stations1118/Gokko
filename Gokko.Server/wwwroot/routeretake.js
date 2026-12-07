// 進路の取り直し（司令用管理画面）: 自動進路構成が取った場内・出発の進路を取り消し、自動進路構成に今の指示で取り直させる。
// 抑止にはしない。番線・出発順序を変えてから押すと、その指示で取り直す（出発順序・走行順を変えたときは、サーバーが自動でも取り消す）。
// 列車が接近しているときは、手動進路構成と同じく「通告は完了したか？」を確かめてから取り消す。列車が進路に入っていれば取り消せない。
// api(method, path, body) はその画面の API（/api/dia など）を呼ぶ。ask は GokkoDia.ask（確かめの窓）。
(function () {
  const esc = (s) => Gokko.esc(s);

  function panel({ el, api, ask, after }) {
    el.innerHTML = `<div class="muted" style="margin-bottom:8px">自動進路構成が取った進路を取り消して、今の番線・出発順序で取り直させます（抑止にはしません）。急な番線変更・出発順序の変更で、取った進路が邪魔なときに使います。出発順序・走行順を変えたときは、あとになった列車のまだ入っていない出発をサーバーが自動で取り消します。</div>
      <div class="row" style="margin-bottom:6px">
        <label>列車で絞る <input data-rt="filter" size="8" placeholder="列番"></label>
        <span data-rt="result" class="muted"></span>
      </div>
      <div data-rt="list" class="muted">読み込み中…</div>`;
    const q = (k) => el.querySelector(`[data-rt="${k}"]`);
    let rows = [];

    const routesText = (g) => g.routes.length === 0 ? `<span class="muted">—</span>` : esc(g.routes.join("・"));
    // 場内・出発ごとの状態の札（進入済み＝取り消せない、接近中＝通告の確かめが要る）
    const badge = (g) => g.routes.length === 0 ? "" : g.entered ? ` <span class="ng" title="列車がもう進路に入っています">進入済み</span>`
      : g.near ? ` <span style="color:#b85c00" title="接近鎖錠の区間に列車がいます。取り消すときは通告を済ませてください">接近中</span>` : "";
    const can = (g) => g.routes.length > 0 && !g.entered;

    function draw() {
      const f = q("filter").value.trim();
      const list = rows.filter((r) => !f || r.train.includes(f));
      const html = list.length === 0
        ? `<div class="muted">${rows.length === 0 ? "自動進路構成が取っている進路はありません" : "絞り込みに合う列車がありません"}</div>`
        : `<div style="overflow-x:auto"><table style="font-size:13px">
          <tr class="muted"><td>列車</td><td>駅</td><td>番線</td><td>場内</td><td>出発</td><td></td></tr>
          ${list.map((r) => {
            const key = `data-train="${esc(r.train)}" data-station="${esc(r.stationId)}"`;
            const btns = r.blocked ? `<span class="muted">${esc(r.blocked)}のため扱いません</span>`
              : `<button ${key} data-kind="arrive" ${can(r.arrive) ? "" : "disabled"}>場内</button>
                 <button ${key} data-kind="depart" ${can(r.depart) ? "" : "disabled"}>出発</button>
                 <button ${key} data-kind="both" class="danger" ${(can(r.arrive) || can(r.depart)) && !r.arrive.entered && !r.depart.entered ? "" : "disabled"}>両方</button>`;
            return `<tr><td><b>${esc(r.train)}</b> <span class="muted">${esc(r.direction)}</span></td>
              <td>${esc(r.station)}${r.held ? ` <span class="muted" title="抑止中は、取り消しても抑止を外すまで取り直しません">（抑止中）</span>` : ""}</td>
              <td>${r.track != null ? `${r.track}番線` : `<span class="muted">通過</span>`}</td>
              <td>${routesText(r.arrive)}${badge(r.arrive)}</td>
              <td>${routesText(r.depart)}${badge(r.depart)}</td>
              <td style="white-space:nowrap">${btns}</td></tr>`;
          }).join("")}</table></div>`;
      if (q("list").dataset.html !== html) { q("list").innerHTML = html; q("list").dataset.html = html; q("list").className = ""; }
    }

    async function retake(train, station, kind, confirmed) {
      const r = await api("POST", "/route/retake", { train, station, kind, confirmed });
      if (r.needConfirm) {
        if (!(await ask("通告は完了したか？", r.message))) { q("result").textContent = "取りやめました"; return; }
        return retake(train, station, kind, true);
      }
      q("result").textContent = r.message;
      q("result").className = r.ok ? "ok" : "ng";
    }

    el.addEventListener("input", (ev) => { if (ev.target === q("filter")) draw(); });
    el.addEventListener("click", async (ev) => {
      const b = ev.target.closest("button[data-kind]");
      if (!b || b.disabled) return;
      b.disabled = true;
      try { await retake(b.dataset.train, b.dataset.station, b.dataset.kind, false); await load(); after && (await after()); }
      catch (e) { q("result").textContent = e.message; q("result").className = "ng"; }
      finally { b.disabled = false; }
    });

    async function load() {
      try { rows = (await api("GET", "/route/retake")).rows || []; draw(); }
      catch (e) { q("list").textContent = e.message; }
    }

    return { update: load };
  }

  window.GokkoRetake = { panel };
})();
