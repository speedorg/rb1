using System;
using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Netcode;
using Unity.Transforms;

namespace Vice.Tests
{
    /// The skip-resim fork's compare rule (ViceSkipResimulation.cs): only float words get a tolerance (ToleranceUnits
    /// quantization steps, or ULPs unquantized); integers, enums, bools, ticks, entities and [SkipResimExact] floats
    /// (Health, Poise) compare exactly. On main a server-side Cash +3 or
    /// MissionState.Step +1 counted as "matches the prediction" and never reached the owner's own world
    /// (tools/resim-small-change.sh fails there; its log check also guards the masks being filled at runtime).
    public class ResimTests
    {
        enum Mode : byte { A, B }
        struct Mixed   // not a component: no generated serializer
        {
            [GhostField(Quantization = 1000)] public float3 P;
            [GhostField] public byte Flag;
            [GhostField(SendData = false)] public int Local;
            [GhostField] public Mode M;
            [GhostField(Quantization = 10), SkipResimExact] public float Health;
            [GhostField] public float Raw;
            [GhostField(Quantization = 1)] public float Rpm;
            public int NotSent;
        }
        struct Odd { [GhostField] public FixedString32Bytes Name; [GhostField] public float F; }
        struct Seat { [GhostField] public Entity Car; [GhostField(Quantization = 10)] public float Speed; }
        struct Padded { [GhostField] public uint Seq; [GhostField] public ulong H; }

        [Test]
        public void OnlyFloatWordsGetTheTolerance()
        {
            Assert.AreEqual(new byte[] { 0 }, SkipResimulationRules.FloatWords(typeof(Cash), 4), "cash: exact");
            Assert.AreEqual(new byte[] { 0, 0, 0, 0, 0, 0 }, SkipResimulationRules.FloatWords(typeof(MissionState), 24), "mission state: exact");
            Assert.AreEqual(new byte[] { 0 }, SkipResimulationRules.FloatWords(typeof(Wanted), 4), "wanted stars: exact");
            Assert.AreEqual(new[] { 1000, 1000, 1000, 0, 0, 0, -1, 1 }, SkipResimulationRules.WordQuant(typeof(Mixed), 32), "per field, in order, SendData only");
            Assert.IsNull(SkipResimulationRules.WordQuant(typeof(Mixed), 36), "size disagrees with the serializer: unknown, exact");
            Assert.IsNull(SkipResimulationRules.WordQuant(typeof(Odd), 40), "a field type it cannot map: exact");
            Assert.IsNull(SkipResimulationRules.WordQuant(typeof(Padded), 16), "a 64-bit field after an odd word: padding, exact");
            Assert.AreEqual(new byte[] { 0, 0, 1 }, SkipResimulationRules.FloatWords(typeof(Seat), 12), "an entity is two exact words");
            // the character body's layout is its variant's (KinematicCharacterBody has no [GhostField]s itself)
            Assert.AreEqual(new byte[] { 0, 1, 1, 1, 0, 0, 1, 1, 1, 1, 1, 1 }, SkipResimulationRules.FloatWords(typeof(KinematicCharacterBody_ViceVariant), 48));
            var lt = SkipResimulationRules.FloatWords(typeof(LocalTransform), 32);
            Assert.IsTrue(Array.TrueForAll(lt, b => b == 1), "transform base type: all float");

            // tolerance per word: tol steps for every quantized float (the car's requantised Q1/Q100 fields, 383a7fe, keep their slack)
            Assert.AreEqual(8, SkipResimulationRules.Tol(1000, 8)); Assert.AreEqual(8, SkipResimulationRules.Tol(10, 8)); Assert.AreEqual(0, SkipResimulationRules.Tol(SkipResimulationRules.EntityWord, 8));
            Assert.AreEqual(new byte[] { 0, 0, 0, 0, 0 }, SkipResimulationRules.FloatWords(typeof(MeleeBody), 20), "health and poise: exact by opt-in");
            Assert.AreEqual(0, SkipResimulationRules.FloatWords(typeof(CarHealth), 12)[0], "car health: exact by opt-in");
            Assert.AreEqual(new[] { SkipResimulationRules.EntityWord, 0, 10 }, SkipResimulationRules.WordQuant(typeof(Seat), 12), "an entity's ghost id word is marked");
            Assert.AreEqual(8, SkipResimulationRules.Tol(1, 8)); Assert.AreEqual(8, SkipResimulationRules.Tol(-1, 8)); Assert.AreEqual(0, SkipResimulationRules.Tol(0, 8));
            var q = SkipResimulationRules.WordQuant(typeof(Mixed), 32);
            var mine = new[] { 1000, 2000, 3000, 1, 0, 50, 7, 3000 };
            Assert.IsTrue(SkipResimulationRules.WordsMatch(mine, new[] { 1006, 1995, 3000, 1, 0, 50, 12, 3008 }, q, 8), "float jitter within tolerance (Rpm at Q1: 8 rpm)");
            Assert.IsFalse(SkipResimulationRules.WordsMatch(mine, new[] { 1000, 2000, 3000, 0, 0, 50, 7, 3000 }, q, 8), "flag 1 -> 0 is a change");
            Assert.IsFalse(SkipResimulationRules.WordsMatch(mine, new[] { 1000, 2000, 3000, 1, 1, 50, 7, 3000 }, q, 8), "enum A -> B is a change");
            Assert.IsFalse(SkipResimulationRules.WordsMatch(mine, new[] { 1000, 2000, 3000, 1, 0, 49, 7, 3000 }, q, 8), "health -0.1 is a change");
            Assert.IsFalse(SkipResimulationRules.WordsMatch(new[] { 0 }, new[] { 5 }, SkipResimulationRules.WordQuant(typeof(Cash), 4), 8), "cash +5 is a change");
            Assert.IsFalse(SkipResimulationRules.WordsMatch(mine, new[] { 1020, 2000, 3000, 1, 0, 50, 7, 3000 }, q, 8), "a real move still mismatches");
            // unquantized floats: ULPs on ordered bits, so +0 / -0 (and tiny values either side of zero) are close
            int pz = BitConverter.SingleToInt32Bits(0f), nz = BitConverter.SingleToInt32Bits(-0f), ntiny = BitConverter.SingleToInt32Bits(-1e-45f);
            Assert.IsTrue(SkipResimulationRules.WordsMatch(new[] { pz }, new[] { nz }, new[] { -1 }, 8), "+0 vs -0");
            Assert.IsTrue(SkipResimulationRules.WordsMatch(new[] { BitConverter.SingleToInt32Bits(1e-45f) }, new[] { ntiny }, new[] { -1 }, 8), "denormals either side of zero");
            Assert.IsFalse(SkipResimulationRules.WordsMatch(new[] { BitConverter.SingleToInt32Bits(1f) }, new[] { BitConverter.SingleToInt32Bits(-1f) }, new[] { -1 }, 8), "1 vs -1");
        }

