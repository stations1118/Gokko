// 司令用管理画面の「運転通告券の受領」（D4）。その運転日の列車あての通告（運転通告券）と、タブレットで［受領］を押した人・時刻を出す（/api/dia/dia-notice-receipts）。
// 見るだけ。受領していない券は赤い「未受領」、取り消された券は「取消」の印。自動運転列車あての券は、サーバーが受領にしたもの（灰色の「自動運転列車（自動）」）
(() => {
  const el = document.getElementById("ticketReceipts");
  if (!el) return;
  const esc = Gokko.esc;
  const crewToken = GokkoCrew.token();
  const savedKey = () => { try { return localStorage.getItem("gokkoDiaKey") || ""; } catch (e) { return ""; } };
  let lastHtml = "";
  async function load() {
    if (!savedKey() && !crewToken) return;
    const { res, json } = await Gokko.request("/api/dia/dia-notice-receipts", {
      headers: { "X-Dia-Key": savedKey(), ...(crewToken ? { "X-Crew-Token": crewToken } : {}) },
    }).catch(() => ({ res: { ok: false } }));
    if (!res.ok || !json) return; // 読めないときは、上の接続の表示に任せる
    const t = json.tickets || [];
    const html = t.length === 0 ? `<div class="muted">今日の運転通告券はありません</div>`
      : `<table class="ft">${GokkoDia.cols(132, 72, 56, 0, 170)}<tr class="muted"><td>通告番号</td><td>列車</td><td>発令</td><td>本文</td><td>受領</td></tr>${t.map((n) => `
          <tr${n.cancelled ? ` style="opacity:.6"` : ""}><td style="white-space:nowrap">${esc(n.title)}</td><td><b>${esc(n.train)}</b></td><td>${esc(n.gameTime)}</td>
            <td class="wrap"${n.cancelled ? ` style="text-decoration:line-through"` : ""}>${n.lines.map(esc).join("<br>")}</td>
            <td class="wrap">${[
              ...(n.cancelled ? [`<span class="muted">取消（第 ${esc(n.cancelledBy)} 号）</span>`] : []),
              ...n.receipts.map((r) => r.auto
                ? `<span class="muted" title="自動運転列車あての券は、サーバーが受領にします">受領 ${esc(r.gameTime)} ${esc(r.name)}</span>`
                : `<span class="ok">受領 ${esc(r.gameTime)}</span> ${esc(r.name)}`),
              ...(!n.cancelled && !n.receipts.length ? [`<b class="ng">未受領</b>`] : [])].join("<br>")}</td></tr>`).join("")}</table>`;
    if (html !== lastHtml) { el.innerHTML = html; lastHtml = html; }
  }
  document.getElementById("saveKey").addEventListener("click", () => load());
  load();
  setInterval(load, 5000);
})();
