using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Physics.Systems;

/// Bike balance (GTA SA CBike): after the wheels pushed, steer the roll toward the lean the asked-for turn needs
/// (tan lean = speed x yaw rate / g), PD on the roll about the bike's forward axis; upright near standstill.
/// Writes velocities into the physics world like OwnCarSystem (same tick, runs inside netcode prediction).
[BurstCompile]
[UpdateInGroup(typeof(PhysicsSystemGroup))]
[UpdateAfter(typeof(OwnCarSystem))]
[UpdateBefore(typeof(PhysicsSimulationGroup))]
public partial struct BikeLeanSystem : ISystem
{
    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        if (!SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pwGuard) || pwGuard.PhysicsWorldIndex.Value != 0) return; // not in the ragdoll world clone
        state.CompleteDependency();
        ref var world = ref SystemAPI.GetSingletonRW<PhysicsWorldSingleton>().ValueRW.PhysicsWorld;
        float dt = SystemAPI.Time.DeltaTime;
        float g = SystemAPI.TryGetSingleton<PhysicsStep>(out var step) ? math.length(step.Gravity) : 9.81f;
        var mvs = world.MotionVelocities;
        foreach (var (st, h, b, e) in SystemAPI.Query<RefRO<VehicleState>, RefRO<VehicleHandling>, RefRO<BikeHandling>>().WithAll<Simulate>().WithEntityAccess())
        {
            int rb = world.GetRigidBodyIndex(e);
            if (rb < 0 || rb >= world.NumDynamicBodies) continue;
            var md = world.MotionDatas[rb];
            var mv = mvs[rb];
            var bh = b.ValueRO;
            var rot = world.Bodies[rb].WorldFromBody.rot;
            float3 up = math.rotate(rot, math.up()), fwd = math.rotate(rot, new float3(0, 0, 1)), right = math.rotate(rot, new float3(1, 0, 0));
            float3 fwdFlat = math.normalizesafe(new float3(fwd.x, 0, fwd.z), new float3(0, 0, 1));
            float3 rightFlat = math.cross(math.up(), fwdFlat);
            float lean = math.asin(math.clamp(math.dot(up, rightFlat), -1f, 1f));            // + = leaning right
            float3 w = math.rotate(md.WorldFromMotion.rot, mv.AngularVelocity);
            float vf = math.dot(mv.LinearVelocity, fwdFlat);
            float steer = VehicleSteerFilterSystem.SteerRadians(h.ValueRO, st.ValueRO.SteerSmoothed, math.abs(vf));
            float wheelbase = h.ValueRO.WheelZFront - h.ValueRO.WheelZRear;
            float yawRate = vf * math.tan(steer) / math.max(0.3f, wheelbase);                 // + = turning right
            float maxLean = math.radians(bh.LeanMaxDeg);
            float target = math.clamp(math.atan(vf * yawRate / g), -maxLean, maxLean) * math.saturate(math.abs(vf) / math.max(0.1f, bh.UprightSpeed));
            float leanRate = -math.dot(w, fwd);                                                // roll about +fwd leans left
            float acc = bh.LeanKp * (target - lean) - bh.LeanKd * leanRate;
            w -= fwd * acc * dt;
            if (st.ValueRO.GroundedMask != 0)
            {   // no endless wheelies / stoppies yet: damp pitch on the ground
                float pr = math.dot(w, right);
                w -= right * pr * math.saturate(bh.PitchKd * dt);
            }
            mv.AngularVelocity = math.rotate(math.inverse(md.WorldFromMotion.rot), w);
            mvs[rb] = mv;
        }
    }
}

