using System.Diagnostics.CodeAnalysis;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 進路を自分のゲームに設定する2つ（<see cref="RouteApplier"/>・<see cref="OtherRouteApplier"/>）で同じ所。
/// ・ゲームに進路を送れる状態かと、ゲームにいまある進路
/// ・出発信号機の列選に出す文字
/// ・進路を1つずつ消す（在線共有モードをやめるとき・終了時）
/// </summary>
internal static class RouteSync
{
    /// <summary>届かなかったときに送り直すまでの間。</summary>
    public static readonly TimeSpan Resend = TimeSpan.FromSeconds(3);

    /// <summary>
    /// ゲームに進路を送れるとき（サーバーの状態があり、ゲームとつながっていて、運転画面にいる）、ゲームの状態と、ゲームにいまある進路（連動装置・進路名）を返す。
    /// </summary>
    public static bool TryRead(GameLink link, [NotNullWhen(true)] ClientState? state, out GameState game, out HashSet<(string Interlock, string Route)> present)
    {
        var latest = link.Latest;
        if (state == null || !link.IsConnected || latest is not { InGame: true } || latest.Routes == null)
        {
            game = null!;
            present = null!;
            return false;
        }

        game = latest;
        present = latest.Routes.Select(r => (r.Interlock, r.Route)).ToHashSet();
        return true;
    }

    /// <summary>
    /// 列選に出す文字: サーバーが入れた文字があればそれ。なく、種別を出す進路なら、自分のゲームの種別から作る。
    /// </summary>
    public static string Indicator(RouteCommand r, GameState game) =>
        r.Indicator.Length > 0 ? r.Indicator : r.UseTrainType ? RouteApplier.TrainTypeIndicator(game.TrainClass) : r.Indicator;

    /// <summary>進路を1つずつ消す（ゲームが続けて受け付けられるよう 100ms あける）。送れなければそこでやめ、false を返す。</summary>
    public static async Task<bool> DeleteEachAsync(GameLink link, IEnumerable<(string Interlock, string Route)> routes)
    {
        foreach (var (interlock, route) in routes)
        {
            try
            {
                await link.SendCommandAsync("DeleteRoute2", [interlock, route]);
                await Task.Delay(100);
            }
            catch
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>送った時刻を覚え、<see cref="RouteSync.Resend"/> がたつまでは送り直さないための記録。</summary>
internal sealed class ResendTimer<TKey> where TKey : notnull
{
    private readonly Dictionary<TKey, DateTime> _sentAt = new();

    /// <summary>送ってから、まだ送り直す時間になっていない。</summary>
    public bool Waiting(TKey key, DateTime now) => _sentAt.TryGetValue(key, out var at) && now - at < RouteSync.Resend;

    public void Mark(TKey key, DateTime now) => _sentAt[key] = now;

    public void Forget(TKey key) => _sentAt.Remove(key);

    /// <summary>当てはまるものの記録を捨てる。</summary>
    public void ForgetWhere(Func<TKey, bool> drop)
    {
        foreach (var key in _sentAt.Keys.Where(drop).ToList()) _sentAt.Remove(key);
    }

    public void Clear() => _sentAt.Clear();
}
