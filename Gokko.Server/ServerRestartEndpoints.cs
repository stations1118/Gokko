using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// サーバーの再起動（司令用管理画面の「サーバーの再起動」）。トラブルのとき、とりあえず入れ直して戻らないか試すためのもの。
/// 管理キー（X-Admin-Key）か、役職「管理者」の人のログインの合い札（X-Crew-Token）でだけ押せる（/api/crewadmin と同じ確かめ方）。
///
/// サーバーは自分で終わるだけで、起こし直すのは systemd（Restart=on-failure か always）。
/// 終わり方は普段の止め方（systemctl stop の SIGTERM）と同じ StopApplication なので、乗務員の DB・TempTrains.json・
/// DiaChanges.db・無線の記録などは、いつもどおり片づけてから終わる。systemd が起こし直すように、終了コードは 0 でない値にする。
/// 再起動の前のロープレ時刻・運転モードは控えておき、起動したときに自動で元に戻す（RestartState）。
/// systemd の下で動いていない（手元の Windows など）ときは、止めると起こし直す人がいないので、断って案内だけ返す。
/// </summary>
public static class ServerRestartEndpoints
{
    /// <summary>再起動で終わるときの終了コード（EX_TEMPFAIL）。Restart=on-failure でも起こし直してもらえるように 0 にしない。</summary>
    public const int RestartExitCode = 75;

    private static int _requested; // 二度押しで二重に止めないように

    /// <summary>systemd のサービスとして動いているか（systemd はサービスに INVOCATION_ID を渡す）。</summary>
    public static bool UnderSystemd =>
        OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INVOCATION_ID"));

    private const string NotSystemd =
        "このサーバーは systemd のサービスとして動いていないため、ここからは再起動できません（止めると起こし直す人がいません）。サーバーの窓・プロセスを閉じて、手で起動し直してください";

    public static void MapServerRestart(this WebApplication app, ServerOptions options, string dataDir)
    {
        var g = app.MapGroup("/api/crewadmin/server").AddEndpointFilter((ctx, next) => AdminEndpoints.RequireCrewAdmin(options, ctx, next));

        // 確認の画面に出すもの（参加中の人数・ここから再起動できるか）
        g.MapGet("/restart", (PlayerRegistry players) => Results.Ok(new
        {
            canRestart = UnderSystemd,
            players = players.Count,
            requested = Volatile.Read(ref _requested) != 0,
            message = UnderSystemd ? null : NotSystemd
        }));

        g.MapPost("/restart", (HttpContext http, PlayerRegistry players, CrewRoster crew, IncidentManager incidents,
            GameClock clock, CentralControl central, AiTrains ai, RandomOptions random,
            IHostApplicationLifetime lifetime, ILoggerFactory loggers) =>
        {
            var log = loggers.CreateLogger("Gokko.Server.ServerRestart");
            var who = WhoOf(http, crew);
            if (!UnderSystemd)
            {
                log.LogInformation("サーバーの再起動: {Who} が押しましたが、systemd の下で動いていないので断りました", who);
                return Results.Json(new { ok = false, message = NotSystemd }, statusCode: 409);
            }
            if (Interlocked.Exchange(ref _requested, 1) != 0)
                return Results.Ok(new { ok = true, message = "再起動はもう始まっています" });

            var count = players.Count;
            // journal（systemd のログ）に、誰がいつ再起動したかを残す。出来事の記録にも残す
            log.LogWarning("サーバーの再起動: {Who} が司令用管理画面から再起動しました（参加中 {Players} 人）。いったん終わって、systemd に起こし直してもらいます", who, count);
            incidents.Note($"サーバーの再起動: {who} が再起動しました（参加中 {count} 人）");

            // 起動し直したときに元に戻すための控え。書けなくても再起動はする（トラブルのときに押すものなので）
            var kept = true;
            try
            {
                new RestartState
                {
                    SavedUtc = DateTime.UtcNow, GameTime = clock.Now?.ToString("c"), Running = clock.IsRunning, Speed = clock.Speed,
                    DiaMode = central.DiaMode, AiTrains = ai.Enabled, RandomTokuhatsu = random.Enabled
                }.Save(dataDir);
            }
            catch (Exception ex)
            {
                kept = false;
                log.LogWarning(ex, "サーバーの再起動: ロープレ時刻と運転モードを控えられませんでした（起動し直しても元に戻りません）");
            }

            // 答えを返してから止める（すぐ止めると、押した画面に答えが届かない）
            Environment.ExitCode = RestartExitCode;
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
                lifetime.StopApplication();
            });
            return Results.Ok(new { ok = true, players = count, message = "再起動します。しばらくしてから開き直してください" + (kept ? "" : "（ロープレ時刻と運転モードは控えられなかったので、入れ直してください）") });
        });
    }

    /// <summary>起動したとき、再起動の前のロープレ時刻・運転モードに戻す（司令用管理画面から再起動したときだけ）。</summary>
    public static void RestoreAfterRestart(this WebApplication app, string dataDir)
    {
        var now = DateTime.UtcNow;
        var state = RestartState.Take(dataDir, now, out var note);
        if (note != null) app.Logger.LogWarning("{Note}", note);
        if (state == null) return;

        var s = app.Services;
        var clock = s.GetRequiredService<GameClock>();
        if (state.GameTimeAt(now) is { } t) clock.Resume(t, state.Running, state.Speed);
        s.GetRequiredService<CentralControl>().SetDiaMode(state.DiaMode);
        s.GetRequiredService<AiTrains>().SetEnabled(state.AiTrains);
        s.GetRequiredService<RandomOptions>().Enabled = state.RandomTokuhatsu;
        static string OnOff(bool on) => on ? "入" : "切";
        s.GetRequiredService<IncidentManager>().Note($"サーバーの再起動: 前の状態に戻しました（ロープレ時刻 {clock.NowText ?? "なし"}{(clock.NowText != null && !clock.IsRunning ? "・停止中" : "")}、"
            + $"{(state.DiaMode ? "ダイヤ運転" : "フリー運転")}、自動運転列車 {OnOff(state.AiTrains)}、ランダム特発 {OnOff(state.RandomTokuhatsu)}）");
    }

    private static string WhoOf(HttpContext http, CrewRoster crew)
    {
        if (crew.UserOfToken(http.Request.CrewToken()) is { } id && crew.HasRole(id, CrewRoster.AdminRole))
            return crew.NameOf(id) is { Length: > 0 } name ? $"管理者 ID:{id}（{name}）" : $"管理者 ID:{id}";
        return "管理キー";
    }
}
