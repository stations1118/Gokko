using Gokko.Common;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 車両モニターの端末の登録（MonitorDevices）。時刻を進めて確かめる（サーバーは起動しない）。--data で見る。
///  ・コードは1回限りで、2分で使えなくなる。PC で許可するまで合い札は出ない
///  ・端末は1人3台まで。外した端末・12時間を過ぎた端末は断る
///  ・別の社員番号の PC の状態は届かず、その端末を操作することもできない
///  ・コードを続けて間違えた接続は受け付けない（ほかの接続の失敗が多くても、受け付けは止めない）
///  ・自動のつなぎ直しは、ほかの PC と入れ替えない。利用者の要求なら入れ替える
///  ・画面の指定は 100ms に1回まで渡し、最後の指定は失わない
///  ・操作は、登録して参加中の端末からその端末の PC へだけ渡す。大きすぎる・多すぎる・古いものは渡さない
/// </summary>
public static class MonitorDevicesCheck
{
    public static int Run()
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try { Check(Need); }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"車両モニターの端末の登録: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static void Check(Action<bool, string> need)
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var devices = new MonitorDevices(() => now);
        bool Host(string connection, string crew, string instance = "", bool byUser = true) =>
            devices.AddHost(connection, crew, instance.Length > 0 ? instance : connection, byUser, out _);
        Host("pc1", "10000001");
        Host("pc2", "10000002");

        // コードは1回限り。許可するまで合い札は出ない
        var code = devices.CreateCode("pc1")!;
        need(devices.CreateCode("nobody") == null, "PC でない接続にコードを出した");
        var applied = devices.Apply("t1", code, "端末\u0001A\u202E" + new string('x', 40));
        need(applied.Result.Ok && applied.HostConnection == "pc1" && applied.Request != null, "申請が PC1 に届かない");
        need(applied.Request!.Name.Length == 30 && applied.Request.Name.StartsWith("端末Ax"), $"名前が整えられていない: {applied.Request.Name}");
        need(applied.Result.Number.Length == 4 && applied.Result.Number == applied.Request.Number, "確認番号が合わない");
        need(!devices.Apply("t9", code, "B").Result.Ok, "同じコードを2回使えた");
        need(devices.Devices("10000001").Count == 0, "許可する前に端末が登録された");
        need(!devices.Answer("pc2", applied.Request.Id, true).Result.Ok, "別の社員番号の PC が許可できた");
        var answered = devices.Answer("pc1", applied.Request.Id, true);
        need(answered is { Token.Length: >= 43, DeviceConnection: "t1" }, "許可しても合い札が出ない");
        need(!devices.Answer("pc1", applied.Request.Id, true).Result.Ok, "同じ申請を2回許可できた");

        // 断ると合い札は出ない
        var rejected = devices.Apply("t8", devices.CreateCode("pc1"), "C");
        var no = devices.Answer("pc1", rejected.Request!.Id, false);
        need(no is { Token: null, DeviceConnection: "t8" }, "断ったのに合い札が出た");

        // コードの失効
        var old = devices.CreateCode("pc1");
        now += MonitorDevices.CodeLifetime;
        need(!devices.Apply("t2", old, "D").Result.Ok, "2分を過ぎたコードを使えた");

