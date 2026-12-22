using Unity.Mathematics;

/// Shared tyre geometry and static grip. All inputs come from the current tick.
internal static class WheelTyre
{
    public static float GripLoad(float load, float referenceLoad) =>
        load * math.clamp(1f - 0.10f * (load / math.max(referenceLoad, 1e-5f) - 1f), 0.85f, 1.1f);

    /// Front tyre headings (left, right). The steering command itself stays at the bicycle angle.
    public static float2 FrontAngles(in VehicleHandling h, float steer)
    {
        if (steer == 0f || h.AckermannPct <= 0f || h.WheelX <= 0f) return new float2(steer);
        float wheelbase = h.WheelZFront - h.WheelZRear;
        float tan = math.tan(math.abs(steer));
        float offset = h.WheelX * tan;
        float inner = math.atan2(wheelbase * tan, wheelbase - offset);
        float outer = math.atan2(wheelbase * tan, wheelbase + offset);
        float2 angles = steer > 0f ? new float2(outer, inner) : new float2(-inner, -outer);
        return math.lerp(new float2(steer), angles, math.saturate(h.AckermannPct));
    }

    public static void ContactAxes(quaternion body, float angle, float3 normal, out float3 forward, out float3 right)
    {
        math.sincos(angle, out float sin, out float cos);
        float3 heading = math.rotate(body, new float3(sin, 0f, cos));
        forward = math.normalizesafe(heading - normal * math.dot(heading, normal));
        right = math.normalizesafe(math.cross(normal, forward));
    }

    public static bool TryHold(bool noThrottle, float2 speed, float2 gravityStep, float mass, float2 cap, out float2 impulse)
    {
        impulse = default;
        if (!noThrottle || math.lengthsq(speed) >= 0.5f * 0.5f) return false;

        // Cancel motion in the contact plane and the gravity Unity Physics adds after the tyre job.
        impulse = -(speed + gravityStep) * mass;
        return math.lengthsq(impulse / math.max(cap, 1e-5f)) <= 1f;
    }
}
