using System.Text.Json;
using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// 信号制御盤（relaypanel.html）の FAX に届ける運転通告書（D5）。その駅あての通告（DiaNotices が発行したもの）を、盤の画面へ送る。
/// ・信号制御盤のある駅（盤の画面が relaypanel.html の駅）だけ。人間卒業モードの人はタブレットの運転通告券で受け取るので、ここでは扱わない
/// ・確認ボタンはない（FAX なので、出てくるだけ）。紙は画面の手元にためて読み返す
/// ・発行の段（DiaNotices.AutoIssue）には触らない。発行のたび（DiaNotices.Issued）に、開いている盤へ今の一覧を送り直す
///   （取消の通告が出ると前の通告の「取消」の印も変わるので、届いた1枚だけでなく、その駅の今日の一覧をまとめて送る）
/// </summary>
public static class RelayFaxEndpoints
{
    // 通告が出るたびに入れ替える合図（盤の画面の SSE が待つ）
    private static TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly object Gate = new();

    private static Task Changed { get { lock (Gate) return _changed.Task; } }

    private static void Signal()
    {
        TaskCompletionSource old;
        lock (Gate) { old = _changed; _changed = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        old.TrySetResult();
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapRelayFax(this WebApplication app)
    {
        app.Services.GetRequiredService<DiaNotices>().Issued += _ => Signal();

        var g = app.MapGroup("/api/relay");

        // その駅あての、今の運転日の運転通告書（通し番の順）。盤の画面を開いたときに読む
        g.MapGet("/{st}/fax", (string st, RelayPanels panels, DiaChangeLog log) =>
            IsPanel(panels, st) ? Results.Ok(Faxes(log, st)) : Results.NotFound(new { message = $"駅 {st} の信号制御盤はありません" }));

        // 運転通告書が出る（または取消の印が付く）たびに、その駅の今の一覧を送る（Server-Sent Events）。変わっていなければ送らない
        g.MapGet("/{st}/fax/events", async (string st, HttpContext ctx, RelayPanels panels, DiaChangeLog log) =>
        {
            if (!IsPanel(panels, st)) { ctx.Response.StatusCode = 404; return; }
            ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            var ct = ctx.RequestAborted;
            string? sent = null;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var changed = Changed;
                    var json = JsonSerializer.Serialize(Faxes(log, st), Json);
                    if (json != sent)
                    {
                        await ctx.Response.WriteAsync("data: " + json + "\n\n", ct);
                        sent = json;
                    }
                    else await ctx.Response.WriteAsync(": ping\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                    // 運転日が変わったときにも一覧を入れ替えるよう、合図がなくても1分ごとに見直す
                    await Task.WhenAny(changed, Task.Delay(TimeSpan.FromSeconds(60), ct));
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    /// <summary>FAX のある駅（信号制御盤の駅と、電子連動装置の駅）。</summary>
    public static bool IsPanel(RelayPanels panels, string st) => panels.Get(st) is { Data.Screen: "" or "denshirendo" };

    /// <summary>その駅の運転通告書の一覧。day は運転日、faxes は通告ごとの運転通告書（その駅あての1枚）。</summary>
    public static object Faxes(DiaChangeLog log, string st)
    {
        var day = DiaChangeLog.DayOf(DateTime.UtcNow);
        return new { day, station = st, faxes = log.NoticesOfDay(day, null, st).Select(n => Fax(n, st)).Where(f => f != null).ToList() };
    }

    /// <summary>通告1つの、その駅あての運転通告書（DiaNotices.View の letters のうち、その駅の1枚に、番号・発令・取消の印を添える）。</summary>
    public static object? Fax(DiaNotice n, string st)
    {
        var i = n.Stations.ToList().IndexOf(st);
        if (i < 0) return null;
        var name = n.StationNames.GetValueOrDefault(st) ?? st;
        var mine = n.Lines.Where(l => l.Stations.Contains(st)).ToList();
        return new
        {
            number = n.Number, title = n.Title, day = n.Day, gameTime = n.GameTime, issued = n.Issued, issuer = n.IssuerLabel,
            kind = n.Kind, train = n.Train, cancels = n.Cancels, cancelledBy = n.CancelledBy, cancelled = n.CancelledBy != null,
            station = st, stationName = name, to = $"{name} 殿",
            fax = $"{n.Utc.ToLocalTime():MM/dd} {Hm(n.GameTime)} {n.IssuerLabel} → {name} P.1/1",
            fields = DiaNotices.LetterFields.Select(f => new { field = f, lines = mine.Where(l => l.Field == f).Select(l => l.Letter).ToList() })
        };
    }

    private static string Hm(string gameTime) => gameTime.Length >= 5 ? gameTime[..5] : gameTime;
}
