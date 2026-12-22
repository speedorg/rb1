using Unity.Entities;
using Unity.Entities.Serialization;
using Unity.Mathematics;
using UnityEngine;

/// Written by CitySplitter into the always-loaded Index SubScene: one entry per cell SubScene.
public class CityIndexAuthoring : MonoBehaviour
{
    public Object[] CellScenes;     // SceneAssets (editor only type, so stored as Object)
    public Vector2Int[] CellCoords;
    public Vector3[] CostsKB;       // x collision, y detail, z far

#if UNITY_EDITOR
    class Baker : Baker<CityIndexAuthoring>
    {
        public override void Bake(CityIndexAuthoring a)
        {
            var e = GetEntity(TransformUsageFlags.None);
            var buf = AddBuffer<CellSceneEntry>(e);
            for (int i = 0; i < a.CellScenes.Length; i++)
            {
                var sa = a.CellScenes[i] as UnityEditor.SceneAsset;
                DependsOn(sa);
                buf.Add(new CellSceneEntry
                {
                    Scene = new EntitySceneReference(sa),
                    Cell = new int2(a.CellCoords[i].x, a.CellCoords[i].y),
                    CostCollisionKB = a.CostsKB[i].x,
                    CostDetailKB = a.CostsKB[i].y,
                    CostFarKB = a.CostsKB[i].z,
                });
            }
        }
    }
#endif
}

