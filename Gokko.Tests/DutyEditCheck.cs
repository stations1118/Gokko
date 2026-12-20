using System.Text.Json;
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
                var (brk, transfer, oldTransfer, wait, oldWait, exchange) = (Handle("10分"), Handle("換10分"), Handle("渡り10分"), Handle("待10分"), Handle("待機10分"), Handle("交10分"));
                need(brk == transfer && brk == oldTransfer && wait > brk && wait == oldWait && wait == exchange,
                    $"ハンドル: 休憩 {brk}分・換 {transfer}分（渡り {oldTransfer}分）・待 {wait}分（待機 {oldWait}分）・交 {exchange}分（待・交だけ間の分が増えるはず）");
            }
            else need(false, "見本の行路表に 例1（入換で始まる行路）がない");

            // 休憩の行の備考の読み方: 記号と分数だけを間の種類にし、手で書いた備考は休憩のまま
            foreach (var (note, want) in new[] { ("27分", "休憩"), ("仮眠", "休憩"), ("待ち合わせ", "休憩"), ("交代休憩", "休憩"), ("待16分", "待"), ("待機16分", "待"),
                         ("交5分", "交"), ("換22分", "換"), ("渡り22分", "換"), ("待", "待") })
                need(DutyEdit.GapKindOf(note) == want, $"備考「{note}」が {DutyEdit.GapKindOf(note)}（{want} のはず）");
            foreach (var (kind, want) in new[] { ("自動", ""), ("-", ""), ("待機", "待"), ("渡り", "換"), ("交", "交"), ("x", null) })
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
        }
        finally
        {
            try { temp.Delete(true); } catch { /* 消せなくてもよい */ }
        }
    }
}
