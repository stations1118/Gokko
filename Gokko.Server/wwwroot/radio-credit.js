// 列車無線の声（自動運転列車・自動の司令。VOICEVOX）のクレジットを、画面の下（data-radio-credit があればそこ）に小さく出す。声の部品がないサーバーでは何も出さない
(async () => {
  try {
    const r = await fetch("/api/radio-voice/credits", { cache: "no-store" });
    if (!r.ok) return;
    const { credit } = await r.json();
    if (!credit) return;
    const el = document.createElement("div");
    el.className = "radio-voice-credit";
    el.textContent = "自動運転列車・自動の司令の声：" + credit;
    el.style.cssText = "font-size:11px;opacity:.65;text-align:center;margin:12px 8px 8px;line-height:1.5";
    (document.querySelector("[data-radio-credit]") || document.body).appendChild(el); // 置き場所を決めている画面は、そこへ
  } catch { /* 出せなくても無線は使える */ }
})();
