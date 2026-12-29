using System.Net.Http.Json;
using Gokko.Common;
using Microsoft.AspNetCore.SignalR.Client;

namespace Gokko.Tests;

/// <summary>
/// 車掌の防護無線を、実際のサーバーのハブ（/hub）につないで確かめる場面。発報・解除の受け付けと、配信に出る発報・受報を見る
/// （受信範囲と自動解除の条件は ProtectionCheck で見る）。
/// </summary>
public static class ConductorProtectionScenario
{
    // ダイヤにない列番を使い、自動運転の列車と重ならない早朝の側線の回路に置く
    private const string Train = "9997", Circuit = "TH65_3RT";

    public static Scenario Create() => new("車掌の防護無線", "05:00", 3, "車掌が、運転士のいる列車・いない列車で防護無線を発報・解除する",
        [new Step(0.2, "車掌・運転士・添乗をつなぎ、発報と受報を確かめる", RunAsync)]);

    private static async Task RunAsync(Driver d)
    {
        var (guardToken, driverToken, riderToken) =
            (await d.CrewTokenAsync("試験の車掌（防護）"), await d.CrewTokenAsync("試験の運転士（防護）"), await d.CrewTokenAsync("試験の添乗（防護）"));
        var guard = await User.JoinAsync(d.Url, guardToken, CrewRole.Conductor);
        await using var guardOwner = guard;

        // 運転士のいない車掌
        Need(await guard.ToggleAsync(), "運転士のいない車掌の発報が断られた");
        await guard.UntilAsync(s => s is { ProtectionRadioSending: true, ProtectionRadioReceiving: true, ProtectionKeys.Count: 1 }, "発報した車掌に、発報中と受報が届く");

        // 駅の非常停止ボタン: ホームの位置を送る車掌には専用の音、送らない（古いクライアントの）車掌には通常の警報
        StopTarget target;
        using (var http = new HttpClient())
        {
            var table = await http.GetFromJsonAsync<StopTargetTable>(d.Url + "/api/stop-targets") ?? throw new InvalidOperationException("停目の表が読めません");
            target = table.Targets.First(t => t.Station == "大道寺" && t.Track == "1");
            await d.PostAsync("station-emergency", new { station = "大道寺" });
            await guard.UntilAsync(s => s is { ProtectionKeys.Count: 2, StationEmergencyKeys: null }, "ホームの位置を送らない車掌は、通常の警報になる");
            guard.Platform = target;
            await guard.UntilAsync(s => s is { ProtectionKeys.Count: 2, StationEmergencyKeys.Count: 1 }, "ホームにかかっている車掌に、非常停止の警報音が鳴る");
            await d.PostAsync("radio/clear", new { id = "非常停止:" + guard.State!.StationEmergencyKeys![0] });
            await guard.UntilAsync(s => s is { ProtectionKeys.Count: 1, StationEmergencyKeys: null }, "復帰すると、非常停止の警報音が止まる");
        }

        // 自動運転を始めて、やめる
        guard.AutoDriving = true;
        await guard.UntilAsync(s => s.Position != null, "自動運転の車掌が在線に入る");
        Need(guard.State is { ProtectionRadioSending: true }, "自動運転を始めると発報が消えた");
        Need(await guard.ToggleAsync(), "自動運転の車掌の解除が断られた");
        await guard.UntilAsync(s => !s.ProtectionRadioSending, "自動運転の車掌が解除できる");
        Need(await guard.ToggleAsync(), "自動運転の車掌の発報が断られた");
        await guard.UntilAsync(s => s.ProtectionRadioSending, "自動運転の車掌が発報できる");
        await d.PostAsync("station-emergency", new { station = "大道寺" });
        await guard.UntilAsync(s => s is { ProtectionKeys.Count: 2, StationEmergencyKeys.Count: 1 }, "自動運転の車掌に、非常停止の警報音が1つだけ届く");
        await d.PostAsync("radio/clear", new { id = "非常停止:" + guard.State!.StationEmergencyKeys![0] });
        await guard.UntilAsync(s => s is { ProtectionKeys.Count: 1, StationEmergencyKeys: null }, "自動運転の車掌の、非常停止の警報音が止まる");
        guard.AutoDriving = false;
        await guard.UntilAsync(s => s.Position == null, "自動運転をやめた車掌が在線から外れる");
        Need(guard.State is { ProtectionRadioSending: true }, "自動運転をやめると発報が消えた");

        // 同じ列番の運転士: 受報だけが届き、運転士の発報・解除は車掌の発報を変えない
        await using var driver = await User.JoinAsync(d.Url, driverToken, CrewRole.Driver);
        await driver.UntilAsync(s => s is { ProtectionRadioReceiving: true, ProtectionRadioSending: false }, "車掌の発報が、自列車の運転士に届く");
        Need(await driver.ToggleAsync(), "運転士の発報が断られた");
        await driver.UntilAsync(s => s is { ProtectionRadioSending: true, ProtectionKeys.Count: 2 }, "運転士も発報中になる");
        Need(await guard.ToggleAsync(), "車掌の解除が断られた");
        await guard.UntilAsync(s => s is { ProtectionRadioSending: false, ProtectionRadioReceiving: true, ProtectionKeys.Count: 1 }, "車掌の解除のあとも、運転士の発報は続く");

        // 添乗は発報できない
        await using var rider = await User.JoinAsync(d.Url, riderToken, CrewRole.Rider);
        await rider.UntilAsync(s => s.ProtectionRadioReceiving, "添乗に受報が届く");
        Need(!await rider.ToggleAsync(), "添乗の発報が受け付けられた");
        Need(await driver.ToggleAsync(), "運転士の解除が断られた");
        await guard.UntilAsync(s => !s.ProtectionRadioReceiving, "発報がなくなると受報が止まる");

        // 運転士がいれば、車掌と添乗の非常停止の警報音は運転士の位置で決まる（車掌だけがホームにかかっていても、通常の警報）
        await d.PostAsync("station-emergency", new { station = "大道寺" });
        foreach (var (user, who) in new[] { (guard, "車掌"), (driver, "運転士"), (rider, "添乗") })
            await user.UntilAsync(s => s is { ProtectionRadioReceiving: true, StationEmergencyKeys: null }, $"運転士がホームにかかっていなければ、{who}は通常の警報になる");
        (guard.Platform, driver.Platform) = (null, target);
        foreach (var (user, who) in new[] { (guard, "車掌"), (driver, "運転士"), (rider, "添乗") })
            await user.UntilAsync(s => s is { ProtectionKeys.Count: 1, StationEmergencyKeys.Count: 1 }, $"運転士がホームにかかっていれば、{who}に非常停止の警報音が鳴る");
        await d.PostAsync("radio/clear", new { id = "非常停止:" + driver.State!.StationEmergencyKeys![0] });
        await guard.UntilAsync(s => !s.ProtectionRadioReceiving, "非常停止ボタンを復帰すると受報が止まる");

        // 司令・管理画面からの強制解除
        Need(await guard.ToggleAsync(), "強制解除を見るための発報が断られた");
        await guard.UntilAsync(s => s.ProtectionRadioSending, "強制解除の前に発報中になる");
        await d.PostAsync("radio/clear", new { id = guard.Id });
        await guard.UntilAsync(s => s is { ProtectionRadioSending: false, ProtectionRadioReceiving: false }, "強制解除で車掌の発報が止まる");

        // 切断で解除
        Need(await guard.ToggleAsync(), "切断を見るための発報が断られた");
        await driver.UntilAsync(s => s.ProtectionRadioReceiving, "切断の前に、車掌の発報が届く");
        await guard.DisposeAsync();
        await driver.UntilAsync(s => !s.ProtectionRadioReceiving, "車掌が切断すると発報が解除される");
        d.Log("車掌の防護無線の発報・解除・受報を確かめました");
    }

