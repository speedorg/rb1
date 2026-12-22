using UnityEngine;
using Unity.Scripting.LifecycleManagement;

/// Looks of the client-side pickup views (Resources/PickupLooks.asset): the Synty gun models for weapon pickups, a Synty
/// crate for ammo and a Synty cardboard box for hidden packages. The models are committed copies in Assets/Vice/Art
/// (own GUIDs, #75), so a build never depends on a machine's Assets/Synty import. A missing look falls back to a cube.
[CreateAssetMenu(menuName = "Vice/Pickup Looks")]
public partial class PickupLooks : ScriptableObject
{
    public GameObject Pistol, Rifle, Launcher, Ammo, Package;
    public float GunScale = 1f;
    public float AmmoScale = 0.3f;     // the crate is ~1 x 1 x 1.5 m: ammo-box size
    public float PackageScale = 0.8f;

    [AutoStaticsCleanup]
    static PickupLooks s_Looks;
    [AutoStaticsCleanup]
    static bool s_Loaded;

    public static PickupLooks Get
    {
        get
        {
            if (!s_Loaded) { s_Looks = Resources.Load<PickupLooks>("PickupLooks"); s_Loaded = true; }
            return s_Looks;
        }
    }

    /// A view object for the look (no colliders, model centred on the object so it spins in place), or a colored cube of
    /// the fallback size when the look is missing.
    public static GameObject Make(GameObject look, float scale, string name, Vector3 cubeSize, Color cubeColor)
    {
        GameObject go;
        if (look != null)
        {
            go = new GameObject();
            var model = Object.Instantiate(look, go.transform);
            model.transform.localScale = look.transform.localScale * scale;
            foreach (var c in model.GetComponentsInChildren<Collider>(true)) Object.Destroy(c);
            var rs = model.GetComponentsInChildren<Renderer>();
            if (rs.Length > 0)
            {
                var b = rs[0].bounds;
                for (int i = 1; i < rs.Length; i++) b.Encapsulate(rs[i].bounds);
                model.transform.localPosition = -b.center;   // the parent sits at the origin here
            }
        }
        else
        {
            go = ViceMats.Prim(PrimitiveType.Cube, cubeColor);   // URP Lit from Resources/ViceMats: a code-built default material is magenta in builds
            go.transform.localScale = cubeSize;
        }
        go.name = name;
        return go;
    }
}
