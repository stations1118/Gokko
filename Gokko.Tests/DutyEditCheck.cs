using System.Text.Json;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 勤怠管理の「行路を組む」の交代・列番を入れて加える・途中駅で始まる行（DutyEdit・DutyDiagram・DutyRoster.Overlaps）。
/// リポジトリの行路表を一時フォルダに写して組み直す（サーバーは起動しない。数秒）。--data で見る。
///  ・交代: 行路の列車を途中の駅で分けると、その行路には前（または後）だけが残り、残りの区間が「未割り当て」に交代の残りとして出る
///  ・残りの区間をほかの行路へ移すと、開始駅が交代の駅になり、備考に「（駅）で交代」が付く。2つの行は重ならない（2人が同時に持てる）
///  ・列番を入れて加える: 乗る駅・降りる駅を選べる。入換のみは開始駅＝終了駅。行路表の時間の外の列車も加えられる
/// </summary>
public static class DutyEditCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try { Check(root, Need); }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"行路を組む（交代・列番で加える）: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static void Check(string root, Action<bool, string> need)
    {
        var dir = Path.Combine(root, "Gokko.Server", "Data");
        var temp = Directory.CreateTempSubdirectory("gokko-duty-edit-");
        try
        {
            var data = GameData.Load(dir);
            var rail = RailData.Load(dir, data.Line);
            File.Copy(Path.Combine(dir, DutyRoster.FileName), Path.Combine(temp.FullName, DutyRoster.FileName));

            // ハンドル: 入換の行は、着いた時刻から次の列車の発車までを数える（見本の 例1: 入換 1182C 大道寺 → 乗務 1283C）
            File.Copy(Path.Combine(dir, "Duties.sample.csv"), Path.Combine(temp.FullName, "Duties.sample.csv"));
            var sample = DutyRoster.Load(temp.FullName, rail, "Duties.sample.csv");
            if (sample.DutyById("例1") is { } ex1 && ex1.Items.Count >= 2 && ex1.Items[0].Kind == "入換")
            {
                var clock = new GameClock();
                var central = new CentralControl(clock);
                var players = new PlayerRegistry(data, central);
                var log = new IncidentManager(data, clock, new RandomOptions(), Microsoft.Extensions.Logging.Abstractions.NullLogger<IncidentManager>.Instance);
                var routes = new RouteEngine(rail, new RunTimeModel(rail), central, players, log, clock, new ConnectionTable(rail), new CrewRoster(temp.FullName), new EventStops());
                var view = JsonSerializer.SerializeToElement(routes.DutyView(ex1, null, sample), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                var rows = view.GetProperty("items").EnumerateArray().ToList();
                var arrived = rail.DiaOf(ex1.Items[0].Train)!.Stops.First(s => s.Name == ex1.Items[0].From);
                var shuntFrom = rows[0].GetProperty("dep").GetString();
                var shuntTo = rows[0].GetProperty("arr").GetString();
                var nextDep = rows[1].GetProperty("dep").GetString();
                need(shuntFrom == (arrived.Arr ?? arrived.Dep) && shuntTo == nextDep && shuntFrom != shuntTo,
                    $"入換の行が {shuntFrom}〜{shuntTo}（{ex1.Items[0].Train} の{arrived.Name}着 {arrived.Arr} から {ex1.Items[1].Train} の発 {nextDep} まで のはず）");
                // 始業は入換の駅に着いた時刻、ハンドルは始業から（休憩の前まで）途切れない
                need(view.GetProperty("start").GetString() == shuntFrom, $"始業が {view.GetProperty("start")}（{shuntFrom} のはず）");
                need(rows[0].GetProperty("depIsArr").GetBoolean(), "入換の行の始まりが着時刻（depIsArr）になっていない");

                // 切れ目が待・交ならハンドルに入れ、休憩・換は入れない（前の書き方の「待機」は待、「渡り」は換として読む）
                int Handle(string note)
                {
                    var trains = ex1.Items.Where(x => x.Kind == "乗務").Take(2).ToList();
                    var items = new List<DutyItem> { trains[0] with { Order = 1 }, new(2, "休憩", "", trains[0].To, null, note), trains[1] with { Order = 3 } };
                    var v = JsonSerializer.SerializeToElement(routes.DutyView(new Duty("試待", items), null, sample), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    return v.GetProperty("handleMinutes").GetInt32();
                }
                var (brk, transfer, oldTransfer, wait, oldWait, exchange, keep) = (Handle("10分"), Handle("換10分"), Handle("渡り10分"), Handle("待10分"), Handle("待機10分"), Handle("交10分"), Handle("－10分"));
                need(brk == transfer && brk == oldTransfer && wait > brk && wait == oldWait && wait == exchange && wait == keep,
                    $"ハンドル: 休憩 {brk}分・換 {transfer}分（渡り {oldTransfer}分）・待 {wait}分（待機 {oldWait}分）・交 {exchange}分・－ {keep}分（待・交・－だけ間の分が増えるはず）");
            }
            else need(false, "見本の行路表に 例1（入換で始まる行路）がない");

            // 運転通告券を届ける行路の列車: 受け持ちの終わった列車は入れない（1970 は赤山町で降りたあとも先へ走る）
            {
                var clock = new GameClock();
                var central = new CentralControl(clock);
                var log = new IncidentManager(data, clock, new RandomOptions(), Microsoft.Extensions.Logging.Abstractions.NullLogger<IncidentManager>.Instance);
                var players = new PlayerRegistry(data, central);
                var crew = new CrewRoster(temp.FullName);
                var routes = new RouteEngine(rail, new RunTimeModel(rail), central, players, log, clock, new ConnectionTable(rail), crew, new EventStops());
                var d = new Duty("試券", [new(1, "便乗", "1894B", "江ノ原", "大道寺", ""), new(2, "乗務", "1970", "大道寺", "赤山町", ""), new(3, "休憩", "", "赤山町", null, "32分"),
                    new(4, "乗務", "1977B", "赤山町", null, ""), new(5, "乗務", "2276", null, null, "")]);
                string Remaining(int h, int m)
                {
                    clock.Set(new TimeSpan(h, m, 0), false);
                    return string.Join("・", routes.RemainingTrainsOf(d));
                }
                foreach (var (got, want, what) in new[]
                         {
                             (Remaining(19, 52), "1977B・2276", "19:52"),
                             (Remaining(18, 0), "1894B・1970・1977B・2276", "18:00")
                         })
                    need(got == want, $"通告券を届ける行路の列車（{what}）が {got}（{want} のはず）");

                // 運転している間は、タブレットに別の列車を出していても、運転している列車だけ
                var tickets = new DiaTickets(new DiaChangeLog(temp.FullName, rail, clock), clock, rail, routes, new DutyRosters(temp.FullName, rail), crew, players);
                players.Add("p1", ShareMode.Shared, "試験1");
                void Report(string train, bool inGame) => players.ApplyReport("p1", new ClientReport
                {
                    TrainNumber = train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = inGame, TrackCircuits = inGame ? ["TH58_1LT"] : []
                });
                Report("1977B", true);
                need(string.Join("・", tickets.TrainsOf("試験1", "1970")) == "1977B", $"1977B を運転中の通告券の列車が {string.Join("・", tickets.TrainsOf("試験1", "1970"))}（1977B だけのはず）");
                need(tickets.TrainsOf("試験1", "1970", all: true).IsSupersetOf(["1970", "1977B"]), "受領の確認で、運転中の列車と画面に出している列車の両方が通らない");
                need(tickets.TrainsOf("試験2", "2276").Contains("2276"), "運転していない人に、タブレットに出している列車の通告券が届かない");
            }

            // 休憩の行の備考の読み方: 記号と分数だけを間の種類にし、手で書いた備考は休憩のまま
            foreach (var (note, want) in new[] { ("27分", "休憩"), ("仮眠", "休憩"), ("待ち合わせ", "休憩"), ("交代休憩", "休憩"), ("待16分", "待"), ("待機16分", "待"),
                         ("交5分", "交"), ("換22分", "換"), ("渡り22分", "換"), ("待", "待"), ("－16分", "－"), ("－", "－") })
                need(DutyEdit.GapKindOf(note) == want, $"備考「{note}」が {DutyEdit.GapKindOf(note)}（{want} のはず）");
            foreach (var (kind, want) in new[] { ("自動", ""), ("-", ""), ("－", "－"), ("待機", "待"), ("渡り", "換"), ("交", "交"), ("x", null) })
                need(DutyEdit.GapOf(kind) == want, $"間のセルの「{kind}」が {DutyEdit.GapOf(kind) ?? "null"}（{want ?? "null"} のはず）");
            var roster = DutyRoster.Load(temp.FullName, rail);
            var range = DutyDiagram.RangeIds(rail).ToHashSet();
            List<DiaStop> InRange(string train) => rail.DiaOf(train)!.Stops.Where(s => s.StationId != null && range.Contains(s.StationId)).ToList();

            // 範囲を端から端まで走る乗務の行（途中の駅が2つ以上あり、ほかの行路にはない列車）を1つ選ぶ
            var once = roster.Duties.SelectMany(d => d.Items).GroupBy(x => x.Train).Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet();
            var (duty, item) = roster.Duties.SelectMany(d => d.Items.Select(x => (d, x)))
                .First(t => once.Contains(t.x.Train) && t.x.Kind == "乗務" && t.x.From == null && t.x.To == null && rail.DiaOf(t.x.Train) != null && InRange(t.x.Train).Count >= 4);
            var stops = InRange(item.Train);
            var at = stops[stops.Count / 2].Name;
            var (file, err) = DutyEdit.Split(temp.FullName, rail, roster, new DutyEdit.Pick(duty.Id, item.Train), at, "前", "test");
            need(file == "Duties.test.csv", $"交代にできない: {err}");
            if (file == null) return;
            roster = DutyRoster.Load(temp.FullName, rail, file);
            var front = roster.DutyById(duty.Id)!.Items.Single(x => x.Train == item.Train);
            need(front.To == at && front.Note.Contains($"{at}で交代"), $"交代した行が {front.From}〜{front.To}「{front.Note}」（{at} まで・「{at}で交代」のはず）");

            // 同じ編成の折返しを続けて受け持つ間は、自動で「－」。手で「待」「－」を選ぶと、書いて読み直してもそのまま
            {
                var turn = rail.Dia.Values.First(d => d.Next?.Number is { } nx && rail.DiaOf(nx) != null && !roster.Duties.Any(r => r.Items.Any(x => x.Train == d.Number || x.Train == RailData.NormalizeTrain(nx))));
                var pair = new Duty("試折1", [new(1, "乗務", turn.Number, null, null, ""), new(2, "乗務", RailData.NormalizeTrain(turn.Next!.Value.Number), null, null, "")]);
                need(roster.MarksOf(pair)[1].In == DutyRoster.MarkKeep, $"同じ編成の折返し {turn.Number} → {turn.Next.Value.Number} が「{roster.MarksOf(pair)[1].In}」（－ のはず）");
                foreach (var kind in new[] { "待", "－" })
                {
                    var manual = pair with { Items = [pair.Items[0], new(2, "休憩", "", null, null, kind + "9分"), pair.Items[1] with { Order = 3 }] };
                    need(roster.MarksOf(manual)[2].In == kind, $"手で選んだ「{kind}」が「{roster.MarksOf(manual)[2].In}」になる");
                }
                var gd = roster.Duties.First(d => d.Items.Zip(d.Items.Skip(1)).Any(z => z.First.Kind == "乗務" && z.Second.Kind == "乗務"));
                var ga = gd.Items.Zip(gd.Items.Skip(1)).First(z => z.First.Kind == "乗務" && z.Second.Kind == "乗務").First.Train;
                var (gf, ge) = DutyEdit.SetGap(temp.FullName, rail, roster, gd.Id, ga, "－", "testgap");
                need(gf != null, $"間を「－」にできない: {ge}");
                if (gf != null)
                {
                    var again = DutyRoster.Load(temp.FullName, rail, gf).DutyById(gd.Id)!;
                    var gi = again.Items.FindIndex(x => x.Train == ga);
                    need(again.Items[gi + 1].Kind == "休憩" && DutyEdit.GapKindOf(again.Items[gi + 1].Note) == "－", $"「－」が残らない（{again.Items[gi + 1].Note}）");
                }
            }

            // 残りの区間が「未割り当て」に出る
            var dia = JsonSerializer.SerializeToElement(DutyDiagram.Build(rail, roster, _ => null, _ => new()), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var rest = dia.GetProperty("uncovered").EnumerateArray().FirstOrDefault(u => u.GetProperty("train").GetString() == item.Train);
            need(rest.ValueKind == JsonValueKind.Object && rest.GetProperty("part").GetBoolean() && rest.GetProperty("from").GetString() == at
                 && rest.GetProperty("to").GetString() == stops[^1].Name, $"{item.Train} の {at}〜{stops[^1].Name} が未割り当てに出ない（{rest}）");

            // 残りの区間を新しい行路へ移す
            (file, err, _) = DutyEdit.Move(temp.FullName, rail, roster, [new DutyEdit.Pick(null, item.Train, at, stops[^1].Name)], null, "試交1", "test");
            need(file != null, $"残りを移せない: {err}");
            if (file == null) return;
            roster = DutyRoster.Load(temp.FullName, rail, file);
            var back = roster.DutyById("試交1")?.Items.SingleOrDefault(x => x.Train == item.Train);
            need(back != null && back.From == at && back.Note.Contains($"{at}で交代"), $"後半の行が {back?.From}〜{back?.To}「{back?.Note}」");
            front = roster.DutyById(duty.Id)!.Items.Single(x => x.Train == item.Train);
            need(back != null && !roster.Overlaps(front, back), "交代した前と後の行が重なるとされる（2人で持てない）");
            need(roster.Overlaps(front, front), "同じ区間の行が重ならないとされる");

            // 切れ目の記号: 後半の行路は「取」で始まり、前半の行路は交代の駅で「渡」（次が休憩・退勤）か、次の列車へ「待」「交」
            var backDuty = roster.DutyById("試交1")!;
            need(roster.MarksOf(backDuty)[backDuty.Items.IndexOf(back!)].In == DutyRoster.MarkTake, $"後半の行路 試交1 の {item.Train} が「取」にならない");
            var frontDuty = roster.DutyById(duty.Id)!;
            var fm = roster.MarksOf(frontDuty);
            var fi = frontDuty.Items.IndexOf(front);
            var nextIn = frontDuty.Items.Select((x, i) => (x, i)).Skip(fi + 1).FirstOrDefault(t => t.x.Kind != "休憩" && fm[t.i].In != null && fm[t.i].In != DutyRoster.MarkTake).i;
            need(fm[fi].Out == DutyRoster.MarkHand || (nextIn > 0 && fm[nextIn].In is DutyRoster.MarkWait or DutyRoster.MarkExchange),
                $"前半の行路 {duty.Id} の {item.Train} のあとが「渡」「待」「交」にならない（{fm[fi]}）");
            dia = JsonSerializer.SerializeToElement(DutyDiagram.Build(rail, roster, _ => null, _ => new()), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            need(!dia.GetProperty("uncovered").EnumerateArray().Any(u => u.GetProperty("train").GetString() == item.Train), $"{item.Train} が移したあとも未割り当てに残る");

            // 入換のみ（開始駅＝終了駅）は、その駅で終わる・始まる乗務と重ならない
            (file, err, _) = DutyEdit.Move(temp.FullName, rail, roster, [new DutyEdit.Pick(null, item.Train, at, null, "入換")], null, "試入1", "test");
            need(file != null, $"入換のみを加えられない: {err}");
            if (file == null) return;
            roster = DutyRoster.Load(temp.FullName, rail, file);
            var shunt = roster.DutyById("試入1")?.Items.SingleOrDefault();
            need(shunt is { Kind: "入換" } && shunt.From == at && shunt.To == at, $"入換のみの行が {shunt?.Kind} {shunt?.From}〜{shunt?.To}");
            front = roster.DutyById(duty.Id)!.Items.Single(x => x.Train == item.Train);
            need(shunt != null && !roster.Overlaps(front, shunt), "入換のみの行が、その駅までの乗務と重なるとされる");

            // 列番を入れて、途中の駅から加えられる（行路のない列車があればそれ。行路表の時間の外の列車も加えられる。なければ、ほかの行路の列車を重ねて）
            var inDuty = roster.Duties.SelectMany(d => d.Items).Select(x => x.Train).ToHashSet();
            var outside = rail.Dia.Values.FirstOrDefault(d => !inDuty.Contains(d.Number) && InRange(d.Number).Count >= 3)
                          ?? rail.Dia.Values.First(d => d.Number != item.Train && InRange(d.Number).Count >= 3);
            var os = InRange(outside.Number);
            (file, err, _) = DutyEdit.Move(temp.FullName, rail, roster, [new DutyEdit.Pick(null, outside.Number, os[1].Name, os[^1].Name, "乗務")], "試交1", null, "test");
            need(file != null, $"{outside.Number} を加えられない: {err}");
            if (file == null) return;
            roster = DutyRoster.Load(temp.FullName, rail, file);
            var added = roster.DutyById("試交1")?.Items.SingleOrDefault(x => x.Train == outside.Number);
            need(added != null && added.From == os[1].Name && added.To == os[^1].Name, $"{outside.Number} の行が {added?.From}〜{added?.To}（{os[1].Name}〜{os[^1].Name} のはず）");
            (_, err, _) = DutyEdit.Move(temp.FullName, rail, roster, [new DutyEdit.Pick(null, outside.Number, os[^1].Name, os[0].Name, "乗務")], "試交1", null, "test");
            need(err != null, "降りる駅が乗る駅より前でも加えられた");

            // 行路の中の板を外すと、その行路のその行だけが外れる（交代した後半はほかの行路に残る）
            int count;
            (file, err, count) = DutyEdit.Unassign(temp.FullName, rail, roster, [new DutyEdit.Pick(duty.Id, item.Train)], "test");
            need(file != null && count == 1, $"前半の行を外せない: {err}");
            if (file == null) return;
            roster = DutyRoster.Load(temp.FullName, rail, file);
            need(roster.DutyById(duty.Id)?.Items.Any(x => x.Train == item.Train) != true, $"{duty.Id} に {item.Train} が残っている");
            need(roster.DutyById("試交1")?.Items.Any(x => x.Train == item.Train) == true, $"前半を外したら、後半（試交1）の {item.Train} も消えた");

            // 後ろを残す交代: 開始駅が交代の駅になる
            var at2 = os[os.Count - 2].Name;
            (file, err) = DutyEdit.Split(temp.FullName, rail, roster, new DutyEdit.Pick("試交1", outside.Number), at2, "後", "test");
            need(file != null || os.Count < 4, $"後ろを残す交代にできない: {err}");
            if (file != null)
            {
                roster = DutyRoster.Load(temp.FullName, rail, file);
                var tail = roster.DutyById("試交1")!.Items.Single(x => x.Train == outside.Number);
                need(tail.From == at2 && tail.To == os[^1].Name, $"後ろを残した行が {tail.From}〜{tail.To}（{at2}〜{os[^1].Name} のはず）");
            }

            // 泊まり行路（夜の列車のあとに仮眠、翌朝の列車）: 書き直しても列車の順が変わらず、「仮眠」の備考も残る。
            // 翌朝の列車を外して入れ直すと、翌日として最後に戻る（4時過ぎの列車を夜の列車の前に並べない）
            var night = DutyRoster.Load(temp.FullName, rail);
            var tomari = night.Duties.FirstOrDefault(d => d.Id.Contains('泊') && d.Items.Any(x => x.Kind == "休憩" && x.Note.StartsWith("仮眠"))
                && d.Items.LastOrDefault(x => x.Kind == "乗務" && x.From == null && x.To == null) is { } z && z == d.Items[^1] && rail.DiaOf(z.Train) != null);
            need(tomari != null, "行路表に、仮眠のある泊まり行路（最後が乗務の行）がない");
            if (tomari != null)
            {
                var trainsOf = (Duty d) => string.Join(" ", d.Items.Where(x => x.Kind != "休憩").Select(x => x.Train));
                var before = trainsOf(tomari);
                (file, err) = DutyEdit.Rename(temp.FullName, rail, night, tomari.Id, tomari.Id + "試", "tomari");
                need(file != null, $"泊まり行路の名前を変えられない: {err}");
                if (file == null) return;
                night = DutyRoster.Load(temp.FullName, rail, file);
                var renamed = night.DutyById(tomari.Id + "試")!;
                need(trainsOf(renamed) == before, $"泊まり行路を書き直したら順が変わった: {trainsOf(renamed)}（{before} のはず）");
                var moved = tomari.Id; // 名前を変えた行路のほかも、書き直しで順が変わらない
                foreach (var d in DutyRoster.Load(temp.FullName, rail).Duties.Where(d => d.Id != moved))
                    need(night.DutyById(d.Id) is { } w && trainsOf(w) == trainsOf(d), $"{d.Id} を書き直したら順が変わった: {(night.DutyById(d.Id) is { } w2 ? trainsOf(w2) : "なし")}（{trainsOf(d)} のはず）");
                var nap0 = tomari.Items.First(x => x.Kind == "休憩" && x.Note.StartsWith("仮眠")).Note;
                var nap = renamed.Items.FirstOrDefault(x => x.Kind == "休憩" && x.Note.StartsWith("仮眠"));
                need(nap?.Note == nap0, $"仮眠の行が「{nap?.Note}」（もとの「{nap0}」のまま、分数も同じはず）");
                var morning = renamed.Items[^1].Train;
                (file, err, _) = DutyEdit.Unassign(temp.FullName, rail, night, [new DutyEdit.Pick(renamed.Id, morning)], "tomari");
                need(file != null, $"翌朝の {morning} を外せない: {err}");
                if (file == null) return;
                night = DutyRoster.Load(temp.FullName, rail, file);
                (file, err, _) = DutyEdit.Move(temp.FullName, rail, night, [new DutyEdit.Pick(null, morning)], renamed.Id, null, "tomari");
                need(file != null, $"翌朝の {morning} を入れ直せない: {err}");
                if (file == null) return;
                night = DutyRoster.Load(temp.FullName, rail, file);
                need(trainsOf(night.DutyById(renamed.Id)!) == before, $"翌朝の {morning} を入れ直したら {trainsOf(night.DutyById(renamed.Id)!)}（{before} のはず）");

                // 日をまたいだ行路の頭（1日目の最初の列車）を外して入れ直すと、頭に戻る（翌日にしない）
                var head = night.DutyById(renamed.Id)!.Items.First(x => x.Kind != "休憩").Train;
                (file, err, _) = DutyEdit.Unassign(temp.FullName, rail, night, [new DutyEdit.Pick(renamed.Id, head)], "tomari");
                need(file != null, $"頭の {head} を外せない: {err}");
                if (file == null) return;
                night = DutyRoster.Load(temp.FullName, rail, file);
                (file, err, _) = DutyEdit.Move(temp.FullName, rail, night, [new DutyEdit.Pick(null, head)], renamed.Id, null, "tomari");
                need(file != null, $"頭の {head} を入れ直せない: {err}");
                if (file == null) return;
                night = DutyRoster.Load(temp.FullName, rail, file);
                need(trainsOf(night.DutyById(renamed.Id)!) == before, $"頭の {head} を入れ直したら {trainsOf(night.DutyById(renamed.Id)!)}（{before} のはず）");

                // 同じものをもう一度書いても変わらない
                var once1 = File.ReadAllText(Path.Combine(temp.FullName, file)).Split('\n').Where(l => l.StartsWith(renamed.Id + ",")).ToList();
                (file, err) = DutyEdit.Rename(temp.FullName, rail, night, renamed.Id, renamed.Id + "2", "tomari");
                need(file != null, $"もう一度書けない: {err}");
                if (file == null) return;
                var once2 = File.ReadAllText(Path.Combine(temp.FullName, file)).Split('\n').Where(l => l.StartsWith(renamed.Id + "2,")).Select(l => renamed.Id + l[(renamed.Id.Length + 1)..]).ToList();
                need(once1.SequenceEqual(once2), $"泊まり行路を2回書いたら変わった: {string.Join(" / ", once2)}");
                night = DutyRoster.Load(temp.FullName, rail, file);

                // 「泊」の付く新しい行路に夜の列車と翌朝の列車を入れると、泊まり行路になる（どの順に選んでも、夜の列車のあとに翌朝の列車）。
                // 「泊」の付かない新しい行路では、短くまとまるほう（この2本なら同じ日）
                var nightTrain = tomari.Items.TakeWhile(x => !(x.Kind == "休憩" && x.Note.StartsWith("仮眠"))).Last(x => x.Kind != "休憩").Train;
                string? noTomari = null;
                foreach (var (picks, newId) in new[] { (new[] { nightTrain, morning }, "試泊新1"), (new[] { morning, nightTrain }, "試泊新2"), (new[] { morning, nightTrain }, "試新3"), (new[] { nightTrain, morning }, "試新4") })
                {
                    (file, err, _) = DutyEdit.Move(temp.FullName, rail, night, picks.Select(t => new DutyEdit.Pick(null, t)).ToList(), null, newId, "tomari");
                    need(file != null, $"新しい行路 {newId} を作れない: {err}");
                    if (file == null) return;
                    night = DutyRoster.Load(temp.FullName, rail, file);
                    // 「泊」のない行路は、選んだ順で変わらない（試新3 と 試新4 が同じ）
                    var got = trainsOf(night.DutyById(newId)!);
                    var want = newId.Contains('泊') ? $"{nightTrain} {morning}" : newId == "試新4" ? noTomari : null;
                    need(want == null || got == want, $"{newId} が {got}（{want} のはず）");
                    if (newId == "試新3") noTomari = got;
                }

                // 「泊」の付く行路に夜の列車だけがあるとき（まだ日をまたいでいない）、翌朝の列車を入れると翌日として最後に並ぶ
                (file, err, _) = DutyEdit.Move(temp.FullName, rail, night, [new DutyEdit.Pick(null, nightTrain)], null, "試泊新4", "tomari");
                need(file != null, $"試泊新4 を作れない: {err}");
                if (file == null) return;
                night = DutyRoster.Load(temp.FullName, rail, file);
                (file, err, _) = DutyEdit.Move(temp.FullName, rail, night, [new DutyEdit.Pick(null, morning)], "試泊新4", null, "tomari");
                need(file != null, $"試泊新4 に {morning} を入れられない: {err}");
                if (file == null) return;
                night = DutyRoster.Load(temp.FullName, rail, file);
                {
                    var grown = night.DutyById("試泊新4")!;
                    need(trainsOf(grown) == $"{nightTrain} {morning}", $"試泊新4 に翌朝の {morning} を入れたら {trainsOf(grown)}（{nightTrain} {morning} のはず）");
                    // 書いた行路を読み直して書いても、翌日のまま
                    (file, err) = DutyEdit.Rename(temp.FullName, rail, night, "試泊新4", "試泊新5", "tomari");
                    need(file != null, $"試泊新4 を書き直せない: {err}");
                    if (file == null) return;
                    night = DutyRoster.Load(temp.FullName, rail, file);
                    need(trainsOf(night.DutyById("試泊新5")!) == $"{nightTrain} {morning}", $"試泊新4 を書き直したら {trainsOf(night.DutyById("試泊新5")!)}");
                }

                // 休憩を挟まない、30分より大きい重なりは、翌日に回さず重なりのまま（勤怠管理で「時間が重なる」と出す）
                int? Sec(string? t) => DutyDiagram.DaySec(t);
                var spans = night.Duties.SelectMany(d => d.Items).Where(x => x.Kind == "乗務" && x.From == null && x.To == null && rail.DiaOf(x.Train) != null)
                    .Select(x => (x.Train, Stops: InRange(x.Train))).Where(t => t.Stops.Count >= 2)
                    .Select(t => (t.Train, Dep: Sec(t.Stops[0].Dep ?? t.Stops[0].Arr), Arr: Sec(t.Stops[^1].Arr ?? t.Stops[^1].Dep)))
                    .Where(t => t.Dep != null && t.Arr != null).DistinctBy(t => t.Train).ToList();
                var pair = spans.SelectMany(p => spans.Where(q => q.Dep > p.Dep && q.Dep < p.Arr - 40 * 60).Select(q => (p, q))).FirstOrDefault();
                need(pair.p.Train != null, "30分より大きく重なる2本が見つからない");
                if (pair.p.Train != null)
                {
                    File.AppendAllText(Path.Combine(temp.FullName, file), $"試重,1,乗務,{pair.p.Train},,,\n試重,2,乗務,{pair.q.Train},,,\n");
                    night = DutyRoster.Load(temp.FullName, rail, file);
                    (file, err) = DutyEdit.Rename(temp.FullName, rail, night, "試重", "試重2", "tomari");
                    need(file != null, $"重なる行路を書けない: {err}");
                    if (file == null) return;
                    var over = DutyRoster.Load(temp.FullName, rail, file).DutyById("試重2")!;
                    need(trainsOf(over) == $"{pair.p.Train} {pair.q.Train}" && over.Items.All(x => x.Kind != "休憩"),
                        $"重なる {pair.p.Train}・{pair.q.Train} が {string.Join(" ", over.Items.Select(x => x.Kind + x.Train + x.Note))}（休憩を入れず重なりのまま、のはず）");
                }
            }
        }
        finally
        {
            try { temp.Delete(true); } catch { /* 消せなくてもよい */ }
        }
    }
}