        // 参加と中継
        var joined = devices.Join("t1", answered.Token);
        need(joined.Result is { Ok: true, HostOnline: true } && joined.HostConnection == "pc1", "合い札で参加できない");
        var id = devices.Devices("10000001")[0].Id;
        need(devices.Route("pc1", id) == "t1", "自分の PC の状態が届かない");
        need(devices.Route("pc2", id) == null, "別の社員番号の PC の状態が届く");
        need(!devices.Remove("pc2", id).Removed, "別の社員番号の PC が端末を外せた");
        var view = new MonitorView { Screen = "driver" };
        need(devices.View("t1", view) is { Ok: true, Host: "pc1", DelayMs: 0 }, "画面の指定が PC に届かない");
        need(!devices.View("t9", view).Ok, "登録していない接続の画面の指定を受けた");
        // 続けて指定した分は、間隔のあとに最後の1件だけを渡す
        need(devices.View("t1", new MonitorView { Screen = "a" }) is { Ok: true, Host: null, DelayMs: MonitorProtocol.ViewIntervalMs }, "早すぎる指定をすぐ渡した");
        need(devices.View("t1", new MonitorView { Screen = "last" }) is { Ok: true, Host: null, DelayMs: 0 }, "渡す予定があるのに、もう1回予定した");
        now += TimeSpan.FromMilliseconds(MonitorProtocol.ViewIntervalMs);
        need(devices.TakeView(id) is { Host: "pc1", View.Screen: "last" }, "最後の指定が失われた");
        need(devices.TakeView(id) == null, "同じ指定を2回渡した");
        var sent = 0;
        DateTime? due = null;
        for (var i = 0; i < 100; i++) // 1秒間に100回
        {
            now += TimeSpan.FromMilliseconds(10);
            if (due <= now && devices.TakeView(id) != null) { sent++; due = null; }
            var o = devices.View("t1", view);
            if (o.Host != null) sent++;
            else if (o.DelayMs > 0) due = now + TimeSpan.FromMilliseconds(o.DelayMs);
        }
        need(sent is >= 9 and <= 11, $"1秒に渡した指定の数が違う: {sent}");
        // 操作の中継
        MonitorCommand Command(string args = "{}", long? beat = null) => new() { Session = "s", Seq = 1, Beat = beat ?? devices.Ticks, Name = "depart", Args = args };
        bool Relayed(string connection, MonitorCommand command) => devices.Command(connection, command).HostConnection != null;
        need(devices.Command("t1", Command()) is { HostConnection: "pc1", Result.Ok: true } relayed && relayed.DeviceId == id, "端末の操作が PC に渡らない");
        need(!Relayed("t9", Command()) && !Relayed("t8", Command()) && !Relayed("pc2", Command()), "登録していない接続の操作を渡した");
        need(!Relayed("t1", Command(new string('x', MonitorProtocol.MaxCommandLength))), "大きすぎる引数を渡した");
        need(!Relayed("t1", Command(beat: devices.Ticks - MonitorProtocol.MaxCommandAgeMs - 1)), "古い操作を渡した");
        need(!Relayed("t1", Command(beat: devices.Ticks + 1000)), "先の時刻の操作を渡した");
        now += TimeSpan.FromSeconds(1);
        var passed = Enumerable.Range(0, MonitorProtocol.MaxCommandsPerSecond + 5).Count(_ => Relayed("t1", Command()));
        need(passed == MonitorProtocol.MaxCommandsPerSecond, $"1秒に渡した数が上限と違う: {passed}");
        now += TimeSpan.FromSeconds(1);
        need(Relayed("t1", Command()), "1秒たっても操作が渡らない");

        // 離す操作は、数の上限と経過時間に関係なく渡す
        MonitorCommand Release(long beat) => new() { Session = "s", Seq = 2, Beat = beat, Name = MonitorProtocol.ReleaseCommand, Args = "{}" };
        now += TimeSpan.FromSeconds(1);
        for (var i = 0; i < MonitorProtocol.MaxCommandsPerSecond; i++) Relayed("t1", Command());
        need(!Relayed("t1", Command()), "上限を超えた操作を渡した");
        need(Relayed("t1", Release(devices.Ticks)), "上限のあとの離す操作が渡らない");
        need(Relayed("t1", Release(devices.Ticks - MonitorProtocol.MaxCommandAgeMs - 1)) && Relayed("t1", Release(0)), "時刻の古い離す操作が渡らない");
        need(!Relayed("t9", Release(devices.Ticks)), "登録していない接続の離す操作を渡した");
        now += TimeSpan.FromSeconds(1);
        need(devices.BeatTargets().SequenceEqual(["t1"]), "時刻を送る先が参加中の端末でない");

        // ほかの社員番号の端末の操作は、その端末の PC にしか渡らない
        var other = devices.Apply("o1", devices.CreateCode("pc2"), "O");
        need(devices.Join("o1", devices.Answer("pc2", other.Request!.Id, true).Token).Result.Ok, "PC2 の端末が参加できない");
        need(devices.Command("o1", Command()).HostConnection == "pc2", "ほかの人の端末の操作が PC1 に渡る");

