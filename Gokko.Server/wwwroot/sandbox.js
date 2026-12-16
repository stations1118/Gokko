// サンドボックスサーバー（新機能を本番に載せる前に試すサーバー）の印。
// サンドボックスのときだけ、サーバーがすべての画面に差し込む（SandboxEndpoints.UseSandboxMark）。本番の画面には入らない。
// ・画面のふちを橙色で囲み、左下に「サンドボックス（機能の名前）」と、本番に戻るまでの残り時間を出す。押す操作はじゃましない
// ・タブの名前の頭にも付ける
(() => {
  let top = true;
  try { top = window.top === window.self; } catch (e) { top = false; }
  if (!top) return; // 埋め込みの小さい画面には、外側の画面の印があるので出さない

  const PREFIX = "【サンドボックス】";
  const mark = () => { if (!document.title.startsWith(PREFIX)) document.title = PREFIX + document.title; };
  mark();
  new MutationObserver(mark).observe(document.head, { childList: true, subtree: true, characterData: true });

  const frame = document.createElement("div");
  frame.id = "gokkoSandbox";
  frame.style.cssText = "position:fixed;inset:0;border:4px solid #f08c00;pointer-events:none;z-index:2147483647;box-sizing:border-box";
  const label = document.createElement("div");
  label.style.cssText = "position:absolute;bottom:0;left:0;max-width:80%;padding:3px 12px 1px 8px;border-radius:0 8px 0 0;" +
    "background:#f08c00;color:#1a1200;font:700 12px/1.5 system-ui,sans-serif;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;opacity:.92";
  label.textContent = "サンドボックス";
  frame.append(label);
  document.body.append(frame);

  let endsAt = null, title = "";
  const paint = () => {
    let text = "サンドボックス" + (title ? `（${title}）` : "");
    let soon = false;
    if (endsAt != null) {
      const min = Math.max(0, Math.ceil((endsAt - Date.now()) / 60000));
      soon = min <= 10;
      text += min >= 60 ? `　本番に戻るまで ${Math.floor(min / 60)}時間${min % 60}分` : `　本番に戻るまで ${min}分`;
    }
    label.textContent = text;
    const color = soon ? "#d6202a" : "#f08c00";
    frame.style.borderColor = label.style.background = color;
    label.style.color = soon ? "#fff" : "#1a1200";
  };
  const load = async () => {
    try {
      const j = await (await fetch("/api/sandbox", { cache: "no-store" })).json();
      title = j.title || "";
      endsAt = j.secondsLeft == null ? null : Date.now() + j.secondsLeft * 1000;
    } catch (e) { /* 切り替え中など。前の表示のまま */ }
    paint();
  };
  load();
  setInterval(load, 30000);
  setInterval(paint, 5000);
})();