    private static void Need(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException(what);
    }

    private sealed class User : IAsyncDisposable
    {
        private readonly HubConnection _hub;
        private readonly CancellationTokenSource _stop = new();
        private Task _reports = Task.CompletedTask;
        public volatile ClientState? State;
        public volatile bool AutoDriving;
        public volatile StopTarget? Platform; // かかっているホーム（6両停目に止まっている）

        public string? Id => _hub.ConnectionId;

        private User(string url)
        {
            _hub = new HubConnectionBuilder().WithUrl(url + Protocol.HubPath).Build();
            _hub.On<ClientState>(Protocol.ReceiveState, s => State = s);
        }

        public static async Task<User> JoinAsync(string url, string token, CrewRole role)
        {
            var u = new User(url);
            await u._hub.StartAsync();
            var result = await u._hub.InvokeAsync<JoinResult>(Protocol.Join,
                new JoinRequest { ProtocolVersion = Protocol.Version, Mode = ShareMode.Shared, Role = role, CrewToken = token });
            if (!result.Ok) throw new InvalidOperationException($"参加できません: {result.Message}");
            u._reports = u.ReportAsync();
            return u;
        }

        private ClientReport Report() => new()
        {
            TrainNumber = Train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, TrackCircuits = [Circuit], AutoDriving = AutoDriving,
            PlatformStation = Platform?.Station ?? "", PlatformDir = Platform?.Dir ?? "", PlatformTrack = Platform?.Track ?? ""
        };

        private async Task ReportAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                await _hub.InvokeAsync<bool>(Protocol.Report, Report());
                await Task.Delay(100);
            }
        }

        public Task<bool> ToggleAsync() => _hub.InvokeAsync<bool>(Protocol.ToggleProtectionRadio, Report());

        public async Task UntilAsync(Func<ClientState, bool> ok, string what)
        {
            for (var i = 0; i < 100; i++)
            {
                if (State is { } s && ok(s)) return;
                await Task.Delay(100);
            }
            throw new InvalidOperationException($"{what}（10秒待っても、なりませんでした。発報 {State?.ProtectionRadioSending}・受報 {State?.ProtectionRadioReceiving}・識別子 {State?.ProtectionKeys?.Count}）");
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try { await _reports; } catch (Exception) { /* 切断の途中の報告 */ }
            await _hub.DisposeAsync();
        }
    }
}
