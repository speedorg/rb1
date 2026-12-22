using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Transforms;

namespace Vice.Tests
{
    /// Gun shop (#22) on the real server path: a ShopBuyRpc as netcode delivers it (ReceiveRpcCommandRequest from a connection
    /// with a NetworkId) is answered by ShopServerSystem in a server World, with the shipped gameloop.json items and range.
    public class ShopTests
    {
        const int Nid = 990022;
        World m_World;
        EntityManager m_Em;
        Entity m_Conn, m_P, m_Shop;
        ShopServerSystem m_Sys;
        string m_Test0;

        [SetUp]
        public void SetUp()
        {
            m_Test0 = ViceArgs.Test;
            ViceArgs.Test = "shoptest";   // no data shops placed, no save written
            m_World = new World("ShopTests", WorldFlags.GameServer);
            m_Em = m_World.EntityManager;
            m_Em.CreateEntity(typeof(GameReady));
            var shopPrefab = m_Em.CreateEntity(typeof(Prefab), typeof(ShopMarker), typeof(LocalTransform));
            var gp = m_Em.CreateEntity(typeof(GamePrefabs));
            m_Em.SetComponentData(gp, new GamePrefabs { Shop = shopPrefab });
            m_Shop = ShopRules.Spawn(m_Em, shopPrefab, new float3(100f, 0.45f, 100f), -1);
            m_Conn = m_Em.CreateEntity(typeof(NetworkId));
            m_Em.SetComponentData(m_Conn, new NetworkId { Value = Nid });
            m_P = m_Em.CreateEntity(typeof(PlayerTag), typeof(Cash), typeof(GhostOwner), typeof(Gun), typeof(MissionState), typeof(PackageState),
                typeof(LocalTransform), typeof(PlayerSeat), typeof(MeleeBody));
            m_Em.SetComponentData(m_P, new GhostOwner { NetworkId = Nid });
            m_Em.SetComponentData(m_P, new MeleeBody { Health = 100 });
            var g = new Gun { Owned = AmmoRules.All }; g.SetReserve(GunSlot.Rifle, 30);
            m_Em.SetComponentData(m_P, g);
            m_Sys = m_World.GetOrCreateSystemManaged<ShopServerSystem>();
        }

        [TearDown]
        public void TearDown() { m_World.Dispose(); ViceArgs.Test = m_Test0; }

        /// One buy request, as the server receives it; returns the reply the server sends back to that connection.
        ShopReplyRpc Buy(int item)
        {
            var r = m_Em.CreateEntity();
            m_Em.AddComponentData(r, new ShopBuyRpc { Item = item });
            m_Em.AddComponentData(r, new ReceiveRpcCommandRequest { SourceConnection = m_Conn });
            m_Sys.Update();
            using var q = m_Em.CreateEntityQuery(ComponentType.ReadOnly<ShopReplyRpc>(), ComponentType.ReadOnly<SendRpcCommandRequest>());
            using var es = q.ToEntityArray(Allocator.Temp);
            Assert.AreEqual(1, es.Length, "one reply per request");
            Assert.AreEqual(m_Conn, m_Em.GetComponentData<SendRpcCommandRequest>(es[0]).TargetConnection, "the reply goes to the buyer");
            var rep = m_Em.GetComponentData<ShopReplyRpc>(es[0]);
            m_Em.DestroyEntity(es);
            using var left = m_Em.CreateEntityQuery(typeof(ShopBuyRpc));
            Assert.AreEqual(0, left.CalculateEntityCount(), "the request is consumed");
            return rep;
        }

        void At(float metres, int cash)
        {
            m_Em.SetComponentData(m_P, LocalTransform.FromPosition(new float3(100f + metres, 0.45f, 100f)));
            m_Em.SetComponentData(m_P, new Cash { Value = cash });
        }

        int CashNow => m_Em.GetComponentData<Cash>(m_P).Value;
        int Rifle => m_Em.GetComponentData<Gun>(m_P).Reserve(GunSlot.Rifle);

        [Test]
        public void BuyChecksCashAndRange()
        {
            var d = GameLoopData.Get;   // the shipped StreamingAssets/gameloop.json
            int item = System.Array.FindIndex(d.shopItems, it => it.kind == "ammo" && it.slot == GunSlot.Rifle);
            Assert.GreaterOrEqual(item, 0, "the shop sells rifle ammo");
            Assert.AreEqual(100, d.shopItems[item].price, "rifle ammo $100");
            Assert.AreEqual(60, d.shopItems[item].rounds, "rifle ammo x60");
            Assert.That(d.shopRange, Is.GreaterThanOrEqualTo(2f).And.LessThan(6f), "2 m is in range, 6 m is not");
            Assert.GreaterOrEqual(d.shops.Length, 2, "a shop in CharLab and one in MiniCity");

            // 1000 cash at 2 m: bought, cash 900, rifle reserve +60
            At(2f, 1000);
            var rep = Buy(item);
            Assert.AreEqual(1, rep.Ok, rep.Text.ToString());
            Assert.AreEqual(900, CashNow, "cash 1000 -> 900");
            Assert.AreEqual(30 + 60, Rifle, "rifle reserve +60");
            Assert.AreEqual("Bought Rifle ammo", rep.Text.ToString());

            // 50 cash at 2 m: refused, nothing changes
            At(2f, 50);
            rep = Buy(item);
            Assert.AreEqual(0, rep.Ok);
            Assert.AreEqual(ShopRules.NoCash, rep.Text.ToString(), "the reason shown");
            Assert.AreEqual("Not enough cash", ShopRules.NoCash);
            Assert.AreEqual(50, CashNow, "cash unchanged");
            Assert.AreEqual(90, Rifle, "reserve unchanged");

            // 1000 cash at 6 m: refused, nothing changes
            At(6f, 1000);
            rep = Buy(item);
            Assert.AreEqual(0, rep.Ok);
            Assert.AreEqual(ShopRules.TooFar, rep.Text.ToString());
            Assert.AreEqual(1000, CashNow, "cash unchanged");
            Assert.AreEqual(90, Rifle, "reserve unchanged");

            // ammo for a gun the player lacks is refused; the gun itself sells
            At(2f, 10000);
            var g = m_Em.GetComponentData<Gun>(m_P); g.Owned = AmmoRules.Start; m_Em.SetComponentData(m_P, g);
            rep = Buy(item);
            Assert.AreEqual(0, rep.Ok);
            Assert.AreEqual(ShopRules.NoGun, rep.Text.ToString());
            Assert.AreEqual(10000, CashNow);
            int rifleGun = System.Array.FindIndex(d.shopItems, it => it.kind == "gun" && it.slot == GunSlot.Rifle);
            Assert.GreaterOrEqual(rifleGun, 0, "the shop sells the rifle");
            rep = Buy(rifleGun);
            Assert.AreEqual(1, rep.Ok, rep.Text.ToString());
            Assert.IsTrue(m_Em.GetComponentData<Gun>(m_P).Owns(GunSlot.Rifle), "the rifle is the player's");
            Assert.AreEqual(10000 - d.shopItems[rifleGun].price, CashNow);
            Assert.AreEqual(90 + d.shopItems[rifleGun].rounds, Rifle);
        }
    }
}
