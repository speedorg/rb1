using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// The town's lane graph (Resources/town.lanes.bytes, written by EcsTrafficSpike's DtcConverter from the DOTS City
/// town), moved to TownLayout and built into one blob per process (every world shares it; LaneGraphRef singletons point
/// at it so Burst systems can read it).
public static class TrafficGraph
{
    [NoAutoStaticsCleanup]
    static BlobAssetReference<LaneGraph> s_Blob;
    public static BlobAssetReference<LaneGraph> Blob
    {
        get
        {
            if (!s_Blob.IsCreated)
            {
                var ta = Resources.Load<TextAsset>("town.lanes");
                var d = LaneGraphData.FromBytes(ta.bytes);
                d.Translate(TownLayout.GraphOffset);
                s_Blob = d.ToBlob(Allocator.Persistent);
            }
            return s_Blob;
        }
    }

    public const float HalfLen = 2.2f;   // row S is the front bumper; the car centre sits HalfLen behind it

    /// Front-bumper arc length s on lane, continuing onto next past the lane's end (clamped at next's end).
    public static void Front(ref LaneGraph g, int lane, int next, float s, out float3 pos, out float3 tangent)
    {
        float len = g.Lanes[lane].Length;
        if (s > len && next >= 0) { s -= len; lane = next; }
        LaneMath.Pose(ref g, lane, s, out pos, out tangent);
    }

    /// Car centre pose of a traffic row at a (fractional) tick: dead reckoning of the keyframe.
    public const short ParkedNext = -2;   // TrafficRow.Next for a parked row: Lane holds the parking spot index

    public static void CarPose(ref LaneGraph g, in TrafficRow r, float tick, out float3 pos, out quaternion rot, out float3 fwd)
    {
        if (r.Next == ParkedNext)
        {
            ref var sp = ref g.Parking[r.Lane];
            rot = quaternion.RotateY(math.radians(sp.Yaw));
            fwd = math.rotate(rot, new float3(0, 0, 1));
            pos = new float3(sp.Pos.x, Lanes.CarRide, sp.Pos.z);
            return;
        }
        float s = r.S0 + r.Speed * (tick - r.Tick0) / Lanes.TickRate;
        Front(ref g, r.Lane, r.Next, s, out var front, out var t);
        // the rear of the car follows the lane HalfLen*2 behind the front: heading = chord rear -> front
        Front(ref g, r.Lane, r.Next, math.max(0f, s - 2f * HalfLen), out var rear, out _);
        if (s < 2f * HalfLen) rear = front - t * 2f * HalfLen;
        fwd = math.normalizesafe(new float3(front.x - rear.x, 0, front.z - rear.z), t);
        pos = new float3(0.5f * (front.x + rear.x), Lanes.CarRide, 0.5f * (front.z + rear.z));
        rot = quaternion.LookRotationSafe(fwd, math.up());
    }

    public static void CarPose(in TrafficRow r, float tick, out float3 pos, out quaternion rot, out float3 fwd) => CarPose(ref Blob.Value, r, tick, out pos, out rot, out fwd);
}
