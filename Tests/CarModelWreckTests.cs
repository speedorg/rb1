using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;

namespace Vice.Tests
{
    /// Ticket #12 (review 28524): an exploded car stays its Synty model (drawn dark), never the CarBox.
    /// Runs the real client CarWreckFxSystem on a wrecked car that draws a Synty model.
    public class CarModelWreckTests
    {
        [Test]
        public void WreckKeepsSyntyModel()
        {
            using var world = new World("TestClient", WorldFlags.GameClient);
            var em = world.EntityManager;
            var fx = world.CreateSystemManaged<CarWreckFxSystem>();
            for (byte color = 0; color <= GameLoopRules.PoliceColor; color++)
            {
                var car = em.CreateEntity();
                em.AddComponentData(car, LocalTransform.FromPosition(new float3(color * 10, 0, 0)));
                em.AddComponentData(car, VisualAssets.CarInfo(color));
                em.AddComponentData(car, new CarHealth { State = CarFire.Wrecked });
                fx.Update();
                var mmi = em.GetComponentData<MaterialMeshInfo>(car);
                Assert.AreEqual(VisualAssets.ModelOf(color), VisualAssets.ShownModel(mmi), $"colour {color}: wreck keeps its model");
                Assert.AreEqual(VisualAssets.MeshIndex(VisualAssets.CarInfo(color)), VisualAssets.MeshIndex(mmi), $"colour {color}: wreck mesh index");
                Assert.AreNotEqual(VisualAssets.MeshIndex(VisualAssets.CarInfo(color)), -1);
                Assert.AreNotEqual(VisualAssets.CarInfo(color).Material, mmi.Material, $"colour {color}: wreck drawn dark");
                Assert.AreNotEqual("CarBox", VisualAssets.CarModelMesh(color).name, $"colour {color}: never the CarBox");
            }
            // edit mode: the system's smoke plumes go with DestroyImmediate before the world's Dispose (Destroy logs an error)
            foreach (var go in UnityEngine.Object.FindObjectsByType<UnityEngine.ParticleSystem>())
                if (go.name == "CarSmoke" || go.name == "CarFire") UnityEngine.Object.DestroyImmediate(go.gameObject);
        }
    }
}
