using System.Globalization;
using SuperConsole;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using ViceLife;

/// Game loop console commands (GameLoop.cs, Life/Police.cs).
public static partial class ViceConsole
{
    static void RegisterGameLoop(ConsoleService c)
    {
        var A = ConsoleScope.Authority; var L = ConsoleScope.Local;
        c.Register("money", "Add money to your player (default 1000).", "money [amount]", 0, 1, A, ConsoleCommandFlags.Cheat, (_, a) => Money(a.Count > 0 ? int.Parse(a[0], CultureInfo.InvariantCulture) : 1000));
        c.Register("wanted", "Set your wanted level 0..5 (Life heat).", "wanted <0..5>", 1, 1, A, ConsoleCommandFlags.Cheat, (_, a) => SetWanted(int.Parse(a[0], CultureInfo.InvariantCulture)));
        c.Register("save", "Save money and passed missions.", "save", 0, 0, A, ConsoleCommandFlags.None, (_, a) => SaveLoad(true));
        c.Register("load", "Load money and passed missions.", "load", 0, 0, A, ConsoleCommandFlags.None, (_, a) => SaveLoad(false));
        c.Register("mission", "Start mission n (1-based) where you stand.", "mission [n]", 0, 1, A, ConsoleCommandFlags.Cheat, (_, a) => StartMission(a.Count > 0 ? int.Parse(a[0], CultureInfo.InvariantCulture) : 1));
        c.Register("waypoint", "GPS waypoint on the minimap.", "waypoint <x> <z> | waypoint off", 1, 2, L, ConsoleCommandFlags.None, (_, a) =>
        {
            if (a[0] == "off") { ViceUI.WaypointAll(null); return Ok("waypoint off"); }
            if (a.Count < 2) return Err("waypoint <x> <z>");
            ViceUI.WaypointAll(new float3(F(a[0]), 0, F(a[1])));   // every local HUD's own waypoint (no static)
            return Ok($"waypoint {a[0]} {a[1]}");
        });
    }

    static ConsoleCommandResult Money(int n)
    {
        if (!Caller(out var em, out _, out _, out _)) return Err("no caller player on the server");
        var c = em.GetComponentData<Cash>(s_Caller); c.Value = math.max(0, c.Value + n); em.SetComponentData(s_Caller, c);
        return Ok($"cash {c.Value}");
    }

    /// Heat at the star threshold (SenseSystems HeatJob), seen by a cop just now (no cool-down for 20 s).
    static ConsoleCommandResult SetWanted(int stars)
    {
        if (!Caller(out var em, out var p, out _, out _)) return Err("no caller player on the server");
        if (!em.HasComponent<Pid>(s_Caller)) return Err("Life is off (-vice-life 0)");
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<SimClock>());
        var single = q.GetSingletonEntity(); float t = em.GetComponentData<SimClock>(single).T;
        int pid = em.GetComponentData<Pid>(s_Caller).Value;
        float heat = stars switch { <= 0 => 0, 1 => 1, 2 => 4, 3 => 7, 4 => 12, _ => 20 };
        var hb = em.GetBuffer<HeatRec>(single);
        int i = 0; for (; i < hb.Length; i++) if (hb[i].Offender == pid) break;
        if (i == hb.Length) hb.Add(new HeatRec { Offender = pid, CopSeenT = -1e9f, LastCrimeT = -1e9f });
        var r = hb[i]; r.Heat = heat; r.LastCrimeT = stars > 0 ? t : -1e9f; r.LastKnown = p; hb[i] = r;
        return Ok($"wanted {stars} (heat {heat})");
    }

    static ConsoleCommandResult SaveLoad(bool save)
    {
        if (!Caller(out var em, out _, out _, out _)) return Err("no caller player on the server");
        int nid = em.GetComponentData<GhostOwner>(s_Caller).NetworkId;
        var c = em.GetComponentData<Cash>(s_Caller); var m = em.GetComponentData<MissionState>(s_Caller); var pk = em.GetComponentData<PackageState>(s_Caller);
        var g = em.GetComponentData<Gun>(s_Caller);
        if (save) { GameLoopSave.Write(nid, c, m, pk, g); return Ok("saved " + GameLoopSave.PathFor(nid)); }
        if (!GameLoopSave.Read(nid, ref c, ref m, ref pk, ref g)) return Err("no save at " + GameLoopSave.PathFor(nid));
        em.SetComponentData(s_Caller, c); em.SetComponentData(s_Caller, m); em.SetComponentData(s_Caller, pk); em.SetComponentData(s_Caller, g);
        return Ok($"loaded: cash {c.Value}, missions passed mask {m.Passed}, packages {PackageRules.Count(pk)}, guns {g.Owned} reserve {g.Reserve1}/{g.Reserve2}/{g.Reserve3}");
    }

    static ConsoleCommandResult StartMission(int n)
    {
        if (!Caller(out var em, out _, out _, out _)) return Err("no caller player on the server");
        var d = GameLoopData.Get;
        if (n < 1 || n > d.missions.Length) return Err($"missions 1..{d.missions.Length}");
        var m = em.GetComponentData<MissionState>(s_Caller); m.Id = (byte)n; m.Step = 0; m.Reward = d.missions[n - 1].reward; em.SetComponentData(s_Caller, m);
        return Ok("mission " + d.missions[n - 1].title);
    }
}
