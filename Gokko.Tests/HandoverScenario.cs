using Gokko.Common;
using Microsoft.AspNetCore.SignalR.Client;

namespace Gokko.Tests;

/// <summary>
/// 駅での交代を、実際のサーバーのハブ（/hub）につないで確かめる場面。参加・報告・交代ボタン・追従のつなぎ直し・元の役への戻りを見る
/// （成立の条件と、進路の引き継ぎは HandoverDeskCheck で見る）。
/// </summary>
public static class HandoverScenario
{
    // ダイヤにない列番を使い、自動運転の列車と重ならない早朝の側線の回路に置く
    private const string Train = "9998", Circuit = "TH65_3RT";

    public static Scenario Create() => new("乗務員の交代", "05:00", 3, "2人の運転士がつなぎ、交代ボタンで交代する",
        [new Step(0.2, "運転士2人をつなぎ、双方が交代ボタンを押して、追従とつなぎ直しを確かめる", RunAsync)]);

    private static async Task RunAsync(Driver d)
    {
        var (oldToken, newToken) = (await d.CrewTokenAsync("試験の運転士（前）"), await d.CrewTokenAsync("試験の運転士（後）"));
        await using var old = await User.JoinAsync(d.Url, oldToken);
        await old.UntilAsync(s => s.Handover == null, "前の運転士に配信が届く");
        await using var next = await User.JoinAsync(d.Url, newToken);
        await next.UntilAsync(s => s.Handover is { WatchTrain: Train, Partner.Length: > 0 }, "交代を待つ運転士に、相手が出る");
        await old.UntilAsync(s => s.Handover is { Partner.Length: > 0 }, "前の運転士に、相手が出る");

        await old.PressAsync(true);
        await next.UntilAsync(s => s.Handover is { PartnerPressed: true, Completed: false }, "片方だけ押した状態が、相手に出る");
        await next.PressAsync(true);
        await next.UntilAsync(s => s.Handover is { Completed: true, WatchTrain: null }, "交代した運転士に、成立が届く");
        await old.UntilAsync(s => s.Handover is { FollowTrain: Train }, "前の運転士が追従になる");
        if (!old.Connected || !next.Connected) throw new InvalidOperationException("交代で接続が切れました");

        // 追従している間につなぎ直しても、追従の続きになる
        await using (var again = await User.JoinAsync(d.Url, oldToken, followTrain: Train))
        {
            await again.UntilAsync(s => s.Handover is { FollowTrain: Train }, "つなぎ直した人が追従の続きになる");
            await Task.Delay(1500);
            if (again.State?.Handover is not { FollowTrain: Train }) throw new InvalidOperationException("つなぎ直した人の追従が続きません");
        }

        // 運転画面を出ると、運転士に戻って、次の乗務を始められる
        old.InGame = false;
        await old.UntilAsync(s => s.Handover == null, "運転画面を出た人の追従が終わる");
        old.InGame = true;
        await old.UntilAsync(s => s.RouteMessage?.Contains("交代前") == true, "次に始めたとき、運転士として扱われる");
        d.Log("交代・追従・つなぎ直し・元の役への戻りを確かめました");
    }

    private sealed class User : IAsyncDisposable
    {
        private readonly HubConnection _hub;
        private readonly CancellationTokenSource _stop = new();
        private Task _reports = Task.CompletedTask;
        private volatile bool _refused;
        public volatile ClientState? State;
        public volatile bool InGame = true;

        public bool Connected => _hub.State == HubConnectionState.Connected && !_refused;

        private User(string url)
        {
            _hub = new HubConnectionBuilder().WithUrl(url + Protocol.HubPath).Build();
            _hub.On<ClientState>(Protocol.ReceiveState, s => State = s);
        }

        public static async Task<User> JoinAsync(string url, string token, string? followTrain = null)
        {
            var u = new User(url);
            await u._hub.StartAsync();
            var result = await u._hub.InvokeAsync<JoinResult>(Protocol.Join, new JoinRequest
            {
                ProtocolVersion = Protocol.Version, Mode = ShareMode.Shared, Role = CrewRole.Driver, CrewToken = token, FollowTrain = followTrain
            });
            if (!result.Ok) throw new InvalidOperationException($"参加できません: {result.Message}");
            u._reports = u.ReportAsync();
            return u;
        }

        private async Task ReportAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                var inGame = InGame;
                // false は「参加者ではない」（実際のクライアントは、つなぎ直してしまう）
                if (!await _hub.InvokeAsync<bool>(Protocol.Report, new ClientReport
                    {
                        TrainNumber = Train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = inGame, TrackCircuits = inGame ? [Circuit] : [],
                        PlatformStation = "駅", StopRemaining = 0, BrakeOn = true, HandoverTalk = true
                    })) _refused = true;
                await Task.Delay(100);
            }
        }

        public Task PressAsync(bool on) => _hub.InvokeAsync<string>(Protocol.PressHandover, on);

        public async Task UntilAsync(Func<ClientState, bool> ok, string what)
        {
            for (var i = 0; i < 100; i++)
            {
                if (State is { } s && ok(s)) return;
                await Task.Delay(100);
            }
            throw new InvalidOperationException($"{what}（10秒待っても、なりませんでした。交代の状態 {System.Text.Json.JsonSerializer.Serialize(State?.Handover)}・お知らせ「{State?.RouteMessage}」）");
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try { await _reports; } catch (Exception) { /* 切断の途中の報告 */ }
            await _hub.DisposeAsync();
        }
    }
}
