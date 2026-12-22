using Unity.Cinemachine;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.InputSystem;
using Unity.Scripting.LifecycleManagement;

/// Cinemachine 3 rigs fed from entity state (decision 2026-12-03: Cinemachine replaces the hand-written orbit).
/// Three CinemachineCameras, the Brain blends between them (CharLab 2026-12-07, numbers from UCC / old Vice):
///   third person: OrbitalFollow around the aim pivot (GunDefs.Eye: head height + shoulder), RotationComposer keeps the pivot
///                 at screen centre, so the crosshair ray is the server's shot ray; hip 3.2 m / FOV 65, aim 1.4 m / FOV 45;
///                 car 8.5 m, + speed FOV; EcsDeoccluder keeps the city out of the way.
///   first person: the eye (head + 0.2 m forward), yaw/pitch from the mouse, FOV 70.
///   top:          65 deg down, 12 m, the mouse cursor (or right stick) aims on the eye plane.
/// C / pad d-pad up cycles (FP cuts fast, top blends slow; the aim direction carries over). Z swaps the shoulder. The aim (yaw/pitch from the eye) goes to CharInput through the statics below.
[DefaultExecutionOrder(-500)]
public partial class ViceCamera : MonoBehaviour
{
    public float CoverDistance = 4f, Distance = 3.2f, AimDistance = 1.4f, CarDistance = 8.5f, CarHeight = 1.2f, Sensitivity = 0.12f;
    public float Fov = 65f, AimFov = 45f, FpFov = 70f, TopFov = 50f, CarFovPerMs = 0.35f, TopPitch = 65f, TopDistance = 12f;
    [AutoStaticsCleanup]
    public static float3 Target;
    [AutoStaticsCleanup]
    public static bool HasTarget;
    [AutoStaticsCleanup]
    public static float Speed;
    [AutoStaticsCleanup]
    public static bool InCar;
    /// The local player's car forward (world, unit) while InCar: the radar's arrow and the GPS start direction.
    [AutoStaticsCleanup]
    public static float3 CarForward;
    /// Aim for the input (degrees, from the eye), view mode, aim held. Set every frame for the local player.
    [AutoStaticsCleanup]
    public static float AimYaw, AimPitch;
    [AutoStaticsCleanup]
    public static byte View;
    [AutoStaticsCleanup]
    public static bool Aiming;
    [AutoStaticsCleanup]
    public static bool LeftShoulder;   // shoulder swap (Z): the eye and the camera over the left shoulder
    [AutoStaticsCleanup]
    static float s_Kick, s_KickYaw;
    [AutoStaticsCleanup]
    public static float BenchYaw = float.NaN;   // DeckBench: the camera looks along the path

    Transform m_Target;
    CinemachineCamera m_Tp, m_Fp, m_Top;
    CinemachineOrbitalFollow m_Orbit;
    CinemachineImpulseSource m_Impulse;
    float m_Radius, m_Lift, m_Yaw, m_Pitch = -12f, m_TopYaw, m_Aim, m_Side = 1f;
    CinemachineBrain m_Brain;
    float3 m_TopPos; bool m_TopInit;
    [AutoStaticsCleanup]
    static ViceCamera s_Self;

    /// Client FX: camera recoil (degrees up, random yaw) and explosion shake.
    public static void Kick(float pitchDeg) { s_Kick += pitchDeg; s_KickYaw += UnityEngine.Random.Range(-0.4f, 0.4f) * pitchDeg; }
    public static void Shake(float3 at, float force) { if (s_Self != null && s_Self.m_Impulse != null) s_Self.m_Impulse.GenerateImpulseAtPositionWithVelocity(at, Vector3.down * force); }

    CinemachineCamera Vcam(string name, float fov)
    {
        var go = new GameObject(name);
        go.SetActive(false);
        var v = go.AddComponent<CinemachineCamera>();
        v.Lens = LensSettings.Default; v.Lens.FieldOfView = fov; v.Lens.NearClipPlane = 0.2f; v.Lens.FarClipPlane = 3000f;
        go.AddComponent<CinemachineImpulseListener>();
        return v;
    }