        var again = devices.Join("t1b", answered.Token);
        need(again.OldConnection == "t1" && devices.Route("pc1", id) == "t1b" && !devices.View("t1", view).Ok, "同じ合い札の前の接続が残る");

        // PC の入れ替えと、PC の切断
        need(!Host("pc1b", "10000001", byUser: false) && devices.HostOf("10000001") == "pc1", "自動のつなぎ直しが、ほかの PC と入れ替わった");
        need(devices.AddHost("pc1-again", "10000001", "pc1", false, out var before) && before == null, "同じ起動の PC のつなぎ直しを断った、または入れ替えを知らせた");
        need(devices.AddHost("pc1b", "10000001", "pc1b", true, out var replaced) && replaced == "pc1-again", "利用者の要求で前の PC が外れない");
        need(devices.Route("pc1", id) == null && devices.CreateCode("pc1") == null, "外れた PC が使える");
        need(devices.Disconnect("pc1b").HostLost.SequenceEqual(["t1b"]), "PC が切れたことを端末に知らせない");
        need(!devices.View("t1b", view).Ok, "PC がいないのに画面の指定を受けた");
        need(Host("pc1", "10000001", byUser: false), "PC がいないのに、自動のつなぎ直しを断った");

        // 3台まで
        for (var i = 2; i <= MonitorDevices.MaxDevices; i++)
        {
            var a = devices.Apply("m" + i, devices.CreateCode("pc1"), "M");
            need(devices.Answer("pc1", a.Request!.Id, true).Token != null, $"{i}台目を登録できない");
        }

        need(!devices.Apply("m4", devices.CreateCode("pc1"), "M").Result.Ok, "4台目を申請できた");
        need(devices.Devices("10000001").Count == MonitorDevices.MaxDevices, "台数が合わない");

        // 外した端末
        need(devices.Remove("pc1", id) is { Removed: true, DeviceConnection: "t1b" }, "端末を外せない");
        need(devices.Route("pc1", id) == null, "外した端末に状態が届く");
        need(devices.Join("t1c", answered.Token).Result is { Ok: false, Discard: true }, "外した端末が参加できた");
        need(devices.Command("t1b", new() { Session = "s", Seq = 2, Beat = devices.Ticks, Name = "depart" }).HostConnection == null, "外した端末の操作を渡した");

        // 期限切れ
        var last = devices.Apply("e1", devices.CreateCode("pc1"), "E");
        var token = devices.Answer("pc1", last.Request!.Id, true).Token;
        need(devices.Join("e1", token).Result.Ok, "期限内の端末が参加できない");
        now += MonitorDevices.TokenLifetime;
        var lastId = devices.Devices("10000001");
        need(lastId.Count == 0, "期限切れの端末が一覧に残る");
        need(!devices.Join("e2", token).Result.Ok, "期限切れの端末が参加できた");
        need(!devices.View("e1", view).Ok, "期限切れの端末の画面の指定を受けた");
        var expired = devices.Sweep();
        need(expired.Devices.Any(d => d.Connection == "e1"), "期限切れの端末の接続を知らせない");

        // 続けて間違えた接続は受け付けない
        for (var i = 0; i < MonitorDevices.MaxAttemptsPerConnection; i++) devices.Apply("x", "wrong", "X");
        need(!devices.Apply("x", devices.CreateCode("pc1"), "X").Result.Ok, "続けて間違えた接続の申請を受けた");
        need(devices.Apply("y", devices.CreateCode("pc1"), "Y").Result.Ok, "ほかの接続まで受け付けなくなった");
        // ほかの接続の失敗が多くても、申請は受ける
        for (var i = 0; i < 200; i++) devices.Apply("z" + i, "wrong", "Z");
        need(devices.Apply("w", devices.CreateCode("pc1"), "W").Result.Ok, "ほかの接続の失敗が多いと、申請を受けない");
    }
}
