using Unity.Mathematics;
using UnityEngine;

/// Scene switch for the tiny labs: the real city cropped to a radius around Center, a few cars and pedestrians.
/// CharLab: the origin. MiniCity (Mini): the town's north-east edge avenue, a few blocks, and every character move in one
/// compact course on the grass beside the road (LabPropsSystem.MiniCourse). Awake runs before the first world update
/// reads these settings; nothing to restore: the statics are [AutoStaticsCleanup], so the next Play starts from defaults.
[DefaultExecutionOrder(-1000)]
public class ViceLab : MonoBehaviour
{
    public float Radius = 200f;
    public int Traffic = 60, Peds = 30;
    public Vector2 Center;
    public bool Mini;

    void Awake()
    {
        ViceArgs.Parse();
        LabPropsSystem.Mini = Mini;
        CityLayout.LabAt = Mini ? LabPropsSystem.MiniAt.xz : (float2)Center;
        if (ViceArgs.Lab <= 0) ViceArgs.Lab = Radius;   // a -vice-lab argument wins
        ViceArgs.Traffic = Traffic; ViceArgs.Peds = Peds;
        if (ViceArgs.Test == "charnet") { ViceArgs.Traffic = 0; ViceArgs.Peds = 0; }   // the net check: no ambient cars / peds in the shot lines (agent default)
        ClientInputSystem.Weapon = GunSlot.Rifle;          // the lab starts armed
    }
}