/// Boat backend (GTA CBuoyancy + boat handling): six hull points sample the water volumes (static trigger bodies tagged
/// CharAct.WaterTag, like swimming); each pushes up by its depth (spring sized so the hull sits at Draft) with damping;
/// water drag along / across / up the hull; prop thrust only while the prop is under water; the rudder yaws with the
/// flow plus prop wash. GroundedMask = wet points (ChassisAssist then skips its airborne stabilise while afloat).
[BurstCompile]
[UpdateInGroup(typeof(PhysicsSystemGroup))]
[UpdateAfter(typeof(OwnCarSystem))]
[UpdateBefore(typeof(PhysicsSimulationGroup))]
public partial struct BoatSystem : ISystem
{
    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        if (!SystemAPI.TryGetSingleton<PhysicsWorldSingleton>(out var pwGuard) || pwGuard.PhysicsWorldIndex.Value != 0) return; // not in the ragdoll world clone
        state.CompleteDependency();
        ref var world = ref SystemAPI.GetSingletonRW<PhysicsWorldSingleton>().ValueRW.PhysicsWorld;
        float dt = SystemAPI.Time.DeltaTime;
        float g = SystemAPI.TryGetSingleton<PhysicsStep>(out var step) ? math.length(step.Gravity) : 9.81f;
        var mvs = world.MotionVelocities;
        var hits = new NativeList<RaycastHit>(8, Allocator.Temp);
        foreach (var (st, inp, b, tag, e) in SystemAPI.Query<RefRW<VehicleState>, RefRO<VehicleInput>, RefRO<BoatHandling>, RefRO<VehicleBackendTag>>().WithAll<Simulate>().WithEntityAccess())
        {
            if (tag.ValueRO.Backend != VehicleBackend.Boat) continue;
            int rb = world.GetRigidBodyIndex(e);
            if (rb < 0 || rb >= world.NumDynamicBodies) continue;
            var md = world.MotionDatas[rb];
            var mv = mvs[rb];
            var bh = b.ValueRO;
            var xf = world.Bodies[rb].WorldFromBody;
            float3 up = math.rotate(xf.rot, math.up()), fwd = math.rotate(xf.rot, new float3(0, 0, 1)), right = math.rotate(xf.rot, new float3(1, 0, 0));
            float3 com = md.WorldFromMotion.pos;
            float mass = mv.InverseMass > 0 ? 1f / mv.InverseMass : 500f;
            float k = mass * g / (6f * math.max(0.02f, bh.Draft));
            float3 w = math.rotate(md.WorldFromMotion.rot, mv.AngularVelocity);
            float3 linImp = 0, angImpW = 0;
            int wet = 0; float sub = 0;
            for (int i = 0; i < 6; i++)
            {
                float lx = (i & 1) == 0 ? -bh.HullHalf.x * 0.8f : bh.HullHalf.x * 0.8f;
                int row = i >> 1;
                float lz = row == 0 ? bh.HullHalf.z * 0.8f : row == 1 ? 0f : -bh.HullHalf.z * 0.8f;
                float3 p = math.transform(xf, new float3(lx, -bh.HullHalf.y, lz));
                if (!WaterAt(ref world, ref hits, p, out float surface)) continue;
                float d = math.min(surface - p.y, 2f * bh.HullHalf.y);
                if (d <= 0f) continue;
                wet |= 1 << i; sub += d / (2f * bh.HullHalf.y);
                float3 v = mv.LinearVelocity + math.cross(w, p - com);
                float f = math.max(0f, k * d - bh.PointDamp * v.y);
                float3 imp = new float3(0, f * dt, 0);
                linImp += imp; angImpW += math.cross(p - com, imp);
            }
            mv.ApplyLinearImpulse(linImp);
            mv.ApplyAngularImpulse(math.rotate(math.inverse(md.WorldFromMotion.rot), angImpW));
            w = math.rotate(md.WorldFromMotion.rot, mv.AngularVelocity);
            sub /= 6f;
            if (wet != 0)
            {
                float s = math.saturate(sub * 3f);
                float3 v = mv.LinearVelocity;
                float vf = math.dot(v, fwd), vs = math.dot(v, right), vu = math.dot(v, up);
                v -= fwd * vf * math.saturate(bh.DragFwd * dt * s) + right * vs * math.saturate(bh.DragSide * dt * s) + up * vu * math.saturate(bh.DragUp * dt * s);
                w *= 1f - math.saturate(bh.AngDrag * dt * s);
                float3 prop = math.transform(xf, new float3(0, bh.PropY, bh.PropZ));
                if (WaterAt(ref world, ref hits, prop, out float ps) && ps > prop.y)
                {   // the prop bites: thrust along the hull (flat), rudder with the flow and the wash
                    float thr = math.clamp(inp.ValueRO.Throttle, -1f, 1f);
                    float3 fwdFlat = math.normalizesafe(new float3(fwd.x, 0, fwd.z), fwd);
                    float r = math.saturate(math.abs(vf) / math.max(1f, bh.TopSpeed));
                    float force = thr > 0f ? thr * bh.Thrust * (1f - r * r) : thr * bh.Reverse;
                    v += fwdFlat * force * dt / mass;
                    float steer = math.clamp(st.ValueRO.SteerSmoothed, -1f, 1f);
                    w += up * steer * (bh.Rudder * vf + bh.RudderIdle * thr) * dt;
                    w -= right * bh.BowLift * math.max(0f, thr) * math.saturate(vf / 8f) * dt;   // nose up when planing
                }
                mv.LinearVelocity = v;
            }
            mv.AngularVelocity = math.rotate(math.inverse(md.WorldFromMotion.rot), w);
            mvs[rb] = mv;
            st.ValueRW.GroundedMask = wet;
            st.ValueRW.Compression = 0;
        }
    }

    /// Top of the water volume above or around p (static trigger bodies tagged CharAct.WaterTag), within 4 m up / 1 m down.
    public static bool WaterAt(ref PhysicsWorld world, ref NativeList<RaycastHit> hits, float3 p, out float surface)
    {
        surface = 0; hits.Clear();
        world.CastRay(new RaycastInput { Start = p + new float3(0, 4f, 0), End = p - new float3(0, 1f, 0), Filter = CollisionFilter.Default }, ref hits);
        bool any = false;
        foreach (var h in hits)
            if (h.RigidBodyIndex >= world.NumDynamicBodies && h.Material.CollisionResponse == CollisionResponsePolicy.RaiseTriggerEvents
                && (h.Material.CustomTags & CharAct.WaterTag) != 0 && (!any || h.Position.y > surface)) { surface = h.Position.y; any = true; }
        return any;
    }
}
