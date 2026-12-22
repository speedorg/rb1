using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Physics;
using Unity.Physics.Extensions;
using Unity.Physics.Systems;
using Unity.Transforms;

// =====================================================================================
// PuppetMaster port, part 2: physical contacts become triggers, and joint projection after each step.
// =====================================================================================

/// Contacts between rig bodies and projectiles / car proxies (bodies whose material raises collision events) become
/// triggers on the owning character: a Contact (impulse measured by the solver, PuppetMaster's collision unpin) or a
/// Car (proxy velocity). Runs inside the ragdoll physics world, after the solver.
[UpdateInGroup(typeof(RagdollPhysicsGroup))]
[UpdateAfter(typeof(PhysicsSimulationGroup))]
[UpdateBefore(typeof(ExportPhysicsWorld))]
[BurstCompile]
public partial struct RagdollContactSystem : ISystem
{
    struct Hit { public Entity Body, Other; public float3 Impulse, Point; }

    [BurstCompile]
    struct Collect : ICollisionEventsJob
    {
        [ReadOnly] public ComponentLookup<RagdollBodyTag> Tags;
        [ReadOnly] public ComponentLookup<RagdollProjectile> Projectiles;
        [ReadOnly] public ComponentLookup<RagdollKinematicProxy> Proxies;
        [ReadOnly] public PhysicsWorld World;
        public NativeList<Hit> Out;

        public void Execute(CollisionEvent ev)
        {
            bool aRig = Tags.HasComponent(ev.EntityA), bRig = Tags.HasComponent(ev.EntityB);
            if (aRig == bRig) return;
            var other = aRig ? ev.EntityB : ev.EntityA;
            if (!Projectiles.HasComponent(other) && !Proxies.HasComponent(other)) return;
            var d = ev.CalculateDetails(ref World);
            // normal points from A to B: the impulse on B is +n·J, on A it is -n·J
            float3 imp = ev.Normal * d.EstimatedImpulse * (aRig ? -1f : 1f);
            Out.Add(new Hit { Body = aRig ? ev.EntityA : ev.EntityB, Other = other, Impulse = imp, Point = d.AverageContactPointPosition });
        }
    }

    public void OnCreate(ref SystemState state)
    {
        state.RequireForUpdate<RagdollTuning>();
        state.RequireForUpdate<SimulationSingleton>();
    }

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        var t = SystemAPI.GetSingleton<RagdollTuning>();
        var sim = SystemAPI.GetSingleton<SimulationSingleton>();
        if (sim.Type == SimulationType.NoPhysics) return;
        var hits = new NativeList<Hit>(16, Allocator.TempJob);
        var world = SystemAPI.GetSingleton<PhysicsWorldSingleton>().PhysicsWorld;
        state.Dependency = new Collect
        {
            Tags = SystemAPI.GetComponentLookup<RagdollBodyTag>(true),
            Projectiles = SystemAPI.GetComponentLookup<RagdollProjectile>(true),
            Proxies = SystemAPI.GetComponentLookup<RagdollKinematicProxy>(true),
            World = world,
            Out = hits,
        }.Schedule(sim, state.Dependency);
        state.Dependency.Complete();
        if (hits.Length == 0) { hits.Dispose(); return; }

        var tags = SystemAPI.GetComponentLookup<RagdollBodyTag>(true);
        var rigs = SystemAPI.GetComponentLookup<RagdollRig>(true);
        var proxies = SystemAPI.GetComponentLookup<RagdollKinematicProxy>(true);
        var pvel = SystemAPI.GetComponentLookup<PhysicsVelocity>(true);
        var trigs = SystemAPI.GetComponentLookup<RagdollTrigger>(false);
        var chars = SystemAPI.GetComponentLookup<RagdollCharacter>(true);
        uint tick = SystemAPI.GetSingleton<RagdollTickControl>().Tick;

        // strongest contact per character this step
        var best = new NativeHashMap<Entity, int>(hits.Length, Allocator.Temp);
        for (int i = 0; i < hits.Length; i++)
        {
            var tag = tags[hits[i].Body];
            var ch = rigs[tag.Rig].Character;
            if (ch == Entity.Null || !trigs.HasComponent(ch)) continue;
            if (best.TryGetValue(ch, out int j))
            {
                if (math.lengthsq(hits[i].Impulse) > math.lengthsq(hits[j].Impulse)) best[ch] = i;
            }
            else best.Add(ch, i);
        }
        foreach (var kv in best)
        {
            var ch = kv.Key; var h = hits[kv.Value];
            var rc = chars[ch];
            if (rc.Authority == RagdollAuthority.Remote) continue; // the server decides for remote characters
            if (rc.State == RagdollState.Dead || rc.State == RagdollState.Frozen) continue;
            var tr = trigs[ch];
            if (tr.Tick == tick) continue; // one event per tick
            if (proxies.HasComponent(h.Other))
            {
                // a car: launch once, then the contact is just physics
                if (rc.State == RagdollState.Ragdoll || rc.State == RagdollState.GetUp) continue;
                var v = pvel.HasComponent(h.Other) ? pvel[h.Other].Linear : proxies[h.Other].Velocity;
                if (math.lengthsq(v) < 0.25f) continue;
                RagdollAuthoritySystem.Write(ref tr, TriggerKind.Car, (byte)tags[h.Body].Index, v, h.Point, tick);
            }
            else
            {
                if (math.length(h.Impulse) < t.MinContactImpulse) continue;
                RagdollAuthoritySystem.Write(ref tr, TriggerKind.Contact, (byte)tags[h.Body].Index, h.Impulse, h.Point, tick);
            }
            trigs[ch] = tr;
        }
        best.Dispose();
        hits.Dispose();
    }
}

