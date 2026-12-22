using Unity.Entities;
using Unity.Entities.Serialization;
using Unity.Mathematics;
using UnityEngine;

/// One entry per cell SubScene, baked into the always-loaded Index SubScene.
/// Costs are edit-time estimates (unique mesh bytes + per-entity overhead) per section, in KB.
public struct CellSceneEntry : IBufferElementData
{
    public EntitySceneReference Scene;
    public int2 Cell;
    public float CostCollisionKB, CostDetailKB, CostFarKB;
}

public struct ProbePrefab : IComponentData { public Entity Value; }

/// Enabled while the body is frozen because the collision section under it is not loaded (GTA "fixed waiting for collision").
public struct WaitForCollision : IComponentData, IEnableableComponent { }

public struct ProbeInfo : IComponentData
{
    public float SpawnTime;
    public float FrozenSeconds;
    public int Viewer;
    public bool EverReleased;
}

/// Written by the test driver (or game) every frame: the points the streamer loads around.
public struct StreamViewer : IBufferElementData
{
    public float3 Pos;
    public float3 Vel;
    public float Importance;
}

