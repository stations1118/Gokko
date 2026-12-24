using Gokko.Client;

namespace Gokko.Tests;

/// <summary>車掌・添乗の車掌側のノッチを抑える速度（CrewSpeedCap.cs）。--data で見る。</summary>
public static class CrewSpeedCapCheck
{
    public static int Run()
    {
        var bad = new List<string>();
        void Is(float ats, float driver, bool catchUp, double max, double coast, double brake, string what)
        {
            var c = CrewSpeedCap.For(ats, 110, driver, catchUp);
            if (Math.Abs(c.Max - max) > 0.01 || Math.Abs(c.CoastAbove - coast) > 0.01 || Math.Abs(c.BrakeAbove - brake) > 0.01)
                bad.Add($"{what}: {c.Max}・{c.CoastAbove}・{c.BrakeAbove}（正しくは {max}・{coast}・{brake}）");
        }

        Is(110, 110, false, 105.5, 106, 108, "頭打ち照査・追いつかない寄せ方");
        Is(110, 110, true, 109, 109.5, 109.7, "頭打ち照査・運転士が 110");
        Is(110, 90, true, 105.5, 106, 108, "頭打ち照査・運転士が遅い");
        Is(85, 80, true, 84, 84.5, 84.7, "制限 80・運転士が制限いっぱい");
        Is(85, 77, true, 82, 82.5, 82.7, "制限 80・運転士より 5km/h まで");
        Is(85, 70, true, 80.5, 81, 83, "制限 80・運転士が遅い");
        Is(3000, 110, true, 997.5, 998, 1000, "ATS が見張っていない");
        Is(-1, 120, true, 108.5, 109, 111, "ATS の速度が読めない");

        foreach (var line in bad) Console.WriteLine("  " + line);
        Console.WriteLine(bad.Count == 0 ? "車掌の守る速度: 合格" : $"車掌の守る速度: {bad.Count} 件の失敗");
        return bad.Count == 0 ? 0 : 1;
    }
}