    void Awake()
    {
        s_Self = this;
        if (!TryGetComponent<CinemachineBrain>(out var brain)) brain = gameObject.AddComponent<CinemachineBrain>();
        brain.DefaultBlend = new CinemachineBlendDefinition(CinemachineBlendDefinition.Styles.EaseInOut, 0.4f);
        m_Brain = brain;
        m_Target = new GameObject("CamTarget").transform;

        m_Tp = Vcam("ViceVcamThird", Fov);
        m_Tp.Target = new CameraTarget { TrackingTarget = m_Target };
        m_Orbit = m_Tp.gameObject.AddComponent<CinemachineOrbitalFollow>();
        m_Orbit.OrbitStyle = CinemachineOrbitalFollow.OrbitStyles.Sphere;
        m_Orbit.Radius = m_Radius = Distance;
        m_Orbit.TrackerSettings.BindingMode = Unity.Cinemachine.TargetTracking.BindingMode.WorldSpace;     // horizontal axis = world yaw in degrees
        m_Orbit.TrackerSettings.PositionDamping = new Vector3(0.05f, 0.08f, 0.05f);
        m_Orbit.HorizontalAxis.Recentering.Enabled = false;
        m_Orbit.VerticalAxis.Range = new Vector2(-72f, 72f); m_Orbit.VerticalAxis.Value = 12f; m_Orbit.VerticalAxis.Recentering.Enabled = false;
        var aim = m_Tp.gameObject.AddComponent<CinemachineRotationComposer>();
        aim.Damping = Vector2.zero;
        m_Tp.gameObject.AddComponent<EcsDeoccluder>();

        m_Fp = Vcam("ViceVcamFirst", FpFov); m_Fp.Lens.NearClipPlane = 0.05f;      // plain: its transform is the camera
        m_Top = Vcam("ViceVcamTop", TopFov);
        m_Impulse = m_Tp.gameObject.AddComponent<CinemachineImpulseSource>();
        m_Impulse.ImpulseDefinition.ImpulseDuration = 0.6f;
        foreach (var v in new[] { m_Tp, m_Fp, m_Top }) v.gameObject.SetActive(true);
        SetView(ViewMode.Third);
    }

    byte m_Applied = 255;
    void SetView(byte v)
    {
        // view switch polish (GTA V / UCC view types): into or out of first person is a near cut (a long blend swings the
        // camera through the head), top down eases; the aim carries over (top -> third looks where the cursor aimed)
        if (m_Brain != null && v != View)
            m_Brain.DefaultBlend = new CinemachineBlendDefinition(CinemachineBlendDefinition.Styles.EaseInOut, v == ViewMode.First || View == ViewMode.First ? 0.12f : 0.5f);
        if (View == ViewMode.Top && v != ViewMode.Top && HasTarget) { m_Yaw = AimYaw; m_Pitch = -8f; }
        View = v; m_Applied = v;
        m_Tp.Priority = v == ViewMode.Third ? 10 : 0;
        m_Fp.Priority = v == ViewMode.First ? 10 : 0;
        m_Top.Priority = v == ViewMode.Top ? 10 : 0;
        if (v == ViewMode.Top) { m_TopYaw = m_Yaw; m_TopInit = false; }
        Cursor.lockState = v == ViewMode.Top || !Application.isFocused ? CursorLockMode.None : CursorLockMode.Locked;
        Cursor.visible = v == ViewMode.Top;
    }

