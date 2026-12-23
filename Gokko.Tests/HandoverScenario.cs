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

    public static Scenario Create() => new("乗務員の交代", "05:00", 3, "運転士2人と車掌2人がつなぎ、交代ボタンで交代する",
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
        // 車掌どうし: 交代した運転士の列車で交代し、前の車掌が追従して、つなぎ直しても続き、車掌に戻る
        var (guardToken, guard2Token) = (await d.CrewTokenAsync("試験の車掌（前）"), await d.CrewTokenAsync("試験の車掌（後）"));
        old.InGame = false;
        await using var guard = await User.JoinAsync(d.Url, guardToken, role: CrewRole.Conductor);
        await guard.RideAsync(next);
        await using var guard2 = await User.JoinAsync(d.Url, guard2Token, role: CrewRole.Conductor);
        await guard2.UntilAsync(s => s.Handover is { WatchTrain: Train, Partner.Length: > 0 }, "交代を待つ車掌に、相手が出る");
        await guard.PressAsync(true);
        await guard2.PressAsync(true);
        await guard2.UntilAsync(s => s.Handover is { Completed: true, WatchTrain: null }, "交代した車掌に、成立が届く");
        await guard.UntilAsync(s => s.Handover is { FollowTrain: Train }, "前の車掌が追従になる");
        await guard.RejoinCrewAsync(CrewRole.Rider); // 実際のクライアントと同じに、添乗・車掌として入り直す
        await guard2.RejoinCrewAsync(CrewRole.Conductor);
        await using (var again = await User.JoinAsync(d.Url, guardToken, followTrain: Train, role: CrewRole.Conductor))
            await again.UntilAsync(s => s.Handover is { FollowTrain: Train }, "つなぎ直した車掌が追従の続きになる");
        guard.InGame = false;
        await guard.UntilAsync(s => s.Handover == null, "運転画面を出た車掌の追従が終わる");
        guard2.InGame = false;
        guard.InGame = true;
        await Task.Delay(1500);
        if (!guard.Connected || !guard2.Connected || !next.Connected) throw new InvalidOperationException("車掌の交代で接続が切れました");
        d.Log("運転士と車掌の交代・追従・つなぎ直し・元の役への戻りを確かめました");
    }

    private sealed class User : IAsyncDisposable
    {
        private readonly HubConnection _hub;
        private readonly string _url, _token;
        private HubConnection? _crew;
        private readonly CancellationTokenSource _stop = new();
        private Task _reports = Task.CompletedTask;
        private volatile bool _refused;
        public volatile ClientState? State;
        public volatile bool InGame = true;

        public bool Connected => _hub.State == HubConnectionState.Connected && !_refused;

        private User(string url, string token)
        {
            (_url, _token) = (url, token);
            _hub = new HubConnectionBuilder().WithUrl(url + Protocol.HubPath).Build();
            _hub.On<ClientState>(Protocol.ReceiveState, s => State = s);
        }

        public static async Task<User> JoinAsync(string url, string token, string? followTrain = null, CrewRole role = CrewRole.Driver)
        {
            var u = new User(url, token);
            await u._hub.StartAsync();
            var result = await u._hub.InvokeAsync<JoinResult>(Protocol.Join, new JoinRequest
            {
                ProtocolVersion = Protocol.Version, Mode = ShareMode.Shared, Role = role, CrewToken = token, FollowTrain = followTrain
            });
            if (!result.Ok) throw new InvalidOperationException($"参加できません: {result.Message}");
            u._reports = u.ReportAsync();
            return u;
        }

        /// <summary>車掌として /crew に入り、運転士の許可を受けて乗務する。</summary>
        public async Task RideAsync(User driver)
        {
            var asked = new TaskCompletionSource<ConductorRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            driver._crew = await driver.CrewAsync(CrewRole.Driver, hub => hub.On<ConductorRequest>(CrewProtocol.ReceiveConductorRequest, r => asked.TrySetResult(r)));
            _crew = await CrewAsync(CrewRole.Conductor, _ => { });
            var request = await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await driver._crew.InvokeAsync(CrewProtocol.AnswerConductor, new ConductorAnswer { RequestId = request.RequestId, Accept = true });
        }

        /// <summary>/crew に入り直す。断られたら例外。</summary>
        public async Task RejoinCrewAsync(CrewRole role)
        {
            _crew ??= await CrewAsync(null, _ => { });
            if (await JoinCrewAsync(_crew, role) is { } why) throw new InvalidOperationException($"{role} として /crew に入れません: {why}");
        }

        private async Task<string?> JoinCrewAsync(HubConnection hub, CrewRole role) => await hub.InvokeAsync<JoinResult>(CrewProtocol.Join,
            new CrewJoinRequest { ProtocolVersion = Protocol.Version, Role = role, TrainNumber = Train, CrewToken = _token, AllowConductor = true }) is { Ok: false } refused ? refused.Message : null;

        private async Task<HubConnection> CrewAsync(CrewRole? role, Action<HubConnection> setup)
        {
            var hub = new HubConnectionBuilder().WithUrl(_url + CrewProtocol.HubPath).Build();
            setup(hub);
            await hub.StartAsync();
            if (role is { } r && await JoinCrewAsync(hub, r) is { } why) throw new InvalidOperationException($"{role} として /crew に入れません: {why}");
            return hub;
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
            if (_crew != null) await _crew.DisposeAsync();
        }
    }
}
