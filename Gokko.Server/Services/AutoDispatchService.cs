namespace Gokko.Server.Services;

/// <summary>
/// 運転整理の案の点数の重みと、計算の仕方（appsettings の Gokko:AutoDispatch）。
/// 重みはユーザーの答え（何の遅れを数えるか・ユーザーの列車の重みなど）が来たら差し替える。いまは仮の値
/// </summary>
public sealed class AutoDispatchOptions
{
    public const string MeasureStops = "停車駅の着", MeasureTerminal = "終着の着";

    /// <summary>案を計算するか。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>計算する間隔（実時間の秒）。</summary>
    public int IntervalSeconds { get; set; } = 120;

    /// <summary>何の遅れを数えるか: 「停車駅の着」（停車駅ごとの着の遅れの合計）か「終着の着」。</summary>
    public string Measure { get; set; } = MeasureStops;

    /// <summary>ユーザー（人が運転する）列車の遅れの重み。自動運転列車は 1。</summary>
    public double UserTrainWeight { get; set; } = 2;

    /// <summary>折返（後運用）の遅れも数えるか。終点に遅れて着いて、折り返して走る列車が遅れて出る分を数える。</summary>
    public bool CountTurnback { get; set; } = true;

    /// <summary>折り返しの最短の時間（ロープレ秒）。終点に着いてから、これより早くは後運用の列車として出られないとみる。</summary>
    public double TurnbackMinSeconds { get; set; } = 180;

    /// <summary>案にする下限（重みつきの遅れの合計が、これ以上縮むときだけ。秒）。</summary>
    public double MinGainSeconds { get; set; } = 120;

    /// <summary>1本の遅れが増えてよい上限（秒）。null なら上限なし。</summary>
    public double? MaxAddedDelaySeconds { get; set; }

    /// <summary>整理を1つ足すときの下限（これより縮まなければ、それ以上足さない。秒）。</summary>
    public double MinStepGainSeconds { get; set; } = 20;

    /// <summary>整理を重ねる数の上限（一番よい1つを仮に入れて、もう一度探す回数）。</summary>
    public int MaxRounds { get; set; } = 3;

    /// <summary>候補にする遅れ（かかわる列車のどちらかが、この先これ以上遅れる見込みのときだけ。秒）。</summary>
    public double MinDelaySeconds { get; set; } = 60;

    /// <summary>候補にする先の範囲（かかわる駅に、ロープレ時刻でこれ以内に着く・出る。分）。</summary>
    public double HorizonMinutes { get; set; } = 45;

    /// <summary>1か所（単線区間・駅と向き）で入れ替えを試す、先頭からの組の数。</summary>
    public int MaxPairsPerPlace { get; set; } = 3;

    /// <summary>1回に試す候補の数の上限。</summary>
    public int MaxCandidates { get; set; } = 60;

    /// <summary>使っていない（前は1回のロックで試算を重ねる時間の上限。いまは1回のロックで試算1つ）。appsettings に書いてあっても読めるように残す。</summary>
    [Obsolete("1回のロックで試算1つにしたので使わない")]
    public double LockBudgetMs { get; set; } = 40;
}

/// <summary>運転整理の案を、決めた間隔で裏で計算する（RouteEngine.SearchSuggestionAsync）。案を出すだけで、何も動かさない。</summary>
public sealed class AutoDispatchService(RouteEngine engine, ServerOptions options, ILogger<AutoDispatchService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var o = options.AutoDispatch;
        if (!o.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(30, o.IntervalSeconds)));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try { await engine.SearchSuggestionAsync(o, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogWarning(ex, "運転整理の案の計算に失敗しました"); }
        }
    }
}