/// Joint projection (PhysX "projection" equivalent): after the step, any joint further than ProjectAngleDeg past its
/// limit is rotated back onto the limit + tolerance, and any child whose pivot drifted more than ProjectDistance is put
/// back on its parent's pivot. Parents before children (RigDef order), so whole chains stay consistent. Removes the
/// relative spin of a projected joint. Unity Physics joint limits are soft under high-energy ground contact with thin
/// limbs (the car-hit tumble); this is what PhysX ragdolls rely on for the same case.
[UpdateInGroup(typeof(RagdollTickGroup))]
[UpdateAfter(typeof(RagdollPhysicsGroup))]
[UpdateBefore(typeof(RagdollMonitorSystem))]
[BurstCompile]
public partial struct RagdollProjectionSystem : ISystem
{
    public void OnCreate(ref SystemState state) => state.RequireForUpdate<RigDefBlob>();

    [BurstCompile]
    public void OnUpdate(ref SystemState state)
    {
        state.CompleteDependency();
        var t = SystemAPI.GetSingleton<RagdollTuning>();
        if (t.ProjectAngleDeg <= 0f) return;
        var defs = SystemAPI.GetSingleton<RigDefBlob>().Value;
        var xfs = SystemAPI.GetComponentLookup<LocalTransform>(false);
        var vels = SystemAPI.GetComponentLookup<PhysicsVelocity>(false);
        var masses = SystemAPI.GetComponentLookup<PhysicsMass>(true);
        var rigBodies = SystemAPI.GetBufferLookup<RigBody>(true);
        float tolDeg = t.ProjectAngleDeg;
        foreach (var (rcRef, mRef) in SystemAPI.Query<RefRO<RagdollCharacter>, RefRW<RagdollMetrics>>())
        {
            var rc = rcRef.ValueRO;
            if (rc.Rig == Entity.Null || rc.State == RagdollState.Frozen || rc.State == RagdollState.Animated || rc.Asleep != 0) continue;
            ref var bodies = ref defs.Value.Bodies;
            var buf = rigBodies[rc.Rig];
            bool any = false;
            for (int i = 1; i < buf.Length; i++)
            {
                int p = bodies[i].Parent;
                var ec = buf[i].Body; var ep = buf[p].Body;
                var xc = xfs[ec]; var xp = xfs[ep];
                quaternion q = math.normalizesafe(math.mul(math.inverse(xp.Rotation), xc.Rotation));
                if (q.value.w < 0) q.value = -q.value;
                float3 ax = bodies[i].Axis;
                // swing-twist split about the joint axis (parent frame = bind frame)
                float d = math.dot(q.value.xyz, ax);
                quaternion twist = math.normalizesafe(new quaternion(new float4(ax * d, q.value.w)), quaternion.identity);
                quaternion swing = math.mul(q, math.inverse(twist));
                float twistDeg = math.degrees(2f * math.atan2(d, q.value.w));
                if (twistDeg > 180f) twistDeg -= 360f; else if (twistDeg < -180f) twistDeg += 360f;
                float sw = math.normalizesafe(swing).value.w;
                float swingDeg = math.degrees(2f * math.acos(math.clamp(math.abs(sw), 0f, 1f)));
                float cone = bodies[i].Joint == RigDef.JointType.Hinge ? 0f : bodies[i].Cone;
                float lo = bodies[i].Twist.x, hi = bodies[i].Twist.y;
                float over = math.max(swingDeg - cone, math.max(twistDeg - hi, lo - twistDeg));
                mRef.ValueRW.MaxRawOvershootDeg = math.max(mRef.ValueRO.MaxRawOvershootDeg, over);

                bool fixAngle = over > tolDeg;
                float3 pivP = xp.Position + math.rotate(xp.Rotation, bodies[i].Pivot - bodies[p].Center);
                float3 pivC = xc.Position + math.rotate(xc.Rotation, bodies[i].Pivot - bodies[i].Center);
                bool fixPos = math.distance(pivP, pivC) > t.ProjectDistance;
                if (!fixAngle && !fixPos) continue;
                any = true;
                quaternion qc = xc.Rotation;
                if (fixAngle)
                {
                    float tw = math.clamp(twistDeg, lo - tolDeg, hi + tolDeg);
                    quaternion twist2 = quaternion.AxisAngle(ax, math.radians(tw));
                    quaternion swing2 = swing;
                    float maxSwing = cone + tolDeg;
                    if (swingDeg > maxSwing)
                    {
                        float3 sAxis = math.normalizesafe(swing.value.xyz * (sw < 0 ? -1f : 1f), new float3(1, 0, 0));
                        swing2 = quaternion.AxisAngle(sAxis, math.radians(maxSwing));
                    }
                    qc = math.normalize(math.mul(xp.Rotation, math.mul(swing2, twist2)));
                    // drop the relative spin that pushed it out
                    var vc = vels[ec]; var vp = vels[ep];
                    float3 wp = vp.GetAngularVelocityWorldSpace(masses[ep], xp.Rotation);
                    vc.SetAngularVelocityWorldSpace(masses[ec], qc, wp);
                    vels[ec] = vc;
                }
                xc.Rotation = qc;
                xc.Position = pivP + math.rotate(qc, bodies[i].Center - bodies[i].Pivot);
                xfs[ec] = xc;
            }
            if (any) mRef.ValueRW.ProjectedFrames++;
        }
    }
}
