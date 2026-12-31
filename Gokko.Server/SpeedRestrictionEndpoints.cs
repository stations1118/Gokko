using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>速度規制（司令用管理画面）。駅構内か駅間に、向きと速度を決めて出す。</summary>
public static class SpeedRestrictionEndpoints
{
    /// <param name="Place">駅構内は駅ID（"TH64"）、駅間は2駅（"TH64-TH65"）。</param>
    /// <param name="Dir">"上り"・"下り"・"両方"（省くと両方）。駅構内はいつも両方。</param>
    public sealed record SpeedRestrictionRequest(string? Place, string? Dir, int? Kmh, string? Reason);

    public sealed record SpeedRestrictionRemoveRequest(long Id);

    /// <summary>司令用管理画面・管理画面・司令員の画面のグループ（認証はグループのもの）に足す。</summary>
    public static void MapSpeedRestrictions(this RouteGroupBuilder g)
    {
        g.MapGet("/speed-restrictions", (SpeedRestrictions speeds) => Results.Ok(new
        {
            rules = speeds.List().Select(r => new
            {
                id = r.Id, label = speeds.PlaceName(r.Zone), place = speeds.PlaceId(r.Zone), dir = r.Dir?.Label() ?? "両方",
                kmh = r.Kmh, reason = r.Reason, since = r.StartedGameTime
            }),
            places = speeds.Zones().Select(z => new { id = speeds.PlaceId(z), name = speeds.PlaceName(z), section = z % 2 != 0 })
        }));

        g.MapPost("/speed-restrictions/add", (SpeedRestrictionRequest req, HttpRequest http, SpeedRestrictions speeds, GameClock clock, CrewRoster crew, ResponseCache cache) =>
        {
            if (speeds.ZoneOfPlace(req.Place) is not { } zone) return Results.BadRequest(new { message = "場所を選んでください" });
            if (req.Dir is not (null or "" or "上り" or "下り" or "両方")) return Results.BadRequest(new { message = "両方・上り・下りから選んでください" });
            Dir? dir = req.Dir switch { "上り" => Dir.Up, "下り" => Dir.Down, _ => null };
            var (rule, error) = speeds.Add(zone, dir, req.Kmh ?? 0, req.Reason, clock.NowText, DiaChangeEndpoints.IssuerOf(http, crew));
            if (rule == null) return Results.BadRequest(new { message = error });
            cache.Clear();
            return Results.Ok(new { ok = true, id = rule.Id });
        });

        g.MapPost("/speed-restrictions/remove", (SpeedRestrictionRemoveRequest req, HttpRequest http, SpeedRestrictions speeds, CrewRoster crew, ResponseCache cache) =>
        {
            if (!speeds.Remove(req.Id, DiaChangeEndpoints.IssuerOf(http, crew))) return Results.NotFound(new { message = "その速度規制はもうありません" });
            cache.Clear();
            return Results.Ok(new { ok = true });
        });
    }
}
