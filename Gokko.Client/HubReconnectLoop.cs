using Microsoft.AspNetCore.SignalR.Client;

namespace Gokko.Client;

/// <summary>
/// SignalR の接続を、切れたら3秒おきにつなぎ直す輪（配信の <see cref="ServerLink"/>・乗務の中継の <see cref="CrewLink"/>）。
/// 1回ごとに新しい接続を作り、受け取るものを登録し、つないで、つながっている間の処理を待つ。切れたら後片づけをして破棄する。
/// </summary>
internal static class HubReconnectLoop
{
    private const int RetryMs = 3000;

    /// <param name="url">接続先</param>
    /// <param name="register">受け取るもの（On・Closed のほか）を登録する</param>
    /// <param name="connected">
    /// つないだあとの処理。2つめの引数は「切れるか、やめるまで」終わらない Task。
    /// false を返すと、つなぎ直さずにやめる（参加を断られたとき）
    /// </param>
    /// <param name="failed">つなげなかった・つながっている間に失敗した（やめたときは呼ばない）</param>
    /// <param name="ended">1回の接続の終わり（破棄の前。つなげなかったときも呼ぶ）</param>
    /// <param name="attempting">つなぐ前</param>
    /// <param name="waiting">つなぎ直すまで待つ前</param>
    public static async Task RunAsync(string url, CancellationToken ct,
        Action<HubConnection> register,
        Func<HubConnection, Task, Task<bool>> connected,
        Action failed,
        Action ended,
        Action? attempting = null,
        Action? waiting = null)
    {
        while (!ct.IsCancellationRequested)
        {
            attempting?.Invoke();
            var conn = new HubConnectionBuilder().WithUrl(url).Build();
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            conn.Closed += _ =>
            {
                closed.TrySetResult();
                return Task.CompletedTask;
            };
            register(conn);

            var again = true;
            try
            {
                await conn.StartAsync(ct);
                again = await connected(conn, Task.WhenAny(closed.Task, Task.Delay(Timeout.Infinite, ct)));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 切断ボタン
            }
            catch (Exception)
            {
                failed();
            }
            finally
            {
                ended();
                try
                {
                    await conn.DisposeAsync();
                }
                catch
                {
                    // 破棄中のエラーは無視する
                }
            }

            if (!again || ct.IsCancellationRequested) break;
            waiting?.Invoke();
            try
            {
                await Task.Delay(RetryMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
