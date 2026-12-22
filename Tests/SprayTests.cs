using NUnit.Framework;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Netcode.NetcodeTime;
using Unity.Physics;
using Unity.Transforms;
using ViceLife;

namespace Vice.Tests
{
    /// Spray garages (#23) on the real server path: SpraySystem runs tick by tick in a server World on a player-shaped entity
    /// driving a car parked in the first gameloop.json spray marker, with the Life singleton's HeatRec as the cop sighting
    /// record (SenseSystems HeatJob stamps CopSeenT when a cop or patrol-car driver sees a wanted player).
    public class SprayTests
    {
        World m_World;
        EntityManager m_Em;
        Entity m_Time, m_Life, m_P, m_Car;
        SystemHandle m_Sys;
        uint m_Tick = 100;
        const int Pid0 = 7;

        GameLoopData D => GameLoopData.Get;

        void Tick(int n)
        {
            for (int k = 0; k < n; k++)
            {
                m_Em.SetComponentData(m_Time, new NetworkTime { ServerTick = new NetworkTick(++m_Tick) });
                m_Sys.Update(m_World.Unmanaged);
            }
        }

        /// 2 stars in the Life heat (Heat 4), CopSeenT = seenAgo seconds before now.
        void Heat(float seenAgo)
        {
            float t = m_Em.GetComponentData<SimClock>(m_Life).T;
            var hb = m_Em.GetBuffer<HeatRec>(m_Life);
            hb.Clear();
            hb.Add(new HeatRec { Offender = Pid0, Heat = 4, Stars = 2, CopSeenT = t - seenAgo, LastCrimeT = -1e9f });
            m_Em.SetComponentData(m_P, new Wanted { Stars = 2 });
        }

        [SetUp]
        public void SetUp()
        {
            m_World = new World("SprayTests", WorldFlags.GameServer);
            m_Em = m_World.EntityManager;
            m_Time = m_Em.CreateEntity(typeof(NetworkTime));
            m_Life = m_Em.CreateEntity();
            m_Em.AddComponentData(m_Life, new SimClock { T = 500f, Dt = 1f / 60f });
            m_Em.AddBuffer<HeatRec>(m_Life);
            Assert.Greater(D.sprays.Length, 0, "gameloop.json has spray markers");
            var at = D.sprays[0].P;
            m_P = m_Em.CreateEntity(typeof(PlayerTag), typeof(PlayerSeat), typeof(Cash), typeof(Wanted), typeof(SprayState), typeof(LocalTransform));
            m_Em.AddComponentData(m_P, new Pid { Value = Pid0 });
            m_Car = m_Em.CreateEntity(typeof(ViceCar), typeof(PhysicsVelocity), typeof(CarHealth));
            m_Em.AddComponentData(m_Car, LocalTransform.FromPosition(at + new float3(1f, 0, 0)));
            m_Em.SetComponentData(m_Car, new ViceCar { Driver = m_P });
            m_Em.SetComponentData(m_Car, new CarHealth { Health = CarWreck.Row.health * 0.3f, State = CarFire.Ok });
            m_Em.SetComponentData(m_P, new PlayerSeat { Car = m_Car });
            m_Em.SetComponentData(m_P, new Cash { Value = 500 });
            m_Sys = m_World.GetOrCreateSystem<SpraySystem>();
            m_Sprays0 = SprayRules.Sprays;
        }

        [TearDown]
        public void TearDown() { m_World.Dispose(); }

        [Test]
        public void RefusedWhileSeen()
        {
            Heat(0.2f);   // a cop saw the player 0.2 s ago
            Tick(D.sprayStopTicks + 10);
            var s = m_Em.GetComponentData<SprayState>(m_P);
            Assert.AreEqual(SprayResult.Seen, s.Result, "refused: seen");
            Assert.AreEqual(1, s.Seq, "one result");
            Assert.AreEqual(2, m_Em.GetComponentData<Wanted>(m_P).Stars, "stars kept");
            Assert.AreEqual(4f, m_Em.GetBuffer<HeatRec>(m_Life)[0].Heat, "heat kept");
            Assert.AreEqual(500, m_Em.GetComponentData<Cash>(m_P).Value, "cash kept");
            Assert.AreEqual(CarWreck.Row.health * 0.3f, m_Em.GetComponentData<CarHealth>(m_Car).Health, 0.01f, "car not repaired");
        }

        [Test]
        public void SprayKeepsTheCrimeTimeSoWitnessesCannotRecountIt()
        {
            Heat(30f);
            float crimeT = m_Em.GetComponentData<SimClock>(m_Life).T - 25f;
            var hb = m_Em.GetBuffer<HeatRec>(m_Life); var r = hb[0]; r.LastCrimeT = crimeT; hb[0] = r;
            Tick(D.sprayStopTicks + 10);
            Assert.AreEqual(SprayResult.Done, m_Em.GetComponentData<SprayState>(m_P).Result, "sprayed");
            var after = m_Em.GetBuffer<HeatRec>(m_Life)[0];
            Assert.AreEqual(0f, after.Heat, "heat cleared");
            Assert.AreEqual(crimeT, after.LastCrimeT, "crime time kept: a witness report of that crime (CrimeT <= LastCrimeT) adds no heat again");
        }