    void LateUpdate()
    {
        var w = ClientWorld();
        float3 target; bool inCar = false; float3 carFwd = default;
        if (w != null && TryPlayer(w.EntityManager, out target, out inCar, out carFwd)) { HasTarget = true; Target = target; }
        else
        {
            HasTarget = false; InCar = false;
            if (!ReplayViewerSystem.HasFocus) return;
            if (View != ViewMode.Third) SetView(ViewMode.Third);
            target = ReplayViewerSystem.Focus + new float3(0, 1.5f, 0);      // replay viewer: high follow
            m_Orbit.VerticalAxis.Value = 35f;
            m_Orbit.Radius = 14f;
            m_Target.position = target;
            return;
        }
        InCar = inCar; CarForward = carFwd;
        float dt = Time.deltaTime;
        m_CrouchW = Mathf.MoveTowards(m_CrouchW, s_Crouched && !inCar ? 1f : 0f, dt / 0.2f);   // eye glides down/up with the stance
        var mouse = Mouse.current; var pad = Gamepad.current; var kb = Keyboard.current;
        bool free = !ClientInputSystem.Suppressed;
        if (free && ((kb != null && kb.cKey.wasPressedThisFrame) || (pad != null && pad.dpad.up.wasPressedThisFrame))) SetView((byte)((View + 1) % 3));
        if (!inCar && View != m_Applied) SetView(View);                        // set from outside (console, tests)
        byte view = inCar ? ViewMode.Third : View;                            // cars: always the chase camera
        if (inCar && m_Tp.Priority == 0) { m_Tp.Priority = 20; }
        else if (!inCar && m_Tp.Priority == 20) SetView(View);

        bool armed = ClientInputSystem.Weapon != GunSlot.Fists;
        if (free && !inCar && kb != null && kb.zKey.wasPressedThisFrame) LeftShoulder = !LeftShoulder;
        // the camera side eases (0.15 s); in cover it follows the side you face (the server's eye does the same)
        float wantSide = s_Cover != 0 && !inCar ? (s_CoverSide == 1 ? -1f : 1f) : (LeftShoulder ? -1f : 1f);
        m_Side = Mathf.MoveTowards(m_Side, wantSide, dt / 0.15f);
        Aiming = free && !inCar && armed && ((mouse != null && mouse.rightButton.isPressed) || (pad != null && pad.leftTrigger.ReadValue() > 0.3f));
        m_Aim = Mathf.MoveTowards(m_Aim, Aiming && view == ViewMode.Third ? 1f : 0f, dt / 0.15f);
        float aimS = m_Aim * m_Aim * (3f - 2f * m_Aim);                       // smoothstep: the zoom eases in and out
        // per-gun aim zoom (UCC item zoom FOV): the rifle zooms tighter than the pistol
        float aimFov = ClientInputSystem.Weapon == GunSlot.Rifle ? AimFov - 5f : ClientInputSystem.Weapon == GunSlot.Pistol ? AimFov + 5f : AimFov;

        // look input: sensitivity follows the FOV (GTA / NeoFPS), recoil kicks the view up
        float2 d = 0;
        var set = ViceSettings.Current;                                       // pause menu settings: look speed, invert Y, FOV
        Fov = set.FieldOfView; FpFov = set.FieldOfView + 5f;
        if (free && view != ViewMode.Top)
        {
            float fovScale = math.lerp(Fov, aimFov, aimS) / Fov;
            if (mouse != null) d += (float2)mouse.delta.ReadValue() * Sensitivity * set.MouseSensitivity * fovScale;
            if (pad != null) d += (float2)pad.rightStick.ReadValue() * 120f * set.PadSensitivity * dt * fovScale;
            if (set.InvertY) d.y = -d.y;
        }
        float kick = s_Kick * math.min(1f, dt * 25f), kickYaw = s_KickYaw * math.min(1f, dt * 25f);
        s_Kick -= kick; s_KickYaw -= kickYaw;
        // pad lock-on (GTA hard lock / UCC AssistAim): holding LT with a gun snaps to the best target in a 30 deg cone and
        // tracks it; letting go or the target dying releases. Mouse aim is never assisted.
        bool padAim = Aiming && pad != null && pad.leftTrigger.ReadValue() > 0.3f && view != ViewMode.Top;
        if (!padAim) m_Lock = Entity.Null;
        else if (w != null)
        {
            var em = w.EntityManager;
            float3 eye = GunDefs.Eye(target, m_Yaw, view, true, false, m_Side);
            if (!LockValid(em, m_Lock)) m_Lock = PickLockTarget(em, eye, m_Yaw, m_Pitch, 40f, 30f);
            if (m_Lock != Entity.Null)
            {
                float3 to = em.GetComponentData<LocalTransform>(m_Lock).Position + new float3(0, 1.25f, 0) - eye;
                float ty = math.degrees(math.atan2(to.x, to.z)), tp = math.degrees(math.atan2(to.y, math.length(to.xz)));
                float kl = 1f - math.exp(-18f * dt);
                m_Yaw = Mathf.LerpAngle(m_Yaw, ty, kl); m_Pitch = math.lerp(m_Pitch, tp, kl);
                d *= 0.15f;                                                    // the stick only nudges while locked
            }
        }
        m_Yaw += d.x + kickYaw;
        if (!float.IsNaN(BenchYaw)) { m_Yaw = Mathf.LerpAngle(m_Yaw, BenchYaw, 1f - math.exp(-3f * dt)); m_Pitch = -10f; }
        m_Pitch = math.clamp(m_Pitch + d.y + kick, view == ViewMode.First ? -85f : -72f, view == ViewMode.First ? 80f : 60f);
        if (inCar && math.lengthsq(d) < 0.0001f)                              // drift behind the car when the stick is still
            m_Yaw = Mathf.LerpAngle(m_Yaw, math.degrees(math.atan2(carFwd.x, carFwd.z)), 1f - math.exp(-2f * dt));
        m_Yaw = Mathf.Repeat(m_Yaw + 180f, 360f) - 180f;

        float k = 1f - math.exp(-4f * dt);
        if (view == ViewMode.First)
        {
            float3 eye = GunDefs.Eye(target, m_Yaw, ViewMode.First, false) - new float3(0, GunDefs.CrouchDrop * m_CrouchW, 0);
            m_Fp.transform.SetPositionAndRotation(eye, Quaternion.Euler(-m_Pitch, m_Yaw, 0));
            m_Fp.Lens.FieldOfView = FpFov;
            AimYaw = m_Yaw; AimPitch = m_Pitch;
            ClientInputSystem.CameraYaw = math.radians(m_Yaw);
        }
        else if (view == ViewMode.Top)
        {
            float3 focus = target + new float3(0, 1.3f, 0);
            if (!m_TopInit) { m_TopPos = focus; m_TopInit = true; }
            m_TopPos = math.lerp(m_TopPos, focus, 1f - math.exp(-dt / 0.1f));
            var rot = Quaternion.Euler(TopPitch, m_TopYaw, 0);
            m_Top.transform.SetPositionAndRotation((Vector3)m_TopPos - rot * Vector3.forward * TopDistance, rot);
            // aim: the cursor on the eye plane (pitch 0, chest height), or the right stick (twin-stick)
            var cam = Camera.main;
            if (pad != null && math.lengthsq((float2)pad.rightStick.ReadValue()) > 0.09f)
            {
                var s = (float2)pad.rightStick.ReadValue();
                AimYaw = m_TopYaw + math.degrees(math.atan2(s.x, s.y));
            }
            else if (mouse != null && cam != null)
            {
                var ray = cam.ScreenPointToRay(mouse.position.ReadValue());
                var plane = new Plane(Vector3.up, (Vector3)(focus - new float3(0, GunDefs.CrouchDrop * m_CrouchW, 0)));   // the stance's eye plane
                if (plane.Raycast(ray, out float t)) { var p = (float3)ray.GetPoint(t) - focus; if (math.lengthsq(p.xz) > 0.01f) AimYaw = math.degrees(math.atan2(p.x, p.z)); }
            }
            AimPitch = 0f;
            ClientInputSystem.CameraYaw = math.radians(m_TopYaw);
        }
        else
        {
            m_Orbit.HorizontalAxis.Value = m_Yaw;
            m_Orbit.VerticalAxis.Value = -m_Pitch;
            // cover camera (GTA V / UCC Cover view): out of the wall, over the shoulder on the side you face along it, a bit
            // wider; it eases back to the shot pivot once you pop out to aim (the shot ray stays the server's eye ray)
            m_CoverW = Mathf.MoveTowards(m_CoverW, !inCar && s_Cover != 0 && !Aiming ? 1f : 0f, dt / 0.25f);
            if (s_Cover != 0)
            {
                float3 n = math.normalizesafe(new float3(s_CoverN.x, 0, s_CoverN.z));
                float3 along = math.cross(new float3(0, 1, 0), -n) * (s_CoverSide == 0 ? 1f : -1f);
                m_CoverOff = along * 0.3f + n * 0.25f + new float3(0, s_Cover == 1 ? 0.15f : 0f, 0);
            }
            m_Radius = math.lerp(m_Radius, inCar ? CarDistance : math.lerp(math.lerp(Distance, CoverDistance, m_CoverW), AimDistance, aimS), inCar ? k : 1f - math.exp(-12f * dt));
            m_Lift = math.lerp(m_Lift, inCar ? CarHeight : 0f, k);
            m_Orbit.Radius = m_Radius;
            m_Orbit.TrackerSettings.PositionDamping = Aiming ? Vector3.zero : new Vector3(0.05f, 0.08f, 0.05f);
            m_Tp.Lens.FieldOfView = math.lerp(m_Tp.Lens.FieldOfView, inCar ? Fov + math.min(math.abs(Speed) * CarFovPerMs, 15f) : math.lerp(Fov, aimFov, aimS), 1f - math.exp(-10f * dt));
            // the pivot is the shot's eye (shoulder offset eases in with aim)
            float3 pivot = inCar ? target + new float3(0, m_Lift, 0) : GunDefs.Eye(target, m_Yaw, ViewMode.Third, m_Aim > 0.5f, false, m_Side) - new float3(0, GunDefs.CrouchDrop * m_CrouchW, 0);
            m_Target.position = pivot + m_CoverOff * m_CoverW;
            // aim = the screen-centre ray (the composer keeps the pivot there): last frame's camera forward
            var cam = Camera.main;
            if (cam != null && !inCar)
            {
                var f = (float3)cam.transform.forward;
                AimYaw = math.degrees(math.atan2(f.x, f.z)); AimPitch = math.degrees(math.asin(math.clamp(f.y, -1f, 1f)));
            }
            else { AimYaw = m_Yaw; AimPitch = m_Pitch; }
            ClientInputSystem.CameraYaw = math.radians(m_Yaw);
        }
    }