        /// The Entity-word exception (82a07b4): a server reference to a ghost this client does not have records as 0 and
        /// is not a mismatch; a reference to a ghost it has must still compare exactly (else a server-set seat or attacker
        /// would never reach the owner, the Cash bug for entities).
        [Test]
        public void EntityWordExceptionOnlyForGhostsTheClientLacks()
        {
            Assert.IsTrue(SkipResimulationRules.UnresolvedEntity(0, 17, false), "ghost not on this client: same as applying (Entity.Null)");
            Assert.IsFalse(SkipResimulationRules.UnresolvedEntity(0, 17, true), "ghost on this client: a real change");
            Assert.IsFalse(SkipResimulationRules.UnresolvedEntity(12, 17, false), "client had another entity: a real change");
            Assert.IsFalse(SkipResimulationRules.UnresolvedEntity(17, 0, false), "server cleared it: a real change");
        }

        /// Every Vice ghost component (and variant) has a layout the compare can read, so none silently goes all-exact
        /// (a rollback storm the tests would not see). The variant check uses the same hash function as the runtime map,
        /// so it cannot catch a hash that disagrees with the generator's: only tools/resim-small-change.sh step 2 (the
        /// runtime mask log has no unknown layout) guards that; do not drop it as redundant. DamageNet is all integer (exact is right) and has padding.
        [Test]
        public void EveryViceGhostComponentHasAKnownLayout()
        {
            var allow = new HashSet<string> { nameof(DamageNet) };
            var bad = new List<string>();
            int n = 0, variants = 0;
            foreach (var t in typeof(Cash).Assembly.GetTypes())
            {
                if (!t.IsValueType || t.IsEnum || allow.Contains(t.Name)) continue;
                bool ghost = Attribute.IsDefined(t, typeof(GhostComponentVariationAttribute));
                foreach (var f in t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                    if (Attribute.IsDefined(f, typeof(GhostFieldAttribute))) { ghost = true; break; }
                if (!ghost) continue;
                n++;
                if (SkipResimulationRules.Layout(t) == null) { bad.Add(t.Name); continue; }
                // a variant must be what the runtime maps for its component's serializer (not the field-less base type)
                var v = (GhostComponentVariationAttribute)Attribute.GetCustomAttribute(t, typeof(GhostComponentVariationAttribute));
                if (v != null)
                {
                    var ct = ComponentType.ReadWrite(v.ComponentType);
                    var mapped = SkipResimulationRules.SerializedType(ct, GhostVariantsUtility.UncheckedVariantHashNBC(t, ct));
                    if (mapped != t) bad.Add($"{t.Name} (runtime maps {mapped?.Name ?? "nothing"})");
                    variants++;
                }
            }
            Assert.Greater(n, 20, "found the Vice ghost components");
            Assert.Greater(variants, 0, "found the Vice variants (KinematicCharacterBody_ViceVariant)");
            Assert.IsEmpty(bad, "ghost components the skip-resim compare cannot map (all-exact): " + string.Join(", ", bad));
        }
    }
}
