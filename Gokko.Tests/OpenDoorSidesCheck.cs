using Gokko.Client;

namespace Gokko.Tests;

/// <summary>車両モニターに出す、ドアが開いている側（OpenDoorSides.cs）。--data で見る。</summary>
public static class OpenDoorSidesCheck
{
    public static int Run()
    {
        var bad = new List<string>();
        void Is(OpenDoorSides d, bool left, bool right, string what)
        {
            if ((d.Left, d.Right) != (left, right)) bad.Add($"{what}: 左 {d.Left}・右 {d.Right}（正しくは 左 {left}・右 {right}）");
        }

        var d = new OpenDoorSides();
        d.Update(false, null, 0);
        Is(d, false, false, "開いているが、ホームのある側が分からない");
        d.Update(false, "None", 100);
        Is(d, false, false, "客扱いしない番線");
        d.Update(false, "Right", 200);
        Is(d, false, true, "シナリオの初めから開いている");
        d.Note("DoorClsRight", 300);
        d.Update(false, "Right", 400);
        Is(d, false, true, "閉まりきるまでは開");
        d.Update(true, "Right", 500);
        Is(d, false, false, "閉まりきった");

        d = new OpenDoorSides();
        d.Note("DoorOpnLeft", 1000);
        d.Update(true, "Right", 1100);
        Is(d, true, false, "開を押して、まだ動き出していない");
        d.Update(false, "Right", 1500);
        Is(d, true, false, "ホームの側より、扱った側を優先する");
        d.Update(true, "Right", 1600);
        Is(d, false, false, "動き出したあとの全部閉");

        d = new OpenDoorSides();
        d.Note("DoorOpnLeft", 1000);
        d.Update(true, "Right", 1000 + OpenDoorSides.OpenSettleMs);
        Is(d, false, false, "開が効かなかった");

        d = new OpenDoorSides();
        d.Update(false, "Left", 0);
        d.Note("DoorOpnRight", 100);
        d.Update(false, "Left", 200);
        Is(d, true, true, "両側を開けた");
        d.Note("DoorClsLeft", 300);
        d.Update(false, "Left", 400);
        Is(d, false, true, "片側だけ閉めた");
        d.Note("DoorClsRight", 500);
        d.Note("DoorOpnLeft", 600);
        d.Update(false, "Left", 700);
        Is(d, true, false, "閉めている途中で反対側を開けた");

        d = new OpenDoorSides();
        d.Update(false, "Left", 0);
        d.Note("DoorClsLeft", 100);
        d.Note("DoorClsRight", 100);
        d.Update(false, "Left", 200);
        Is(d, true, false, "閉を左右とも扱った（開いていたのは左だけ）");
        d.Clear();
        d.Note("DoorOpnRight", 300);
        d.Note("DoorOpnLeft", 300);
        Is(d, true, true, "運転画面を出たあとに、前の閉の扱いが残らない");

        d = new OpenDoorSides();
        d.Note("DoorClsLeft", 0);
        d.Update(false, null, 100);
        Is(d, false, false, "側が分からないまま閉を扱った");
        d.Note("DoorOpnLeft", 1000);
        d.Update(true, null, 1000 + OpenDoorSides.OpenSettleMs - 1);
        Is(d, true, false, "開を押して、動き出すのを待っている");

        // 運転台の車掌スイッチに出す側
        void Shown(OpenDoorSides o, string fallback, bool left, bool right, string what)
        {
            if (o.Shown(fallback) != (left, right)) bad.Add($"車掌スイッチ、{what}: {o.Shown(fallback)}（正しくは 左 {left}・右 {right}）");
        }
        d = new OpenDoorSides();
        d.Note("DoorOpnRight", 0);
        d.Update(false, null, 100);
        Shown(d, "Left", false, true, "シナリオの側が左でも、自動車掌が開けた右");
        d = new OpenDoorSides();
        d.Update(false, "Right", 0);
        Shown(d, "Left", false, true, "シナリオの側が左でも、入った番線のホームの側の右");
        d = new OpenDoorSides();
        d.Update(false, null, 0);
        Shown(d, "Left", true, false, "側が分からず、シナリオと同じ番線");
        Shown(d, "", true, true, "側も番線も分からない");

        Console.WriteLine($"ドアが開いている側: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }
}
