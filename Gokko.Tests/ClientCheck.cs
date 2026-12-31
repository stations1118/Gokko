using Gokko.Client;
using Gokko.Common;
using TrainCrew;

namespace Gokko.Tests;

/// <summary>
/// クライアントの自動運転の決まり。Gokko.Client の AutoDriver.cs・StopDistance.cs をそのまま取り込み、ゲームの値を作って動かす
/// （TRAIN CREW の部品 TrainCrewInput.dll は、列車の状態を入れる型として使うだけ。ゲームは呼ばない）。ゲームもサーバーも要らない（1秒かからない）。
/// --data と、既定の走らせる試験の初めに見る。
///
/// 決まり:
/// ・入れたときにどの駅で発車を待っているか（StopDistance.StoppedAt）: ゲームの「次の駅」は、ゲームの残りで見る
/// ・引上線から出る始発（1667。新野崎5番線 → 入換 → 4番線の停目に止まる → 新井川へ）を、入れてから4番線の停目に止まるまで通して走らせる。
///   新野崎の停目（359m）に止まること。新井川を目指して4番線の停目を過ぎない（本番 2026-11-28: 5番線を出た時点で「新井川」を目指していて、
///   4番線の停目を 52m 過ぎた）。停車駅の一覧に引上線の停目がある・ない・通過、自動運転を入換の進路が開く前に入れる・開いたあとに入れる、
///   の組み合わせで見る
/// ・駅間の走り（止まっている駅からブザーで発車して、次の駅に止まるまで）
///   - 速度制限のパターン（P）が制限の手前から曲線を抜けるまで出ていて、停目の手前で「停P」になっても（新野崎→江ノ原の実走記録）、力行と惰行を繰り返さない
///   - 着時刻に何時間もの余裕がある（ゲームの時計と違う列番のシナリオの時刻）・分からないときも、制限速度いっぱいまで力行する
///   - 理由の分からない P では力行しない。「停P」では停止信号を越えない。「接近」では B5
/// ・運転停車の発車: ダイヤ運転中はサーバーの発車時刻（シナリオの時刻は見ない）。時刻がなければブザーでだけ出る。ほかはシナリオの時刻
/// </summary>
public static class ClientCheck
{
    public static int Run()
    {
        var bad = new List<string>();
        void Expect(bool ok, string what) { if (!ok) bad.Add(what); }

        // パンタグラフの位置: 形式と両数で引く。編成番号が同じ号車の連続を1編成とし、引けなければ中央
        {
            static (string?, string?, bool, bool) Car(string? set, string model, bool has = true, bool cab = false) => (set, model, has, cab);
            static string At(PantoMark?[] marks) => string.Join(",", marks.Select(m => m is { } p ? p.At + (p.Diamond ? "◇" : "") : "-"));
            var joined = Pantograph.Marks([Car("A", "4800形"), Car("A", "4800形"), Car("B", "5300"), Car("B", "5300"), Car("B", "5300", false), Car("B", "5300")]);
            Expect(At(joined) == "both◇,center◇,center,both,-,center", $"パンタグラフ: 連結は編成ごとに引く（{At(joined)}）");
            var noSet = Pantograph.Marks([Car(null, "5600形"), Car(null, "5600形")]);
            Expect(At(noSet) == "both,center", $"パンタグラフ: 編成番号がなければ列車全体で引く（{At(noSet)}）");
            // 編成番号がないとき: 運転台の並びで分ける。P はパンタグラフあり、T はなし、C は運転台あり
            string Joined(params string[] cars) => At(Pantograph.Marks(cars.Select(c => Car(null, c.Split(' ')[0], c.Contains('P'), c.Contains('C'))).ToList()));
            var two53 = At(Pantograph.Marks([Car("A", "5300"), Car("A", "5300", false), Car("B", "5320"), Car("B", "5320", false), Car("B", "5320", false), Car("B", "5320")]));
            Expect(two53 == "both,-,right,-,-,left", $"パンタグラフ: 5300 の2両は1号車に左右の2基（{two53}）");
            var noSetTwoFour = Joined("5300 PC", "5300 TC", "5320 PC", "5320 T", "5320 T", "5320 PC");
            Expect(noSetTwoFour == "both,-,right,-,-,left", $"パンタグラフ: 編成番号がなくても、違う形式の連結を分ける（{noSetTwoFour}）");
            var noSetTwos = Joined("5300 PC", "5300 TC", "4300 PC", "4300 TC", "4600 PC", "4600 TC");
            Expect(noSetTwos == "both,-,both,-,both◇,-", $"パンタグラフ: 2両3本を分け、4600 だけ菱形（{noSetTwos}）");
            var four43 = Joined("4300 TC", "4300 P", "4300 T", "4300 TC");
            var four46 = Joined("4600 TC", "4600 P", "4600 T", "4600 TC");
            Expect(four43 == "-,both,-,-" && four46 == "-,both◇,-,-", $"パンタグラフ: 4300・4600 の4両は2号車（{four43}／{four46}）");
            var sameModel = Joined("5300 PC", "5300 TC", "5300 PC", "5300 TC");
            Expect(sameModel == "both,-,both,-", $"パンタグラフ: 同じ形式の2両どうしを分ける（{sameModel}）");
            var sameFourTwo = Joined("5300 TC", "5300 P", "5300 T", "5300 TC", "5300 PC", "5300 TC");
            Expect(sameFourTwo == "-,both,-,-,both,-", $"パンタグラフ: 同じ形式の4両と2両を分ける（{sameFourTwo}）");
            var innerCab = Joined("5300 TC", "5300 PC", "5300 TC", "5300 TC");
            Expect(innerCab == "-,both,-,-", $"パンタグラフ: 途中に運転台があっても、一覧の4両と一致すれば分けない（{innerCab}）");
            var unpaired = Joined("5300 PC", "5300 TC", "5320 P", "5320 T", "5320 T", "5320 PC");
            Expect(unpaired == "center,-,center,-,-,center", $"パンタグラフ: 編成の並びとして読めなければ分けない（{unpaired}）");
            var unknown = Pantograph.Marks([Car(null, "9999形"), Car(null, "9999形", false)]);
            Expect(At(unknown) == "center,-", $"パンタグラフ: 一覧になければ中央（{At(unknown)}）");
            var suffix = Pantograph.Marks([Car("A", "3300V"), Car("A", "3300V", false), Car("A", "3300V")]);
            Expect(At(suffix) == "left◇,-,left◇", $"パンタグラフ: 接尾辞の付いた形式も一覧で引く（{At(suffix)}）");
            var mixed = Pantograph.Marks([Car("A", "3300V"), Car("A", "3300", false), Car("A", "3300W")]);
            Expect(At(mixed) == "left◇,-,left◇", $"パンタグラフ: 接尾辞だけの違いは同じ形式とみる（{At(mixed)}）");
            string Six(string model) => At(Pantograph.Marks(Enumerable.Range(1, 6).Select(n => Car("A", model, n is 1 or 3 or 6)).ToList()));
            Expect(Six("4000") == "right◇,-,left◇,-,-,left◇", $"パンタグラフ: 4000（{Six("4000")}）");
            foreach (var r in new[] { "4000R", "4000RV" })
                Expect(Six(r) == "right,-,left,-,-,left", $"パンタグラフ: {r} は 4000 と混ざらない（{Six(r)}）");
            var longer = Pantograph.Marks([Car("A", "33001"), Car("A", "33001"), Car("A", "33001")]);
            Expect(At(longer) == "center,center,center", $"パンタグラフ: 桁の多い形式は別の形式とみる（{At(longer)}）");
        }

        Expect(!StopDistance.StoppedAt("新野崎", 0, 0.07, "新野崎", 359.29), "引上線にいる（ゲームの残り 359m）のに、新野崎に止まっていることにしない");
        Expect(StopDistance.StoppedAt("新野崎", 359.36, 359.15, "新野崎", 0.21), "新野崎の停目に止まっていれば（ゲームの残り 0.2m）、新野崎に止まっている");
        Expect(StopDistance.StoppedAt("新野崎", 359.36, 359.15, "新井川", 1154), "ゲームの次の駅でない駅は、一覧の位置で見る（残り 0.2m なら止まっている）");
        Expect(!StopDistance.StoppedAt("新井川", 1513, 359.15, "新野崎", 0.21), "先の駅（新井川）には止まっていない");


        // 過走して止まり、後退して停目へ戻って止まったら、同じ駅に止まったことにする（次の駅へ進んだままにしない）
        {
            var stns = new List<GameStop> { new("西赤山", "西赤山駅上り", true, 1000), new("赤山町", "赤山町駅1番上り", true, 3000) };
            var sdb = new StopDistance(null);
            StopDistanceResult At(double traveled, double v) => sdb.Update(new StopDistanceInput(traveled, v, 6, stns, [], []));
            Expect(At(990, 20).Station == "西赤山", "西赤山へ向かっている");
            Expect(At(1007, 0).Remaining < -6, "7m 過走して止まった（残りは負）");
            var back = At(1000.2, 0);
            Expect(back.Station == "西赤山" && Math.Abs(back.Remaining) < 1, $"後退して停目で止まったら西赤山に止まったことになる（{back.Station} {back.Remaining:0.0}m）");
            Expect(At(1030, 30).Station == "赤山町", "走り出したら次の駅へ");
        }
        // 50m を超えて過走して止まり（次の駅へ進んだあと）、後退して停目へ戻っても同じ
        {
            var stns = new List<GameStop> { new("西赤山", "西赤山駅上り", true, 1000), new("赤山町", "赤山町駅1番上り", true, 3000) };
            var sdb = new StopDistance(null);
            StopDistanceResult At(double traveled, double v) => sdb.Update(new StopDistanceInput(traveled, v, 6, stns, [], []));
            At(990, 20);
            Expect(At(1060, 0).Station == "赤山町", "60m 過走して止まれば次の駅へ進んでいる");
            Expect(At(1030, 3).Station == "赤山町", "後退中");
            var back = At(1000.5, 0);
            Expect(back.Station == "西赤山" && Math.Abs(back.Remaining) < 1, $"60m 過走から後退して停目で止まれば西赤山（{back.Station} {back.Remaining:0.0}m）");
        }

        // 自動車掌: 2m を超えて過走したら任せ、後退して停目の 2m 以内に止まれば（走行とみなす速度に達しなくても）開ける
        {
            var ac = new AutoConductor();
            var pressed = new List<string>();
            ac.Press = pressed.Add;
            long now = 0;
            void Step(float speed, double? remaining, string stopKey = "西赤山|西赤山駅上り")
            {
                var within = remaining is { } r ? (bool?)(r <= 2 && -r <= 2) : null;
                ac.Step(new AutoConductorInput(true, speed, true, TimeSpan.FromHours(23), stopKey, "西赤山", "停車", null, false, "Left", within, true, remaining), now);
                now += 100;
            }
            for (var i = 0; i < 20; i++) Step(30, 100 - i * 5);
            for (var i = 0; i < 30; i++) Step(0, -7.4);
            Expect(ac.HandedOver && pressed.Count == 0, "7.4m 過走（表は2m）は開けずに運転士に任せる");
            for (var i = 0; i < 30; i++) Step(0.3f, -3); // 後退中（走行とみなさない速度）
            Expect(ac.HandedOver && pressed.Count == 0, "まだ 2m の外なら任せたまま");
            for (var i = 0; i < 30; i++) Step(0, -0.4);
            Expect(pressed.Contains("DoorOpnLeft"), "停目に戻って止まれば開ける");
        }

        // 開く範囲の判定: 信号機から出した値・ゲームの距離から出した値のどちらかが表の範囲（前後 2m）に入っていれば開く
        Expect(StopDistance.WithinDoor(-2.8, -1.5, 2, 2) == true, "2382B 西赤山（信号機 -2.8m・ゲーム -1.5m）は開く");
        Expect(StopDistance.WithinDoor(-1.5, -2.8, 2, 2) == true, "信号機の値が範囲内なら開く");
        Expect(StopDistance.WithinDoor(-2.8, -2.5, 2, 2) == false, "両方とも範囲の外なら開かない");
        Expect(StopDistance.WithinDoor(-7.4, -1.5, 2, 2) == false, "ゲームの値が範囲内でも、信号機の値と 3m 以上離れていればゲームの距離のずれとみなす");
        Expect(StopDistance.WithinDoor(-2.8, null, 2, 2) == false, "ゲームの値がなければ信号機の値だけで見る");
        Expect(StopDistance.WithinDoor(0, 0, null, null) == null, "表に幅がなければ判定しない");

        // 過走して止まったあと後退して止まり直しても、ゲームの距離から出した値は止まったときの付け直しで動かない
        {
            var stns = new List<GameStop> { new("西赤山", "西赤山駅上り", true, 1000), new("赤山町", "赤山町駅1番上り", true, 3000) };
            var sdg = new StopDistance(null);
            StopDistanceResult At(double traveled, double v) => sdg.Update(new StopDistanceInput(traveled, v, 6, stns, [], []));
            At(990, 20);
            Expect(Math.Abs(At(1006, 0).Game!.Value - -6) < 0.01, "止まったときのゲームの値は -6m");
            Expect(At(1003, 1).Station == "赤山町", "後退中は次の駅");
            var back = At(1001.5, 0);
            Expect(back.Station == "西赤山" && Math.Abs(back.Game!.Value - -1.5) < 0.01, $"止まり直したときのゲームの値は -1.5m（{back.Game:0.0}m）");
        }

        foreach (var siding in new[] { "停車", "なし", "通過" })
        foreach (var startAt in new[] { 0.0, 22.0 })
        {
            var (pos, note) = RunShunt(siding, startAt);
            Expect(Math.Abs(pos - 359) < 3,
                $"引上線から4番線への入換（一覧の引上線: {siding}、自動運転を入れた: {(startAt == 0 ? "進路が開く前" : "開いたあと")}）: 新野崎の停目 359m に止まる（止まった所 {pos:0.0}m、{note}）");
        }

        // 新野崎→江ノ原（1342m）。65 の制限は 226〜1120m。P は手前の 540m まで（65 の区間では照査速度 70）、そこからは停P
        {
            var r = Drive(1342, TimeSpan.FromHours(16), TimeSpan.FromHours(16) + TimeSpan.FromSeconds(100), null, pos =>
            {
                var curve = pos >= 226 && pos < 1120;
                return new Cond(curve ? 65 : 100, pos < 226 ? 65 : -1, pos < 226 ? (float)(226 - pos) : -1,
                    pos < 1342 - 540 ? "P" : "停P", curve ? 70 : 3000);
            }, arm: 50, keepUntil: 300);
            var inCurve = r.Trace.Where(x => x.Pos >= 226 && x.Pos < 1120).Max(x => x.V);
            var note = $"止まった所 {r.Pos:0.0}m、{r.Seconds:0}秒、最高 {r.Max:0.0}、残り 300m までの最低 {r.MinAfter:0.0}、65 の区間の最高 {inCurve:0.0}";
            Expect(Math.Abs(r.Pos - 1342) <= 3 && r.Seconds <= 130 && inCurve <= 65 && r.Max > 50 && r.MinAfter >= 40,
                $"P・停P のある駅間を、力行と惰行を繰り返さずに走る（{note}）");
        }

        // 5000m・制限 110。シナリオの着時刻（07:00）はゲームの時計（23:20）と何時間も離れている
        foreach (var (name, plan) in new (string, Func<string, TimeSpan?>?)[]
        {
            ("発車時刻から 23:26", _ => new TimeSpan(23, 26, 0)),
            ("着時刻が分からない", _ => null),
            ("シナリオの時刻", null)
        })
        {
            var r = Drive(5000, new TimeSpan(23, 20, 0), new TimeSpan(7, 0, 0), plan, _ => new Cond(110, -1, -1, "無表示", -1), arm: 100, keepUntil: 800);
            var note = $"止まった所 {r.Pos:0.0}m、{r.Seconds:0}秒、最高 {r.Max:0.0}、残り 800m までの最低 {r.MinAfter:0.0}";
            Expect(Math.Abs(r.Pos - 5000) <= 3 && r.Max >= 100 && r.MinAfter >= 70, $"着時刻の余裕が大きくても速度を下げない（{name}: {note}）");
        }

        // 速度規制（2500m の駅間、6両 120m）。範囲に入っているかは、サーバーと同じく軌道回路の範囲（from〜to）に編成がかかっているかで決める
        {
            DriveResult Run(double from, double to, int kmh, bool station, bool lifted = false, bool known = true) =>
                Drive(2500, TimeSpan.FromHours(16), TimeSpan.FromHours(16) + TimeSpan.FromSeconds(100), null, _ => new Cond(100, -1, -1, "無表示", -1), arm: 100, keepUntil: 0,
                    rule: pos => pos - 120 > to ? null : new SpeedRestrictionView
                    {
                        Id = 1, Kmh = kmh, Stations = !known ? ["知らない駅"] : station ? ["江ノ原"] : ["新野崎", "江ノ原"], Lead = station ? 700 : 0, Lifted = lifted, Inside = pos >= from
                    });
            double Max(DriveResult r, double from, double to) => r.Trace.Where(x => x.Pos >= from && x.Pos < to).Max(x => x.V);

            var free = Run(200, 1400, 25, false, lifted: true);
            var section = Run(200, 1400, 25, false);
            Expect(Max(free, 200, 1500) > 80 && Max(section, 0, 1520) <= 25 && Max(section, 1520, 2500) > 50 && Math.Abs(section.Pos - 2500) <= 3 && section.Reasons.Contains("速度規制"),
                $"駅間の規制: 最後尾が抜けるまで守り、抜けたら加速する（範囲 {Max(section, 0, 1520):0.0}、抜けたあと {Max(section, 1520, 2500):0.0}、止まった所 {section.Pos:0.0}m）");
            var inStation = Run(1900, 2700, 25, true);
            Expect(Max(inStation, 0, 1400) > 80 && Max(inStation, 1900, 2500) <= 25 && Math.Abs(inStation.Pos - 2500) <= 3 && inStation.Reasons.Contains("先の速度規制"),
                $"駅構内の規制: 範囲の先頭までに減速する（手前 {Max(inStation, 0, 1400):0.0}、範囲 {Max(inStation, 1900, 2500):0.0}、止まった所 {inStation.Pos:0.0}m）");
            var slowest = Run(200, 1400, 5, false);
            Expect(slowest.Pos > 1000 && Max(slowest, 0, 1000) is > 3 and < 7, $"5km/h の規制でも発車して走る（最高 {Max(slowest, 0, 1000):0.0}、{slowest.Pos:0}m）");
            // 範囲の先頭の見込み（上りの並び・ダイヤの駅名の違い・古いサーバー）
            List<Station> up = [.. new[] { ("江ノ原", 0f), ("江原信", 900f), ("大道寺", 3000f) }.Select(x => new Station { Name = x.Item1, TotalLength = x.Item2 })];
            double? Start(double lead, params string[] names) => AutoDriver.RestrictionStart(new SpeedRestrictionView { Stations = [.. names], Lead = lead }, up);
            Expect(Start(0, "江ノ原信号場", "大道寺") == 900 && Start(0, "水越", "大道寺") == 900 && Start(400, "江ノ原信号場") == 500 && Start(1200, "江ノ原信号場") == 0
                   && Start(0, "大道寺") == 2500 && Start(400, "水越") == null, "範囲の先頭の見込み");
            var unknown = Run(200, 1400, 25, false, known: false);
            Expect(Max(unknown, 600, 1520) <= 26, $"駅が一覧にないときも、範囲に入ったら守る（{Max(unknown, 600, 1520):0.0}）");
        }

        // ATS の表示の守り方
        {
            var free = Probe(20, "無表示", -1);
            var unknown = Probe(20, "P", 3000);
            Expect(free.Power > 0 && unknown is (0, 0), $"理由の分からない P では 20km/h で惰行（表示なし {free}、P {unknown}）");
            var far = Probe(20, "P", 3000, 65, 1400);
            var ahead = Probe(20, "P", 3000, 65, 200);
            Expect(far is (0, 0) && ahead.Power > 0, $"P の理由とみなすのは近くの先の制限だけ（1400m 先 {far}、200m 先 {ahead}）");
            var near = Probe(40, "P接近", 3000);
            Expect(near.Brake == 5, $"P接近は B5（{near}）");
            var r = Drive(1000, TimeSpan.FromHours(16), TimeSpan.FromHours(16) + TimeSpan.FromSeconds(100), null,
                _ => new Cond(100, -1, -1, "停P", 3000), arm: 50, keepUntil: 0, signalAt: 150);
            Expect(r.Pos > 100 && r.Pos < 150, $"停P で 150m 先が停止信号なら、信号を越えずに止まる（止まった所 {r.Pos:0.0}m）");
        }

        // 内線電話の画像の座標表: 読めて、キーが画面に出る範囲に入って重ならず、数字キーがそろう
        {
            using var json = typeof(ClientCheck).Assembly.GetManifestResourceStream(PhoneFaces.Resource)!;
            var (desk, keitai) = PhoneFaces.Load(json);
            foreach (var (name, face) in new[] { ("固定電話", desk), ("携帯電話", keitai) })
            {
                var keys = face.Keys.Select(k => (k.Key, Rect: k.Value)).ToList();
                if (face.Lines is { } lines) keys.AddRange(Enumerable.Range(0, lines.Count).Select(i => ($"ショートカット{i + 1}", lines.Key(i))));
                var outside = keys.Where(k => k.Rect.Width <= 0 || k.Rect.Height <= 0 || !face.View.Contains(k.Rect)).Select(k => k.Key).ToList();
                Expect(outside.Count == 0, $"{name}の座標表: 画面の範囲に入らないキー（{string.Join("、", outside)}）");
                // 固定電話の音量のキーは、24個目のショートカットの欄に刷ってある（クライアントは音量を先に調べる）
                var overlap = (from i in Enumerable.Range(0, keys.Count)
                               from j in Enumerable.Range(i + 1, keys.Count - i - 1)
                               where keys[i].Rect.IntersectsWith(keys[j].Rect)
                                     && !(keys[i].Key.StartsWith("vol") && keys[j].Key == "ショートカット24")
                               select keys[i].Key + " と " + keys[j].Key).ToList();
                Expect(overlap.Count == 0, $"{name}の座標表: 重なるキー（{string.Join("、", overlap)}）");
                var missing = "0123456789*#".Where(c => !face.Keys.ContainsKey(c.ToString())).ToList();
                Expect(missing.Count == 0, $"{name}の座標表: 足りない数字キー（{string.Join("、", missing)}）");
            }

            string[] deskKeys = ["up", "down", "right", "center", "menu", "book", "redial", "mute", "flash", "intercom", "transfer", "speaker", "hold", "volup", "voldown"];
            string[] keitaiKeys = ["up", "down", "left", "right", "center", "menu", "book", "history", "hold", "call", "clear", "end", "f1", "f2", "f3"];
            var lost = deskKeys.Where(k => !desk.Keys.ContainsKey(k)).Concat(keitaiKeys.Where(k => !keitai.Keys.ContainsKey(k))).ToList();
            Expect(lost.Count == 0, $"電話機の座標表: 足りないキー（{string.Join("、", lost)}）");
            Expect(desk.Lines?.Count == 24 && desk.Soft.Length == 4, "固定電話の座標表: ショートカットは24個、ソフトキーは4個");
        }

        // 運転停車の発車（ゲームの時計は 23:20）
        {
            var now = new TimeSpan(23, 20, 0);
            var past = new TimeSpan(23, 0, 0);
            var future = new TimeSpan(23, 40, 0);
            var later = OperationStop(now, past, _ => new TimeSpan(23, 25, 0));
            Expect(later.Power == 0 && later.Note.Contains("発車まで 300秒"), $"運転停車: サーバーの発車時刻が先なら待つ（力行 {later.Power}、{later.Note}）");
            var passed = OperationStop(now, future, _ => new TimeSpan(23, 19, 0));
            Expect(passed.Power > 0, $"運転停車: サーバーの発車時刻を過ぎていれば出る（力行 {passed.Power}、{passed.Note}）");
            var unknown = OperationStop(now, past, _ => null);
            Expect(unknown.Power == 0 && unknown.Note == "発車の合図（ブザー）を待っています" && unknown.Buzzed > 0,
                $"運転停車: サーバーの時刻がなければブザーでだけ出る（力行 {unknown.Power}、{unknown.Note}、ブザーのあと {unknown.Buzzed}）");
            var gone = OperationStop(now, past, null);
            var waiting = OperationStop(now, future, null);
            Expect(gone.Power > 0 && waiting.Power == 0 && waiting.Note.Contains("発車まで 1200秒"),
                $"運転停車: ダイヤ運転でなければシナリオの時刻（過ぎた {gone.Power}、先 {waiting.Note}）");
        }

        Console.WriteLine($"クライアントの自動運転: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    /// <summary>その位置でゲームが出している制限速度と ATS の表示。</summary>
    private sealed record Cond(float Limit, float NextLimit, float NextDist, string AtsState, float AtsSpeed);

    /// <summary>走らせた結果。MinAfter は arm を超えたあと、残りが keepUntil になるまでの最低速度（超えなければ 0）。</summary>
    private sealed record DriveResult(double Pos, double Seconds, double Max, double MinAfter, List<(double Pos, double V)> Trace, HashSet<string> Reasons);

    /// <summary>
    /// 始発の駅（0m）でブザーが鳴り、次の駅（length m）に止まるまで走らせる。arrival はシナリオの着時刻、planArrival は自動運転に渡す着時刻。
    /// signalAt: その位置に停止信号を置く。
    /// </summary>
    private static DriveResult Drive(double length, TimeSpan start, TimeSpan arrival, Func<string, TimeSpan?>? planArrival, Func<double, Cond> at,
        double arm, double keepUntil, double? signalAt = null, Func<double, SpeedRestrictionView?>? rule = null)
    {
        var list = Stations(length, start, arrival);
        var auto = new AutoDriver();
        var sd = new StopDistance(null);
        double pos = 0, v = 0, t = 0, max = 0; // m・km/h・秒
        double? min = null;
        int power = 0, brake = 5;
        var trace = new List<(double Pos, double V)>();
        var reasons = new HashSet<string>();
        double[] decel = [0, 0.5, 1.0, 1.65, 2.27, 2.8, 3.4, 3.8, 4.5];
        for (var i = 0; i < 12000; i++)
        {
            t = i * 0.1;
            var signals = new List<SignalInfo>();
            if (signalAt is { } sig) signals.Add(new() { name = "下り閉塞", phase = "R", distance = (float)(sig - pos) });
            var (s, raw) = Game(list, pos, v, power, brake, start + TimeSpan.FromSeconds(t), at(pos));
            var stop = sd.Update(new StopDistanceInput(pos, v, 6, list.Select(x => new GameStop(x.Name, x.StopPosName, true, x.TotalLength)).ToList(),
                signals.Select(x => new GameSignal(x.name, x.phase, x.distance)).ToList(), []));
            auto.Restrictions = rule?.Invoke(pos) is { } view ? [view] : null;
            (power, brake) = auto.Step(s, raw, signals, stop, i == 0, false, i * 100L, planArrival: planArrival);
            if (rule != null) reasons.Add(auto.TargetReason);

            // 走り: RunShunt と同じ段ごとの加減速に、惰行・力行は走行抵抗 0.1km/h/s を引く
            var a = brake > 0 ? -decel[Math.Clamp(brake, 0, 8)] : power * 0.5 - 0.1;
            v = Math.Max(0, v + a * 0.1);
            pos += v / 3.6 * 0.1;
            trace.Add((pos, v));
            max = Math.Max(max, v);
            if (length - pos > keepUntil && (min != null || v > arm)) min = Math.Min(min ?? v, v);
            if (max > 1 && v == 0) break; // 走り出して、止まった
        }
        return new DriveResult(pos, t, max, min ?? 0, trace, reasons);
    }

    /// <summary>駅間（2000m の 500m 地点）を走っている1周期だけ動かして、返るノッチを見る。</summary>
    private static (int Power, int Brake) Probe(float speed, string atsState, float atsSpeed, float nextLimit = -1, float nextDist = -1)
    {
        var start = TimeSpan.FromHours(16);
        var list = Stations(2000, start, start + TimeSpan.FromSeconds(100));
        var (s, raw) = Game(list, 500, speed, 0, 0, start, new Cond(100, nextLimit, nextDist, atsState, atsSpeed));
        var stop = new StopDistance(null).Update(new StopDistanceInput(500, speed, 6,
            list.Select(x => new GameStop(x.Name, x.StopPosName, true, x.TotalLength)).ToList(), [], []));
        return new AutoDriver().Step(s, raw, [], stop, false, false, 0);
    }

    /// <summary>
    /// 運転停車の駅（0m）に止まっていて、ドアは閉まっている。1周期目の力行と状態、そのあとブザーを鳴らした周期の力行を返す。
    /// scenario はシナリオの発車時刻、planDeparture は自動運転に渡す発車時刻。
    /// </summary>
    private static (int Power, string Note, int Buzzed) OperationStop(TimeSpan now, TimeSpan scenario, Func<string, TimeSpan?>? planDeparture)
    {
        var list = Stations(1000, now, now + TimeSpan.FromSeconds(100));
        list[0].stopType = StopType.StopForOperation;
        list[0].DepTime = scenario;
        var (s, raw) = Game(list, 0, 0, 0, 5, now, new Cond(100, -1, -1, "無表示", -1));
        var stop = new StopDistance(null).Update(new StopDistanceInput(0, 0, 6,
            list.Select(x => new GameStop(x.Name, x.StopPosName, true, x.TotalLength)).ToList(), [], []));
        var auto = new AutoDriver();
        var (power, _) = auto.Step(s, raw, [], stop, false, false, 0, planDeparture: planDeparture);
        var note = auto.Note;
        var (buzzed, _) = auto.Step(s, raw, [], stop, true, false, 100, planDeparture: planDeparture);
        return (power, note, buzzed);
    }

    private static List<Station> Stations(double length, TimeSpan start, TimeSpan arrival) =>
    [
        new() { Name = "新野崎", StopPosName = "新野崎駅下り", stopType = StopType.StopForPassenger, TotalLength = 0, ArvTime = start, DepTime = start },
        new() { Name = "江ノ原", StopPosName = "江ノ原駅下り", stopType = StopType.StopForPassenger, TotalLength = (float)length, ArvTime = arrival, DepTime = arrival + TimeSpan.FromSeconds(30) }
    ];

    /// <summary>ゲームの値（中継用と生のもの）。</summary>
    private static (TciState, TrainState) Game(List<Station> list, double pos, double v, int power, int brake, TimeSpan now, Cond c)
    {
        var next = list[1];
        var nextDist = (float)(next.TotalLength - pos);
        var raw = new TrainState
        {
            Speed = (float)v, AllClose = true, CarStates = Enumerable.Range(0, 6).Select(_ => new CarState { CarModel = "5320", DoorClose = true }).ToList(),
            NowTime = now, diaName = "581C", TotalLength = (float)pos, stationList = list, nowStaIndex = 0, nextStaName = next.Name, nextStaDistance = nextDist,
            speedLimit = c.Limit, nextSpeedLimit = c.NextLimit, nextSpeedLimitDistance = c.NextDist,
            ATS_Speed = c.AtsSpeed < 0 ? "" : c.AtsSpeed.ToString(System.Globalization.CultureInfo.InvariantCulture), ATS_State = c.AtsState
        };
        var s = new TciState(true, true, power, brake, 1, (float)v, true, "581C", nextDist, next.Name, false, "", c.Limit, c.NextLimit, c.NextDist, c.AtsSpeed, c.AtsState, false);
        return (s, raw);
    }

    /// <summary>
    /// 新野崎5番線（引上線、走った距離 0）から、入換で4番線の停目（359m）へ。20秒で入換の進路が開き（ゲームの「次の駅」が引上線から新野崎に変わる）、
    /// 25秒で車掌のブザー。4番線の出発信号機（370m）は進行（止まる所は停目だけで決まる）。止まった所と、自動運転の最後の状態を返す。
    /// siding: 停車駅の一覧の「新野崎引上線」が 停車・なし・通過。startAt: 自動運転を入れる秒。
    /// </summary>
    private static (double Pos, string Note) RunShunt(string siding, double startAt)
    {
        var list = new List<Station>();
        if (siding != "なし")
            list.Add(new Station { Name = "新野崎引上線", StopPosName = "新野崎駅5番下り", stopType = siding == "通過" ? StopType.Passing : StopType.StopForOperation, TotalLength = 0, DepTime = new TimeSpan(16, 25, 0) });
        list.Add(new Station { Name = "新野崎", StopPosName = "新野崎駅4番下り", stopType = StopType.StopForPassenger, TotalLength = 359, DepTime = new TimeSpan(16, 29, 0) });
        list.Add(new Station { Name = "新井川", StopPosName = "新井川駅下り", stopType = StopType.StopForPassenger, TotalLength = 1513, DepTime = new TimeSpan(16, 30, 50) });

        var auto = new AutoDriver();
        var sd = new StopDistance(null);
        double pos = 0, v = 0; // m・km/h
        int power = 0, brake = 5;
        var moved = false;
        var note = "";
        for (var t = 0.0; t < 180; t += 0.1)
        {
            var open = t >= 20;
            // ゲームの「次の駅」: 入換の進路が開くまでは引上線（残り 0）、開いたら新野崎
            var (nextName, nextDist) = open ? ("新野崎", 359 - pos) : ("新野崎引上線", 0 - pos);
            var cars = Enumerable.Range(0, 6).Select(_ => new CarState { CarModel = "5320", DoorClose = true }).ToList();
            var raw = new TrainState
            {
                Speed = (float)v, AllClose = true, CarStates = cars, NowTime = new TimeSpan(16, 25, 0) + TimeSpan.FromSeconds(t), diaName = "1667",
                TotalLength = (float)pos, stationList = list, nowStaIndex = 0, nextStaName = nextName, nextStaDistance = (float)nextDist, speedLimit = 25,
                nextSpeedLimit = -1, nextSpeedLimitDistance = -1, ATS_Speed = "", ATS_State = "無表示"
            };
            var signals = new List<SignalInfo>
            {
                new() { name = "新野崎入換25L", phase = open ? "YY" : "R", distance = (float)(5 - pos) },
                new() { name = "新野崎下り出発3L", phase = "G", distance = (float)(370 - pos) }
            };
            var s = new TciState(true, true, power, brake, 1, (float)v, true, "1667", (float)nextDist, nextName, false, "", 25, -1, -1, -1, "無表示", false);
            var stop = sd.Update(new StopDistanceInput(pos, v, 6, list.Select(x => new GameStop(x.Name, x.StopPosName, x.stopType != StopType.Passing, x.TotalLength)).ToList(),
                signals.Select(x => new GameSignal(x.name, x.phase, x.distance)).ToList(), []));
            if (t >= startAt)
            {
                var buzzer = t >= 25 && t < 25.1;
                (power, brake) = auto.Step(s, raw, signals, stop, buzzer, false, (long)(t * 1000), sd.RouteLimits(stop, 6));
                note = auto.Note;
            }

            // 走り: 力行 0.5km/h/s × 段、ブレーキは段ごとの減速度（自動運転の目安と同じ）、B8 は 4.5
            double[] decel = [0, 0.5, 1.0, 1.65, 2.27, 2.8, 3.4, 3.8, 4.5];
            var a = brake > 0 ? -decel[Math.Clamp(brake, 0, 8)] : power * 0.5;
            v = Math.Max(0, v + a * 0.1);
            pos += v / 3.6 * 0.1;
            if (v > 1) moved = true;
            if (moved && v == 0 && t > 30) break; // 走り出して、止まった
        }
        return (pos, note);
    }
}
