// 画面で共通の小物（各画面の <head> か、ほかのスクリプトより先に読む）。
// ・Gokko.esc(s): HTML に差し込む文字を逃がす（& < > " '）
// ・Gokko.climate(el, c): 気温と天候を出す（c は /api/clock の答え）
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

  // 気温と天候（/api/clock の答え c）を el に出す。都道府県の気温のときは、出典へのリンクにする（Open-Meteo の利用条件）
  function climate(el, c) {
    const temp = c && c.outside != null ? `気温 ${c.outside.toFixed(1)}℃` : "", place = (c && c.place) || "", weather = (c && c.weather) || "";
    const key = [temp, place, weather].join("/");
    if (el.dataset.climate === key) return;
    el.dataset.climate = key;
    el.replaceChildren();
    if (temp && place) {
      const a = document.createElement("a");
      Object.assign(a, { href: "https://open-meteo.com/", target: "_blank", rel: "noopener", textContent: temp, title: `${place}の気温（Weather data by Open-Meteo.com）` });
      a.style.color = "inherit";
      el.append(a);
    } else el.append(temp);
    if (weather) el.append(` ${weather}`);
  }

  window.Gokko = { climate, esc, request, errorText, api, post, crewLogin, crewLogout };
})();
