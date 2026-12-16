using Gokko.Common;
using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>司令用管理画面の「トラブル」（空調装置故障。管理者・司令員が使う。/api/admin と /api/dia に同じものを付ける）。</summary>
public static class TroubleEndpoints
{
    public sealed record TriggerRequest(string? Train, int? Car, string? Cause);
    public sealed record IdRequest(long Id);
    public sealed record SettingsRequest(bool? Enabled, double? EveryDays, Dictionary<string, int>? Days, double? Outside, bool? OutsideAuto);

    public static void MapTroubleEndpoints(this RouteGroupBuilder g)
    {
        g.MapGet("/trouble", (TrainFaults faults, CarMonitors monitors) =>
        {
            MonitorData data;
            bool manual;
            lock (monitors.Lock) { data = monitors.Data; manual = data.Outside != null; }
            bool enabled; double every;
            lock (monitors.Lock) { enabled = data.RandomEnabled; every = data.EveryDays; }
            return Results.Ok(new
            {
                faults = faults.List().Select(f => new
                {
                    id = f.Id, train = f.Train, unyo = f.Unyo, set = f.Set, car = f.Car, cause = f.Repaired ? f.Cause : "", days = f.Days, // 原因は、修繕へ回すまで出さない
                    stage = f.Stage.ToString(), startedGameTime = f.StartedGameTime, repaired = f.Repaired
                }),
                trains = faults.Trains().Select(t => new { train = t.Train, unyo = t.Unyo, cars = t.Cars.Select(c => new { car = c.Car, set = c.Set }) }),
                random = new { enabled, everyDays = every },
                causes = TrainFaults.Causes.Select(c => new { name = c.Name, weight = c.Weight, days = faults.DaysOf(c.Name) }),
                outside = new { value = Math.Round(monitors.OutsideNow(), 1), manual }
            });
        });
        g.MapPost("/trouble/trigger", (TriggerRequest req, TrainFaults faults) =>
            string.IsNullOrWhiteSpace(req.Train) ? Results.BadRequest(new { message = "列車を選んでください" })
            : faults.TryTrigger(req.Train, req.Car, req.Cause, "司令用管理画面", out var error) ? Results.Ok(new { ok = true }) : Results.BadRequest(new { message = error }));
        g.MapPost("/trouble/lottery", (TrainFaults faults) =>
            faults.LotteryNow(out var error) ? Results.Ok(new { ok = true }) : Results.BadRequest(new { message = error }));
        g.MapPost("/trouble/repair", (IdRequest req, TrainFaults faults) =>
            faults.Repair(req.Id) is { } err ? Results.BadRequest(new { message = err }) : Results.Ok(new { ok = true }));
        g.MapPost("/trouble/clear", (IdRequest req, TrainFaults faults) =>
            faults.Clear(req.Id) is { } err ? Results.BadRequest(new { message = err }) : Results.Ok(new { ok = true }));
        g.MapPost("/trouble/settings", (SettingsRequest req, TrainFaults faults, CarMonitors monitors, IncidentManager incidents) =>
        {
            if (req.Outside is { } o && (double.IsNaN(o) || o < -10 || o > 45)) return Results.BadRequest(new { message = "外気温は -10〜45 で指定してください" });
            if (faults.Configure(req.Enabled, req.EveryDays, req.Days) is { } err) return Results.BadRequest(new { message = err });
            if (req.OutsideAuto == true || req.Outside != null || req.OutsideAuto == false)
                lock (monitors.Lock)
                {
                    var newValue = req.OutsideAuto == true ? null : req.Outside ?? monitors.Data.Outside;
                    if (newValue != monitors.Data.Outside)
                    {
                        monitors.Data.Outside = newValue;
                        monitors.Save();
                        incidents.Note(newValue is { } v ? $"外気温を {v:0.#} 度にした" : "外気温を自動にした");
                    }
                }

            return Results.Ok(new { ok = true });
        });
    }
}
