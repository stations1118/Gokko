namespace Gokko.Server.Services;

/// <summary>速度規制の運転通告券を、関係する列車の運転士・車掌に出す（2秒ごと）。</summary>
public sealed class SpeedRestrictionNotices(SpeedRestrictions speeds, PlayerRegistry players, CrewRelay crew, DiaNotices notices,
    LineMap line, ILogger<SpeedRestrictionNotices>? logger = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { Tick(); }
            catch (Exception ex) { logger?.LogError(ex, "速度規制の通告券でエラー"); }
            try { await Task.Delay(Interval, stop); } catch (OperationCanceledException) { break; }
        }
    }

    public void Tick()
    {
        if (!speeds.HasTickets) return;
        var trains = new Dictionary<string, IReadOnlyCollection<int>>(StringComparer.Ordinal);
        void Add(string number, IReadOnlyCollection<int> zones)
        {
            var no = RailData.NormalizeTrain(number);
            if (no.Length > 0 && zones.Count > 0) trains.TryAdd(no, zones); // 運転士を先に入れる（同じ列番の車掌の分は足さない）
        }
        foreach (var p in players.Snapshot())
            if (!PlayerRegistry.IsVirtual(p.ConnectionId) && p.InGame && p.Mode == Gokko.Common.ShareMode.Shared) Add(p.TrainNumber, p.Zones);
        foreach (var c in crew.Conductors())
            if (c.InGame) Add(c.TrainNumber, line.ZonesOf(c.TrackCircuits));
        speeds.IssueTickets(trains, t => notices.IssueSpeed(t.Train, t.Line, speeds.UtcNow(), t.IssuedBy) != null);
    }
}
