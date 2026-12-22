using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

/// Procedural target poses: the course and the fall/catch/get-up behaviours (the scene's standing pose comes from Rukhanka).
/// A pose = pelvis position/rotation in the capsule frame + local rotation per joint (relative to parent, bind = identity).
public struct Pose
{
    public float3 RootPos;
    public FixedList512Bytes<quaternion> Local; // index 0 = root rotation

    public static Pose Bind()
    {
        var p = new Pose { RootPos = new float3(0, 0.95f, 0) };
        for (int i = 0; i < RigDef.BodyCount; i++) p.Local.Add(quaternion.identity);
        return p;
    }

    public static Pose Lerp(in Pose a, in Pose b, float t)
    {
        var p = new Pose { RootPos = math.lerp(a.RootPos, b.RootPos, t) };
        for (int i = 0; i < RigDef.BodyCount; i++) p.Local.Add(math.slerp(a.Local[i], b.Local[i], t));
        return p;
    }
}

public static class ProceduralPose
{
    static quaternion X(float deg) => quaternion.RotateX(math.radians(deg));
    static quaternion Y(float deg) => quaternion.RotateY(math.radians(deg));
    static quaternion Z(float deg) => quaternion.RotateZ(math.radians(deg));

    // Sign conventions (faces +Z, limbs along -Y): X(-a) on a shoulder/hip swings the limb forward,
    // X(+a) on a knee bends it, X(-a) on an elbow bends it. Z(+a) on the left arm raises it sideways.

    public static Pose Idle(float t)
    {
        var p = Pose.Bind();
        float s = math.sin(t * 1.7f);
        p.Local[RigDef.Chest] = X(2f * s);
        p.Local[RigDef.UpperArmL] = Z(-6f);
        p.Local[RigDef.UpperArmR] = Z(6f);
        p.Local[RigDef.ForearmL] = X(-12f);
        p.Local[RigDef.ForearmR] = X(-12f);
        return p;
    }

    public static Pose Walk(float t)
    {
        var p = Pose.Bind();
        float ph = t * 2f * math.PI * 1.6f;
        float s = math.sin(ph);
        p.RootPos.y = 0.95f - 0.03f * math.abs(math.cos(ph));
        p.Local[RigDef.ThighL] = X(-28f * s);
        p.Local[RigDef.ThighR] = X(28f * s);
        p.Local[RigDef.ShinL] = X(10f + 30f * math.max(0f, -s));
        p.Local[RigDef.ShinR] = X(10f + 30f * math.max(0f, s));
        p.Local[RigDef.UpperArmL] = math.mul(Z(-6f), X(25f * s));
        p.Local[RigDef.UpperArmR] = math.mul(Z(6f), X(-25f * s));
        p.Local[RigDef.ForearmL] = X(-20f);
        p.Local[RigDef.ForearmR] = X(-20f);
        return p;
    }

    public static Pose Brace()
    {
        var p = Pose.Bind();
        p.Local[RigDef.Abdomen] = X(15f);
        p.Local[RigDef.UpperArmL] = math.mul(Z(-15f), X(-75f));
        p.Local[RigDef.UpperArmR] = math.mul(Z(15f), X(-75f));
        p.Local[RigDef.ForearmL] = X(-25f);
        p.Local[RigDef.ForearmR] = X(-25f);
        p.Local[RigDef.ThighL] = X(-30f);
        p.Local[RigDef.ThighR] = X(-30f);
        p.Local[RigDef.ShinL] = X(45f);
        p.Local[RigDef.ShinR] = X(45f);
        return p;
    }

    /// Falling backward (Euphoria-style catch-fall): arms reach back and down, chin tucked, back rounded, knees bent.
    public static Pose CatchBack()
    {
        var p = Pose.Bind();
        p.Local[RigDef.Abdomen] = X(20f);
        p.Local[RigDef.Chest] = X(10f);
        p.Local[RigDef.Head] = X(30f);
        p.Local[RigDef.UpperArmL] = math.mul(Z(-30f), X(45f));
        p.Local[RigDef.UpperArmR] = math.mul(Z(30f), X(45f));
        p.Local[RigDef.ForearmL] = X(-20f);
        p.Local[RigDef.ForearmR] = X(-20f);
        p.Local[RigDef.ThighL] = X(-45f);
        p.Local[RigDef.ThighR] = X(-45f);
        p.Local[RigDef.ShinL] = X(60f);
        p.Local[RigDef.ShinR] = X(60f);
        return p;
    }

    public static Pose ProtectHead()
    {
        var p = Pose.Bind();
        p.Local[RigDef.Abdomen] = X(25f);
        p.Local[RigDef.Head] = X(20f);
        p.Local[RigDef.UpperArmL] = math.mul(Z(-25f), X(-105f));
        p.Local[RigDef.UpperArmR] = math.mul(Z(25f), X(-105f));
        p.Local[RigDef.ForearmL] = X(-130f);
        p.Local[RigDef.ForearmR] = X(-130f);
        p.Local[RigDef.ThighL] = X(-60f);
        p.Local[RigDef.ThighR] = X(-60f);
        p.Local[RigDef.ShinL] = X(90f);
        p.Local[RigDef.ShinR] = X(90f);
        return p;
    }

