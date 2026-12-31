namespace Gokko.Server.Services;

/// <summary>
/// お客様向けの列車走行位置に出す編成。車両運用の割り当てから作り、編成番号は出さない。
/// Cars は車両ごとの形式名（割り当ての順）、Formation は簡易表記（「5500形+5300形」。同じ形式が続くところは1回だけ）。
/// 割り当てがなければ、Cars は空で Formation は null。
/// </summary>
public sealed record PassengerCars(string[] Cars, string? Formation)
{
    public static PassengerCars Of(CarAssignment? assign)
    {
        if (assign is not { Parts.Count: > 0 }) return new([], null);
        var parts = assign.Parts.Select(p => (Name: Name(p.Model), p.Cars)).ToList();
        var cars = parts.SelectMany(p => Enumerable.Repeat(p.Name, p.Cars)).ToArray();
        return new(cars, string.Join("+", parts.Where((p, i) => i == 0 || p.Name != parts[i - 1].Name).Select(p => p.Name)));
    }

    public static PassengerCars Of(CarAssignment? partner, CarAssignment? own) =>
        partner is { Parts.Count: > 0 } && own is { Parts.Count: > 0 }
            ? Of(own with { Parts = [.. partner.Parts, .. own.Parts] }) // 増結車が先頭側（ダイヤの「前2増」）
            : Of(own);

    /// <summary>
    /// 列車 train に増結車が付く区間。増結車は「連」＋親の列番、解結は「解」＋元の列車で、その間は親と同じ運行番号の列車を始発の順に見る
    /// （後運用がつながっていない所があるので、後運用はたどらない）。解がなければ運行の終わりまで。付かない列車は null。
    /// </summary>
    public static Coupling? CouplingOf(RailData rail, string train)
    {
        if (rail.DiaOf(train) is not { Unyo: { } unyo } dia) return null;
        var all = rail.Dia;
        var start = Start(dia);
        foreach (var join in all.Values.Where(d => d.Number.StartsWith('連')))
        {
            if (!all.TryGetValue(join.Number[1..], out var parent) || parent.Unyo != unyo) continue;
            var from = Start(parent);
            var split = all.Values.Where(q => q.Unyo == unyo && Start(q) >= from && all.TryGetValue("解" + q.Number, out var s) && s.Unyo == join.Unyo)
                .OrderBy(Start).FirstOrDefault();
            var isParent = dia.Number == parent.Number;
            var isSplit = split != null && dia.Number == split.Number;
            if (!isParent && !isSplit && !(start > from && (split == null || start < Start(split)))) continue;
            return new(join.Number, join.Unyo, parent.Number,
                isParent ? join.Stops.LastOrDefault(s => s.StationId != null)?.StationId : null,
                isSplit ? all["解" + split!.Number].Stops.FirstOrDefault(s => s.StationId != null)?.StationId : null);
        }
        return null;

        static double Start(DiaTrain d) => d.Stops.Select(s => DiaTime.DaySec(s.Dep ?? s.Arr)).FirstOrDefault(t => t != null) ?? double.MaxValue;
    }

    /// <summary>
    /// 今、増結車が付いているか。連結する駅（AfterStation）は、着いて（または通り過ぎて）増結車の在線がなくなってから。
    /// 解結する駅（BeforeStation）は、着くか通り過ぎるか、解結した車両が現れるまで。
    /// </summary>
    public static bool IsCoupled(Coupling coupling, bool arrivedAfter, bool partnerRunning, bool arrivedBefore, bool splitRunning) =>
        (coupling.AfterStation == null || arrivedAfter && !partnerRunning)
        && (coupling.BeforeStation == null || !arrivedBefore && !splitRunning);

    /// <summary>車両運用の表の形式（「4000R形」「4500」「地下鉄車両」）の、お客様向けの名前。</summary>
    public static string Name(string model) => model.TrimEnd('形') switch
    {
        "3300V" => "3300形",
        "4000R" => "4000形(更新車)",
        "4000" => "4000形(未更新車)",
        "50000" => "50000形(VSL)",
        var m when m.EndsWith("車両") => m,
        var m => m + "形",
    };
}

/// <summary>列車の連結（PassengerCars.CouplingOf）。AfterStation はこの駅で増結してから、BeforeStation はこの駅で解結するまで（どちらも null なら全区間）。</summary>
public sealed record Coupling(string PartnerTrain, string? PartnerUnyo, string ParentTrain, string? AfterStation, string? BeforeStation);
