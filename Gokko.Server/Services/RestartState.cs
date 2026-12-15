using System.Text.Json;

namespace Gokko.Server.Services;

/// <summary>
/// 司令用管理画面から再起動したときに、ロープレ時刻と運転モードを自動で元に戻すための控え（Data/RestartState.json）。
/// 再起動のボタンを押したときに書き、次に起動したときに1回だけ読んで消す。止まっていた間の分も、ロープレ時刻を進めて戻す。
/// ボタンからの再起動のほか（手で止めた・落ちたなど）では書かないので、これまでどおり時刻なし・フリー運転で始まる。
/// </summary>
public sealed class RestartState
{
    public const string FileName = "RestartState.json";

    /// <summary>これより古い控えは使わない（起こし直しに失敗して、ずっとあとに起動したときなど）。</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    public DateTime SavedUtc { get; set; }
    /// <summary>控えたときのロープレ時刻（"c" の形）。設定していなければ null。</summary>
    public string? GameTime { get; set; }
    public bool Running { get; set; }
    public double Speed { get; set; } = 1;
    public bool DiaMode { get; set; }
    public bool AiTrains { get; set; }
    public bool RandomTokuhatsu { get; set; }

    public void Save(string dataDir)
    {
        var path = Path.Combine(dataDir, FileName);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// 控えを読んで消す。なければ null。古すぎる控え・読めない控えも消して null（訳を note に入れる）。
    /// 消せなければ使わない（次の起動でまた戻してしまわないように）。
    /// </summary>
    public static RestartState? Take(string dataDir, DateTime nowUtc, out string? note)
    {
        note = null;
        var path = Path.Combine(dataDir, FileName);
        if (!File.Exists(path)) return null;
        try
        {
            var text = File.ReadAllText(path);
            File.Delete(path);
            var state = JsonSerializer.Deserialize<RestartState>(text);
            if (state == null) return null;
            var age = nowUtc - state.SavedUtc;
            if (age >= TimeSpan.Zero && age <= MaxAge) return state;
            note = $"再起動の前の控えが古いので使いません（{state.SavedUtc:yyyy-MM-dd HH:mm:ss} UTC）";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            note = $"再起動の前の控えを読めませんでした: {ex.Message}";
        }
        return null;
    }

    /// <summary>今のロープレ時刻（止まっていた間の分を進めたもの。1日の中で回る）。設定していなかったら null。</summary>
    public TimeSpan? GameTimeAt(DateTime nowUtc)
    {
        if (!TimeSpan.TryParse(GameTime, System.Globalization.CultureInfo.InvariantCulture, out var t)) return null;
        if (Running) t += TimeSpan.FromTicks((long)((nowUtc - SavedUtc).Ticks * Speed));
        var ticks = t.Ticks % TimeSpan.TicksPerDay;
        return TimeSpan.FromTicks(ticks < 0 ? ticks + TimeSpan.TicksPerDay : ticks);
    }
}