    public static Pose LieSupine()
    {
        var p = Pose.Bind();
        p.RootPos = new float3(0, 0.11f, 0);
        p.Local[0] = X(-90f);
        p.Local[RigDef.UpperArmL] = Z(-20f);
        p.Local[RigDef.UpperArmR] = Z(20f);
        p.Local[RigDef.ThighL] = Z(-8f);
        p.Local[RigDef.ThighR] = Z(8f);
        return p;
    }

    public static Pose LieProne()
    {
        var p = LieSupine();
        p.Local[0] = X(90f);
        p.Local[RigDef.UpperArmL] = math.mul(Z(-30f), X(-30f));
        p.Local[RigDef.UpperArmR] = math.mul(Z(30f), X(-30f));
        p.Local[RigDef.ForearmL] = X(-60f);
        p.Local[RigDef.ForearmR] = X(-60f);
        return p;
    }

    public static Pose Sit()
    {
        var p = Pose.Bind();
        p.RootPos = new float3(0, 0.14f, 0);
        p.Local[0] = X(-20f);
        p.Local[RigDef.ThighL] = X(-70f);
        p.Local[RigDef.ThighR] = X(-70f);
        p.Local[RigDef.ShinL] = X(10f);
        p.Local[RigDef.ShinR] = X(10f);
        p.Local[RigDef.UpperArmL] = math.mul(Z(-10f), X(30f));
        p.Local[RigDef.UpperArmR] = math.mul(Z(10f), X(30f));
        return p;
    }

    public static Pose AllFours()
    {
        var p = Pose.Bind();
        p.RootPos = new float3(0, 0.52f, -0.1f);
        p.Local[0] = X(80f);
        p.Local[RigDef.ThighL] = X(-80f);
        p.Local[RigDef.ThighR] = X(-80f);
        p.Local[RigDef.ShinL] = X(90f);
        p.Local[RigDef.ShinR] = X(90f);
        p.Local[RigDef.UpperArmL] = X(-80f);
        p.Local[RigDef.UpperArmR] = X(-80f);
        p.Local[RigDef.Head] = X(-30f);
        return p;
    }

    public static Pose Crouch()
    {
        var p = Pose.Bind();
        p.RootPos = new float3(0, 0.55f, 0);
        p.Local[0] = X(25f);
        p.Local[RigDef.Abdomen] = X(10f);
        p.Local[RigDef.ThighL] = X(-120f);
        p.Local[RigDef.ThighR] = X(-120f);
        p.Local[RigDef.ShinL] = X(125f);
        p.Local[RigDef.ShinR] = X(125f);
        p.Local[RigDef.UpperArmL] = X(-40f);
        p.Local[RigDef.UpperArmR] = X(-40f);
        p.Local[RigDef.ForearmL] = X(-30f);
        p.Local[RigDef.ForearmR] = X(-30f);
        return p;
    }

    static float Smooth(float x) { x = math.saturate(x); return x * x * (3f - 2f * x); }

    /// Get-up "clip": 0..1 through lie → sit/all-fours → crouch → stand.
    public static Pose GetUp(bool prone, float t)
    {
        var a = prone ? LieProne() : LieSupine();
        var b = prone ? AllFours() : Sit();
        var c = Crouch();
        var d = Idle(0f);
        if (t < 0.35f) return Pose.Lerp(a, b, Smooth(t / 0.35f));
        if (t < 0.7f) return Pose.Lerp(b, c, Smooth((t - 0.35f) / 0.35f));
        return Pose.Lerp(c, d, Smooth((t - 0.7f) / 0.3f));
    }

    /// Forward kinematics: body centre positions and rotations in world space.
    public static void FK(in Pose pose, float3 capPos, quaternion capRot, ref BlobArray<RigDef.Body> bodies,
        ref FixedList512Bytes<float3> pos, ref FixedList512Bytes<quaternion> rot)
    {
        pos.Clear(); rot.Clear();
        for (int i = 0; i < RigDef.BodyCount; i++) { pos.Add(default); rot.Add(quaternion.identity); }
        rot[0] = math.mul(capRot, pose.Local[0]);
        pos[0] = capPos + math.rotate(capRot, pose.RootPos);
        for (int i = 1; i < RigDef.BodyCount; i++)
        {
            int p = bodies[i].Parent;
            rot[i] = math.mul(rot[p], pose.Local[i]);
            var pivot = pos[p] + math.rotate(rot[p], bodies[i].Pivot - bodies[p].Center);
            pos[i] = pivot + math.rotate(rot[i], bodies[i].Center - bodies[i].Pivot);
        }
    }
}
