using Gokko.Server.Services;
using Microsoft.Data.Sqlite;

namespace Gokko.Tests;

/// <summary>
/// 出勤簿の車掌の出勤（CrewRoster.AttendAsConductor）。行路表を読み、一時フォルダの名簿で確かめる（サーバーは起動しない）。--data で見る。
///  ・車掌だけで出勤・退勤できる。運転士が先でも車掌が先でもよい。1つの行路の車掌は1人（先着）
///  ・同じ人は運転士と車掌を二重にできない。車掌の出勤は、運転士の担当・出勤の一覧に入らない
///  ・読み直しても残る。車掌の表がない保存データと、表を知らない版で人を消したあとのデータも読める
/// </summary>
public static class ConductorAttendCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try { Check(root, Need); }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"出勤簿の車掌の出勤: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static void Check(string root, Action<bool, string> need)
    {
        var dir = Path.Combine(root, "Gokko.Server", "Data");
        var temp = Directory.CreateTempSubdirectory("gokko-conductor-");
        try
        {
            var data = GameData.Load(dir);
            var rail = RailData.Load(dir, data.Line);
            File.Copy(Path.Combine(dir, DutyRoster.FileName), Path.Combine(temp.FullName, DutyRoster.FileName));
            var roster = DutyRoster.Load(temp.FullName, rail);
            var first = roster.Duties[0];
            var trains = first.Items.Where(x => x.Kind != "休憩").Select(x => x.Train).ToHashSet();
            var second = roster.Duties.First(d => d.Id != first.Id && !d.Items.Any(x => trains.Contains(x.Train)));

            var crew = new CrewRoster(temp.FullName);
            string Add(string name) => crew.AddUser(name, CrewRoster.JoinYears.To, CrewRoster.Depots[0], null).Id!;
            var (driver, guard, other) = (Add("運転する人"), Add("車掌の人"), Add("あとの人"));

            // 車掌だけで出勤できる。運転士の担当・出勤には入らない
            need(crew.AttendAsConductor(guard, first.Id, roster).Ok != null, "運転士がいない行路に車掌で出勤できない");
            need(crew.ConductorDutyOf(guard) == first.Id, "車掌の行路が残らない");
            need(crew.AssignedTo(first.Id) == null && crew.DutiesOf(guard).Count == 0 && crew.AttendedAt(guard) == null
                 && !crew.Attended().ContainsKey(guard) && crew.AttendedDuties().Count == 0, "車掌の出勤が運転士の担当・出勤に混ざる");
            need(crew.PickableDuties(roster).Contains(first.Id), "車掌がいると運転士の枠を選べない");
            need(!crew.PickableConductorDuties(roster).Contains(first.Id), "車掌のいる行路が、車掌で選べるままになっている");

            // 同じ行路の取り合いは先着。同じ人は二重にできない
            need(crew.AttendAsConductor(other, first.Id, roster).Error != null, "同じ行路の車掌が2人になる");
            need(crew.AttendAsConductor(guard, second.Id, roster).Error != null, "車掌が2つの行路に出勤できる");
            need(crew.AttendWithDuty(guard, second.Id, roster).Error != null, "車掌が運転士として行路を選べる");
            need(crew.Attend(guard, roster).Error != null, "車掌がタブレットの出勤で運転士になる");
            need(crew.TakeTrain(guard, trains.First(), roster).Ok is { Assigned: null } && crew.DutiesOf(guard).Count == 0, "車掌が列番を入れて開くと運転士になる");
            need(crew.Assign(second.Id, guard) != null && crew.AssignedTo(second.Id) == null, "勤怠管理で車掌に行路を割り当てられる");
            need(crew.SetAttend(guard, true) != null && crew.AttendedAt(guard) == null, "勤怠管理で車掌に運転士の出勤が付く");

            // 列車が重なる行路は、ほかの車掌が選べない
            if (roster.Duties.FirstOrDefault(d => d.Id != first.Id && d.Items.Any(a => first.Items.Any(b => a.Kind != "休憩" && a.Kind != "便乗"
                    && b.Kind != "休憩" && b.Kind != "便乗" && a.Train == b.Train && roster.Overlaps(a, b)))) is { } overlap)
                need(!crew.PickableConductorDuties(roster).Contains(overlap.Id) && crew.AttendAsConductor(other, overlap.Id, roster).Error != null,
                    "列車が重なる行路を、2人の車掌が持てる");
            need(crew.FollowTrain(guard, trains.First(), roster) == null && crew.DutiesOf(guard).Count == 0, "車掌が運転すると担当が付く");
            need(crew.AutoAssignAttended(roster).All(x => x.User != guard), "車掌が自動割り当ての対象になる");

            // 車掌が先のあとに運転士。運転士は車掌で出勤できない
            need(crew.AttendWithDuty(driver, first.Id, roster).Ok != null, "車掌のいる行路に運転士で出勤できない");
            need(crew.AttendAsConductor(driver, second.Id, roster).Error != null, "運転士が車掌でも出勤できる");

            // 読み直しても残る
            var reloaded = new CrewRoster(temp.FullName);
            need(reloaded.ConductorDutyOf(guard) == first.Id && reloaded.AssignedTo(first.Id) == driver, "読み直すと出勤が変わる");

            // 退勤は車掌の出勤だけを外す（同じ行路の運転士は残る）。運転士が先でも車掌で出勤できる
            need(reloaded.Leave(guard).Released is { } released && released.Contains(first.Id), "車掌が退勤できない");
            need(reloaded.ConductorDutyOf(guard) == null && reloaded.AssignedTo(first.Id) == driver, "車掌の退勤で運転士の担当が変わる");
            need(reloaded.AttendAsConductor(other, first.Id, roster).Ok != null, "運転士のいる行路に車掌で出勤できない");
            need(new CrewRoster(temp.FullName).ConductorDutyOf(guard) == null, "退勤が保存されない");

            // この表を知らない版で運転士になった人は、運転士を優先する
            Sql(temp.FullName, $"INSERT INTO conductor_attendance (user_id, duty, utc) VALUES ('{driver}', '{second.Id}', '2026-01-01T00:00:00.0000000Z')");
            need(new CrewRoster(temp.FullName).ConductorDutyOf(driver) == null, "運転士の人が車掌としても読まれる");

            // 社員番号の変更・行路番号の変更・行路の作り直し・削除
            var renamed = new CrewRoster(temp.FullName);
            var info = renamed.InfoOf(other)!;
            var newId = "99999999";
            need(renamed.Update(other, newId, info.Name, info.JoinYear, info.Depot) == null
                 && new CrewRoster(temp.FullName).ConductorDutyOf(newId) == first.Id, "社員番号を変えると車掌の出勤が移らない");
            renamed.RenameDuty(first.Id, "試車");
            need(new CrewRoster(temp.FullName).ConductorDutyOf(newId) == "試車", "行路番号を変えると車掌の出勤が移らない");
            need(renamed.Update(newId, other, info.Name, info.JoinYear, info.Depot) == null, "社員番号を戻せない");
            renamed.ClearAssignments();
            need(new CrewRoster(temp.FullName).Conductors().Count == 0, "行路の作り直しで車掌が残る");
            renamed.AttendAsConductor(guard, second.Id, roster);
            renamed.RemoveUser(guard);
            need(new CrewRoster(temp.FullName).Conductors().Count == 0, "消した人の車掌の出勤が残る");
            guard = renamed.AddUser("車掌の人", CrewRoster.JoinYears.To, CrewRoster.Depots[0], null).Id!;
            reloaded = new CrewRoster(temp.FullName);
            reloaded.AttendWithDuty(driver, first.Id, roster);

            // 全員の出勤を外すと、車掌も外れる
            reloaded.ClearAttendance();
            need(new CrewRoster(temp.FullName).Conductors().Count == 0, "全員の出勤を外しても車掌が残る");

            // 表を知らない版で人を消したあとのデータ（車掌の行だけが残る）も読める
            reloaded.AttendAsConductor(other, first.Id, roster);
            Sql(temp.FullName, $"DELETE FROM users WHERE id = '{other}'");
            var orphan = new CrewRoster(temp.FullName);
            need(orphan.Conductors().Count == 0 && orphan.InfoOf(driver) != null, "消した人の車掌の行が読まれる");

            // 車掌の表がない保存データ（この版より前）も読める
            Sql(temp.FullName, "DROP TABLE conductor_attendance");
            var old = new CrewRoster(temp.FullName);
            need(old.InfoOf(guard) != null && old.Conductors().Count == 0, "車掌の表がないデータを読めない");
            need(old.AttendAsConductor(guard, first.Id, roster).Ok != null
                 && new CrewRoster(temp.FullName).ConductorDutyOf(guard) == first.Id, "古いデータを読んだあと、車掌の出勤が保存されない");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            temp.Delete(true);
        }
    }

    private static void Sql(string dir, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dir, CrewRoster.DatabaseFileName), ForeignKeys = true
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
