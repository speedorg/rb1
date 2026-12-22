using Unity.Entities;
using UnityEngine;
#if UNITY_EDITOR
using Rukhanka.Hybrid;
#endif

/// On the ped prefab root, next to RigDefinitionAuthoring (UserDefined) and AnimationAssetSetAuthoring.
public class PedClipsAuthoring : MonoBehaviour
{
    public AvatarMask UpperBody;
}

#if UNITY_EDITOR
class PedClipsBaker : Baker<PedClipsAuthoring>
{
    public override void Bake(PedClipsAuthoring a)
    {
        var rig = GetComponent<RigDefinitionAuthoring>();
        var set = GetComponent<AnimationAssetSetAuthoring>();
        var avatar = rig.GetAvatar();
        var c = new PedClips();
        var bb = new BlobBuilder(Unity.Collections.Allocator.Temp);
        ref var root = ref bb.ConstructRoot<PedClipBlob>();
        var arr = bb.Allocate(ref root.Clips, set.animationClips.Length);
        for (int i = 0; i < arr.Length; i++) arr[i] = BakingUtils.ComputeAnimationHash(set.animationClips[i], avatar);
        c.Blob = bb.CreateBlobAssetReference<PedClipBlob>(Unity.Collections.Allocator.Persistent);
        bb.Dispose();
        AddBlobAsset(ref c.Blob, out _);
        if (a.UpperBody != null) c.UpperBodyMask = BakingUtils.ComputeAvatarMaskHash(a.UpperBody, rig);
        var e = GetEntity(a, TransformUsageFlags.Dynamic);
        AddComponent(e, c);
        AddComponent(e, new PedAnim { ClipA = PedClip.Walk, ClipB = PedClip.Run, Speed = 1 });
        AddComponent<PedTag>(e);
        AddComponent<PedMover>(e);
    }
}
#endif
