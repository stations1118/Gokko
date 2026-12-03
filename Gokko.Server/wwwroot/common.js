// 画面で共通の小物（各画面の <head> か、ほかのスクリプトより先に読む）。
// ・Gokko.esc(s): HTML に差し込む文字を逃がす（& < > " '）
// ・Gokko.request(url, { method, headers, body }): JSON で送り、JSON で受ける（キャッシュしない）。{ res, json } を返す。json は読めなければ null
// ・Gokko.errorText(json, res): 断られたときの文（サーバーの message・detail。なければ「HTTP 番号」）
// ・Gokko.api(url, { method, headers, body }): request して、断られたら Error を投げる（e.status・e.json を付ける）。受けた JSON を返す
// ・Gokko.post(url, body, headers): 操作を送る。断られたら message（なければ「うまくいきませんでした」）で投げる。受けた JSON を返す
// ・Gokko.crewLogin(id, password, box): 乗務員のログイン（社員番号とパスワード。POST /api/tid/login）。
//   box はログインの欄の箱（参加の合言葉の欄を crewsession.js が足すところ）。{ ok, json } を返す（つながらなければ投げる）
// ・Gokko.crewLogout(token): ログアウトをサーバーに知らせる（つながらなくても気にしない）
(() => {
  const ESC = { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" };
  const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ESC[c]);

  async function request(url, { method = "GET", headers = {}, body } = {}) {
    const res = await fetch(url, {
      method,
      headers: { ...headers, "Content-Type": "application/json" },
      body: body ? JSON.stringify(body) : undefined,
      cache: "no-store",
    });
    let json = null;
    try { json = await res.json(); } catch (e) {}
    return { res, json };
  }

  const errorText = (json, res) => (json && (json.message || json.detail)) || ("HTTP " + res.status);

  async function api(url, options) {
    const { res, json } = await request(url, options);
    if (!res.ok) {
      const e = new Error(errorText(json, res));
      e.status = res.status; e.json = json;
      throw e;
    }
    return json;
  }

  // 操作を送る（POST。中身がなければ {} を送る）。断られたら、サーバーの message（なければ「うまくいきませんでした」）で投げる
  async function post(url, body, headers = {}) {
    const res = await fetch(url, { method: "POST", headers: { "Content-Type": "application/json", ...headers }, body: JSON.stringify(body || {}) });
    const j = await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(j.message || "うまくいきませんでした");
    return j;
  }

  async function crewLogin(id, password, box) {
    const passphrase = window.GokkoCrew && box ? GokkoCrew.passphrase(box) : "";
    const res = await fetch("/api/tid/login", { method: "POST", headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ id, password, passphrase }) });
    const json = await res.json().catch(() => ({}));
    return { ok: res.ok, json };
  }

  async function crewLogout(token) {
    if (!token) return;
    try { await fetch("/api/tid/logout", { method: "POST", headers: { "X-Crew-Token": token } }); } catch (e) {}
  }

  window.Gokko = { esc, request, errorText, api, post, crewLogin, crewLogout };
})();