        [Test]
        public void NoStarsAndWholeCarIsNotCharged()
        {
            m_Em.GetBuffer<HeatRec>(m_Life).Clear();
            m_Em.SetComponentData(m_P, new Wanted { Stars = 0 });
            m_Em.SetComponentData(m_Car, new CarHealth { Health = CarWreck.Row.health, State = CarFire.Ok });
            Tick(D.sprayStopTicks + 10);
            Assert.AreEqual(0, m_Em.GetComponentData<SprayState>(m_P).Seq, "no result, no banner");
            Assert.AreEqual(500, m_Em.GetComponentData<Cash>(m_P).Value, "cash kept");
            Assert.AreEqual(0, SprayRulesSprays(), "no respray counted");
            m_Em.SetComponentData(m_Car, new CarHealth { Health = CarWreck.Row.health * 0.5f, State = CarFire.Ok });
            Tick(D.sprayStopTicks + 10);
            Assert.AreEqual(0, m_Em.GetComponentData<SprayState>(m_P).Seq, "the visit latch holds until the car leaves the marker");
        }

        int m_Sprays0;
        int SprayRulesSprays() => SprayRules.Sprays - m_Sprays0;

        [Test]
        public void UnseenStopSpraysForCost()
        {
            Heat(30f);   // the last sighting is 30 s old
            Tick(D.sprayStopTicks - 5);
            Assert.AreEqual(0, m_Em.GetComponentData<SprayState>(m_P).Seq, "not before the full stop time");
            Assert.AreEqual(500, m_Em.GetComponentData<Cash>(m_P).Value);
            Tick(10);
            var s = m_Em.GetComponentData<SprayState>(m_P);
            Assert.AreEqual(SprayResult.Done, s.Result, "sprayed");
            Assert.AreEqual(0, m_Em.GetComponentData<Wanted>(m_P).Stars, "stars 0");
            var h = m_Em.GetBuffer<HeatRec>(m_Life)[0];
            Assert.AreEqual(0f, h.Heat, "Life heat cleared");
            Assert.AreEqual(0f, h.Stars, "Life stars cleared");
            Assert.AreEqual(500 - D.sprayCost, m_Em.GetComponentData<Cash>(m_P).Value, "paid");
            Assert.AreEqual(400, m_Em.GetComponentData<Cash>(m_P).Value, "500 - 100");
            Assert.AreEqual(CarWreck.Row.health, m_Em.GetComponentData<CarHealth>(m_Car).Health, 0.01f, "car health full");
            // staying in the marker does not spray again
            Tick(D.sprayStopTicks * 2);
            Assert.AreEqual(1, m_Em.GetComponentData<SprayState>(m_P).Seq, "once per visit");
            Assert.AreEqual(400, m_Em.GetComponentData<Cash>(m_P).Value);
        }

        /// Review of attempt 1: a burning car that is charged must come out repaired, fire out and fuse cancelled.
        [Test]
        public void BurningCarIsRepaired()
        {
            Heat(30f);
            m_Em.SetComponentData(m_Car, new CarHealth { Health = 0f, State = CarFire.Burning, FuseEnd = m_Tick + 100000 });
            Tick(D.sprayStopTicks + 10);
            Assert.AreEqual(SprayResult.Done, m_Em.GetComponentData<SprayState>(m_P).Result, "sprayed");
            Assert.AreEqual(400, m_Em.GetComponentData<Cash>(m_P).Value, "paid");
            var h = m_Em.GetComponentData<CarHealth>(m_Car);
            Assert.AreEqual(CarFire.Ok, h.State, "fire out");
            Assert.AreEqual(0u, h.FuseEnd, "fuse cancelled");
            Assert.AreEqual(CarWreck.Row.health, h.Health, 0.01f, "car health full");
        }

        [Test]
        public void WreckGetsNothing()
        {
            Heat(30f);
            m_Em.SetComponentData(m_Car, new CarHealth { Health = 0f, State = CarFire.Wrecked });
            Tick(D.sprayStopTicks + 10);
            Assert.AreEqual(0, m_Em.GetComponentData<SprayState>(m_P).Seq, "no result for a wreck");
            Assert.AreEqual(500, m_Em.GetComponentData<Cash>(m_P).Value, "cash kept");
            Assert.AreEqual(CarFire.Wrecked, m_Em.GetComponentData<CarHealth>(m_Car).State);
        }

        [Test]
        public void RefusedShortOfCash()
        {
            Heat(30f);
            m_Em.SetComponentData(m_P, new Cash { Value = 99 });
            Tick(D.sprayStopTicks + 10);
            var s = m_Em.GetComponentData<SprayState>(m_P);
            Assert.AreEqual(SprayResult.NeedCash, s.Result);
            Assert.AreEqual("Need $100", SprayRules.Banner(s.Result, D.sprayCost));
            Assert.AreEqual(99, m_Em.GetComponentData<Cash>(m_P).Value, "cash kept");
            Assert.AreEqual(2, m_Em.GetComponentData<Wanted>(m_P).Stars, "stars kept");
        }

        [Test]
        public void MovingCarDoesNotSpray()
        {
            Heat(30f);
            m_Em.SetComponentData(m_Car, new PhysicsVelocity { Linear = new float3(0, 0, 3f) });
            Tick(D.sprayStopTicks + 10);
            Assert.AreEqual(0, m_Em.GetComponentData<SprayState>(m_P).Seq, "a rolling car gets nothing");
            Assert.AreEqual(500, m_Em.GetComponentData<Cash>(m_P).Value);
        }
    }
}
