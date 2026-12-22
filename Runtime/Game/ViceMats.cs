using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// Materials for things the code builds (primitives, particle trails, tracers). Shaders found by name at runtime are only
/// in a build when some built asset references them, and GameObject.CreatePrimitive's default material drew magenta in
/// the player (build 200: the mission marker). The two material assets in Resources/ViceMats keep URP Lit and URP
/// Particles/Unlit (alpha blended) in every build; code copies them.
public static partial class ViceMats
{
    [AutoStaticsCleanup]
    static Material s_Lit, s_Particles;

    static Material Lit0 => s_Lit != null ? s_Lit : (s_Lit = Resources.Load<Material>("ViceMats/Lit"));
    static Material Particles0 => s_Particles != null ? s_Particles : (s_Particles = Resources.Load<Material>("ViceMats/ParticlesUnlit"));

    /// The URP Lit shader (the built-in Standard as a last resort, Editor tests without the asset).
    public static Shader LitShader => Lit0 != null ? Lit0.shader : (Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard"));

    /// A new opaque URP Lit material of this colour.
    public static Material Lit(Color c)
    {
        var m = Lit0 != null ? new Material(Lit0) : new Material(LitShader);
        m.color = c;
        return m;
    }

    /// A new alpha-blended URP Particles/Unlit material (smoke, fire, tracers).
    public static Material Particles(Color c)
    {
        var m = Particles0 != null ? new Material(Particles0) : new Material(Shader.Find("Universal Render Pipeline/Particles/Unlit") ?? Shader.Find("Sprites/Default"));
        m.color = c;
        return m;
    }

    /// GameObject.CreatePrimitive without its collider, drawn with a URP Lit material of this colour.
    public static GameObject Prim(PrimitiveType type, Color c)
    {
        var go = GameObject.CreatePrimitive(type);
        var col = go.GetComponent<Collider>();
        if (Application.isPlaying) Object.Destroy(col); else Object.DestroyImmediate(col);
        go.GetComponent<MeshRenderer>().sharedMaterial = Lit(c);
        return go;
    }
}