    /// Rendered pose: the player's visual pedestrian (interpolated presentation), else the capsule; the car when seated.
    [AutoStaticsCleanup]
    static bool s_Crouched;
    [AutoStaticsCleanup]
    static byte s_Cover, s_CoverSide;
    [AutoStaticsCleanup]
    static float3 s_CoverN;
    float m_CrouchW, m_CoverW; float3 m_CoverOff;
    bool TryPlayer(EntityManager em, out float3 pos, out bool inCar, out float3 carFwd)
    {
        pos = default; inCar = false; carFwd = new float3(0, 0, 1);
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<PlayerTag>(), ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<GhostOwnerIsLocal>());
        using var arr = q.ToEntityArray(Unity.Collections.Allocator.Temp);
        if (arr.Length == 0) return false;
        var p = arr[0];
        var seat = em.GetComponentData<PlayerSeat>(p);
        inCar = seat.Car != Entity.Null && em.Exists(seat.Car) && HasPose(em, seat.Car)
                && em.GetComponentData<ThirdPersonCharacterControl>(p).Seated != 0;
        if (inCar)
        {
            Pose(em, seat.Car, out pos, out carFwd);
            Speed = em.HasComponent<VehicleTelemetry>(seat.Car) ? em.GetComponentData<VehicleTelemetry>(seat.Car).Speed : 0f;
            return true;
        }
        Speed = 0f;
        s_Crouched = em.HasComponent<ThirdPersonCharacterControl>(p) && em.GetComponentData<ThirdPersonCharacterControl>(p).Crouched != 0;
        if (em.HasComponent<ThirdPersonCharacterControl>(p)) { var cc = em.GetComponentData<ThirdPersonCharacterControl>(p); s_Cover = cc.Cover; s_CoverSide = cc.CoverSide; s_CoverN = cc.CoverN; }
        var src = p;
        if (em.HasComponent<VisualOf>(p)) { var v = em.GetComponentData<VisualOf>(p).Visual; if (em.Exists(v) && HasPose(em, v)) src = v; }
        Pose(em, src, out pos, out _);
        return true;
    }

    static bool HasPose(EntityManager em, Entity e) => em.HasComponent<LocalToWorld>(e) || em.HasComponent<LocalTransform>(e);
    static void Pose(EntityManager em, Entity e, out float3 pos, out float3 fwd)
    {
        if (em.HasComponent<LocalToWorld>(e)) { var m = em.GetComponentData<LocalToWorld>(e); pos = m.Position; fwd = m.Forward; }
        else { var t = em.GetComponentData<LocalTransform>(e); pos = t.Position; fwd = t.Forward(); }
    }

    Entity m_Lock;
    [AutoStaticsCleanup]
    public static Entity LockTarget;   // diagnostics

    static bool LockValid(EntityManager em, Entity e)
    {
        if (e == Entity.Null || !em.Exists(e) || !em.HasComponent<MeleeBody>(e) || !em.HasComponent<ThirdPersonCharacterControl>(e)) return false;
        return em.GetComponentData<MeleeBody>(e).Dead == 0 && em.GetComponentData<ThirdPersonCharacterControl>(e).Knocked == 0;
    }

    /// The lock-on target: an upright character (not us) within range and the cone, the smallest angle (+ 0.5 deg per m) wins.
    public static Entity PickLockTarget(EntityManager em, float3 eye, float yawDeg, float pitchDeg, float range, float cone)
    {
        float3 fwd = GunDefs.Dir(yawDeg, pitchDeg);
        Entity best = Entity.Null; float bestScore = float.MaxValue;
        using var q = em.CreateEntityQuery(ComponentType.ReadOnly<MeleeBody>(), ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<ThirdPersonCharacterControl>());
        using var es = q.ToEntityArray(Unity.Collections.Allocator.Temp);
        foreach (var e in es)
        {
            if (em.HasComponent<GhostOwnerIsLocal>(e) && em.IsComponentEnabled<GhostOwnerIsLocal>(e)) continue;
            if (!LockValid(em, e)) continue;
            float3 to = em.GetComponentData<LocalTransform>(e).Position + new float3(0, 1.25f, 0) - eye;
            float dist = math.length(to);
            if (dist > range || dist < 0.5f) continue;
            float ang = math.degrees(math.acos(math.clamp(math.dot(fwd, to / dist), -1f, 1f)));
            if (ang > cone) continue;
            float score = ang + dist * 0.5f;
            if (score < bestScore) { bestScore = score; best = e; }
        }
        LockTarget = best;
        return best;
    }

    /// The client world the screen shows: with several in-process clients, the one with the lowest NetworkId (player 1;
    /// World.All order follows connection order, which races), else the first client world.
    public static World ClientWorld()
    {
        if (s_ClientFrame == Time.frameCount && s_Client != null && s_Client.IsCreated) return s_Client;
        World first = null, best = null; int bestId = int.MaxValue;
        foreach (var w in World.All)
        {
            if (!w.IsCreated || !w.IsClient()) continue;
            first ??= w;
            using var q = w.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<NetworkId>());
            if (q.CalculateEntityCount() != 1) continue;
            int id = q.GetSingleton<NetworkId>().Value;
            if (id < bestId) { bestId = id; best = w; }
        }
        s_Client = best ?? first; s_ClientFrame = Time.frameCount;
        return s_Client;
    }
    [NoAutoStaticsCleanup] static World s_Client;   // a reference only (AutoStaticsCleanup would Dispose the world); stale ones fail IsCreated
    [AutoStaticsCleanup] static int s_ClientFrame = -1;
}
