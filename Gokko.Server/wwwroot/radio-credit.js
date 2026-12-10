// 列車無線の声（自動運転列車・自動の司令。VOICEVOX）のクレジット。
// 画面の下（data-radio-credit があればそこ）に「自動音声（VOICEVOX）」のボタンを出し、押すと全員分の「VOICEVOX:名前」を出す。
// ボタンの名前で VOICEVOX を使っていることがいつも見えるようにする。声の部品がないサーバーでは何も出さない
(async () => {
  try {
    const r = await fetch("/api/radio-voice/credits", { cache: "no-store" });
    if (!r.ok) return;
    const { credit } = await r.json();
    if (!credit) return;
    const box = document.createElement("div");
    box.className = "radio-voice-credit";
    box.style.cssText = "font-size:11px;text-align:center;margin:12px 8px 8px;line-height:1.6";
    const button = document.createElement("button");
    button.type = "button";
    button.textContent = "自動音声（VOICEVOX）";
    button.setAttribute("aria-expanded", "false");
    button.style.cssText = "font:inherit;font-size:11px;padding:3px 10px;border-radius:4px;border:1px solid currentColor;background:transparent;color:inherit;opacity:.75;cursor:pointer";
    const list = document.createElement("div");
    list.hidden = true;
    list.style.cssText = "margin-top:6px;opacity:.8";
    for (const c of credit.split("、")) {
      const line = document.createElement("div");
      line.textContent = c;
      list.appendChild(line);
    }
    button.addEventListener("click", () => {
      list.hidden = !list.hidden;
      button.setAttribute("aria-expanded", String(!list.hidden));
    });
    box.append(button, list);
    (document.querySelector("[data-radio-credit]") || document.body).appendChild(box); // 置き場所を決めている画面は、そこへ
  } catch { /* 出せなくても無線は使える */ }
})();
