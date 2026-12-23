using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>引き継ぎの会話の1組。Old は乗ってきた人、New は交代する人、Riders は会話に加わる添乗（どれも接続ID）。
/// Train は乗ってきた列車の運転士。InRange は、停止位置の前後 <see cref="HandoverTalk.Range"/> m にいて、会話と交代ができるか（false なら、同じ軌道回路に入ってきただけ）。</summary>
public sealed record HandoverPair(CrewRole Role, string Old, string New, IReadOnlyList<string> Riders, string Train, bool InRange);

/// <summary>
/// 駅で交代する運転士どうし・車掌どうしの会話の組み合わせ（ダイヤ運転中だけ）。
/// ・同じ運行番号の列車で、同じ軌道回路にいて、乗ってきた列車の先頭が停止位置の前後 <see cref="Range"/> m にいる間だけ話せる（<see cref="HandoverPair.InRange"/>）
///   （範囲は乗ってきた側の距離で見る。交代する側は、シナリオの始まりの駅までの距離がゲームから取れるとは限らないので、同じ回路で止まっているかで見る）
/// ・運転士: 在線に出ている運転士と、「交代前」の出現待ちの運転士
/// ・車掌: その列車に許可されて乗っている車掌と、同じ場所で始めた、その列車には乗っていない車掌（運転士に断られた人は除く）
/// ・会話に対応していない古いクライアントは候補にしない
/// ・1人は1組だけ（交代する人が2人以上いれば、先に参加した人）。運転画面にいる添乗も話せる。乗客と、交代を終えて追従している人は入れない。駅係員は候補にしない
/// </summary>
public static class HandoverTalk
{
    /// <summary>会話できる範囲（停止位置の前後。m）。</summary>
    public const float Range = 20;

    /// <summary>この速さ（km/h）より遅ければ止まっているとみなす。</summary>
    private const float StoppedKmh = 1;

    public static bool InRange(float? remaining) => remaining is { } r && Math.Abs(r) <= Range;

    /// <summary>会話と交代ができる位置にいるか。停止位置が分からなくても、交代したばかりで止まっていればよい。</summary>
    private static bool Talks(PlayerInfo p) => InRange(p.StopRemaining) || p.TookOver && Math.Abs(p.ReportedSpeed) < StoppedKmh;

    /// <param name="players">参加者（<see cref="PlayerRegistry.Snapshot()"/>）</param>
    /// <param name="conductors">車掌（<see cref="CrewRelay.Conductors"/>）</param>
    /// <param name="riders">添乗（<see cref="CrewRelay.Riders"/>）</param>
    /// <param name="approved">社員番号の人が、その列番に許可されて乗っている車掌か</param>
    /// <param name="declined">社員番号の人が、その列番の運転士に断られた車掌か</param>
    /// <param name="sameRun">2つの列番が、同じ編成で走る同じ運行番号か</param>
    public static List<HandoverPair> Find(IReadOnlyList<PlayerInfo> players, IReadOnlyList<ConductorInfo> conductors, IReadOnlyList<ConductorInfo> riders,
        Func<string, string, bool> approved, Func<string, string, bool> declined, Func<string, string, bool> sameRun)
    {
        var pairs = new List<HandoverPair>();
        var conductorIds = conductors.Select(c => c.ConnectionId).ToHashSet(); // 自動運転の車掌は参加者にも入っているが、運転士とは数えない
        var arrived = players.Where(p => !PlayerRegistry.IsVirtual(p.ConnectionId) && !conductorIds.Contains(p.ConnectionId)
                                         && p.HandoverTalk && p.CountsAsOnTrack && p.AppearReason == null)
            .OrderByDescending(Talks).ThenBy(p => p.JoinedUtc).ToList();
        if (arrived.Count == 0) return pairs;

        // 乗客と、交代を終えて追従している前の乗務員（FollowTrain）は入れない
        List<string> Riders(string oldTrain, string newTrain) =>
            riders.Where(r => !r.Passenger && r.InGame && r.FollowTrain == null && r.TrainNumber.Length > 0 && (r.TrainNumber == oldTrain || r.TrainNumber == newTrain)).Select(r => r.ConnectionId).ToList();

        var used = new HashSet<string>();
        var waiting = players.Where(p => p.HandoverTalk && !conductorIds.Contains(p.ConnectionId) && p.InGame && p.TrainNumber.Length > 0 && p.AppearReason?.StartsWith(PlayerRegistry.HandoverPrefix, StringComparison.Ordinal) == true
                                         && Math.Abs(p.ReportedSpeed) < StoppedKmh).OrderBy(p => p.JoinedUtc).ToList();
        foreach (var old in arrived)
        {
            var inRange = Talks(old);
            var next = waiting.FirstOrDefault(w => !used.Contains(w.ConnectionId) && sameRun(old.TrainNumber, w.TrainNumber) && w.TrackCircuits.Any(old.TrackCircuits.Contains));
            if (next != null)
            {
                used.Add(next.ConnectionId);
                pairs.Add(new HandoverPair(CrewRole.Driver, old.ConnectionId, next.ConnectionId, Riders(old.TrainNumber, next.TrainNumber), old.ConnectionId, inRange));
            }

            if (conductors.FirstOrDefault(c => c.HandoverTalk && c.InGame && !used.Contains(c.ConnectionId) && c.TrainNumber == old.TrainNumber && c.CrewId.Length > 0 && approved(c.CrewId, old.TrainNumber)) is not { } from) continue;
            var to = conductors.Where(c => c.ConnectionId != from.ConnectionId && c.CrewId != from.CrewId && c.HandoverTalk && c.InGame && c.TrainNumber.Length > 0 && !used.Contains(c.ConnectionId)
                                           && !declined(c.CrewId, c.TrainNumber) && sameRun(old.TrainNumber, c.TrainNumber) && c.TrackCircuits.Any(old.TrackCircuits.Contains))
                .OrderBy(c => c.JoinedUtc).FirstOrDefault();
            if (to == null) continue;
            used.Add(from.ConnectionId);
            used.Add(to.ConnectionId);
            pairs.Add(new HandoverPair(CrewRole.Conductor, from.ConnectionId, to.ConnectionId, Riders(old.TrainNumber, to.TrainNumber), old.ConnectionId, inRange));
        }

        return pairs;
    }
}
