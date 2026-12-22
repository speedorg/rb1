using SuperConsole;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

/// Car wreck console command (looking at the fire / smoke effects without shooting a car), and a fixed camera for frames.
public static partial class ViceConsole
{
    static void RegisterCar(ConsoleService c)
    {
        c.Register("car.burn", "The nearest car (30 m) starts smoking (smoke) or burning: it explodes after the fuse (default).", "car.burn [smoke|fire]", 0, 1,
            ConsoleScope.Authority, ConsoleCommandFlags.Cheat, (_, a) => CarBurn(a.Count > 0 && a[0] == "smoke"));
        c.Register("cam.at", "Fix the main camera at x y z looking at yaw pitch (deg); cam.at off gives it back.", "cam.at <x> <y> <z> <yaw> <pitch> | cam.at off", 1, 5,
            ConsoleScope.Local, ConsoleCommandFlags.None, (_, a) => CamAt(a));
    }

    static ConsoleCommandResult CamAt(System.Collections.Generic.IReadOnlyList<string> a)
    {
        var cam = UnityEngine.Camera.main;
        if (cam == null) return Err("no main camera");
        var brain = cam.GetComponent<Unity.Cinemachine.CinemachineBrain>();
        if (a[0] == "off") { if (brain != null) brain.enabled = true; return Ok("camera free"); }
        if (a.Count < 5) return Err("cam.at <x> <y> <z> <yaw> <pitch>");
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        float F(int i) => float.Parse(a[i], ci);
        if (brain != null) brain.enabled = false;
        cam.transform.SetPositionAndRotation(new UnityEngine.Vector3(F(0), F(1), F(2)), UnityEngine.Quaternion.Euler(F(4), F(3), 0));
        cam.farClipPlane = UnityEngine.Mathf.Max(cam.farClipPlane, 2500f);
        return Ok($"camera at {F(0)} {F(1)} {F(2)}");
    }

    static ConsoleCommandResult CarBurn(bool smoke)
    {
        if (!Caller(out var em, out var p, out _, out uint tick)) return Err("no caller player on the server");
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<ViceCar>(), ComponentType.ReadOnly<CarHealth>(), ComponentType.ReadOnly<LocalTransform>());
        using var es = q.ToEntityArray(Allocator.Temp);
        Entity best = Entity.Null; float bd = 30f;
        foreach (var e in es)
        {
            if (em.GetComponentData<CarHealth>(e).State >= CarFire.Burning) continue;
            float d = math.distance(em.GetComponentData<LocalTransform>(e).Position, p);
            if (d < bd) { bd = d; best = e; }
        }
        if (best == Entity.Null) return Err("no car within 30 m that is not burning");
        var h = em.GetComponentData<CarHealth>(best);
        var row = CarWreck.Row;
        float dmg = smoke ? math.max(0f, h.Health - row.health * row.smokeAt * 0.8f) : h.Health;
        CarWreck.Damage(em, best, dmg, s_Caller, tick, "console");
        h = em.GetComponentData<CarHealth>(best);
        return Ok($"car {best.Index} at {bd:0.0} m: health {h.Health:0}, state {h.State}");
    }
}
