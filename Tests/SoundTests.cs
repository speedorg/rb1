using System.Collections.Generic;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEngine;

namespace Vice.Tests
{
    /// Ticket #14: the client's one-shot voice pool (the SoundPool SoundSystem plays every cue through).
    public class SoundTests
    {
        [Test]
        public void PoolNeverExceedsVoices()
        {
            var root = new GameObject("SoundTests");
            try
            {
                var pool = new SoundPool(root.transform, ViceSound.Group("Sfx"));
                Assert.AreEqual(24, pool.VoiceCount);
                var rng = new Unity.Mathematics.Random(14);
                var dists = new List<float>();
                float3 listener = new float3(5f, 1f, -3f);
                var cues = new[] { SoundCue.Pistol, SoundCue.Rifle, SoundCue.Launcher, SoundCue.Explosion, SoundCue.Crash, SoundCue.Punch, SoundCue.Kick, SoundCue.Footstep };
                for (int i = 0; i < 200; i++)
                {
                    float3 p = listener + rng.NextFloat3Direction() * rng.NextFloat(1f, 300f);
                    dists.Add(math.distance(p, listener));
                    pool.Request(cues[i % cues.Length], p);
                }
                int started = pool.Flush(listener, 10f);

                Assert.AreEqual(24, started, "voices started");
                Assert.AreEqual(24, pool.Active(10f), "voices playing");
                int played = 0; foreach (var n in pool.Played) played += n;
                Assert.AreEqual(24, played, "cues counted");
                Assert.AreEqual(200, pool.Requested);
                Assert.AreEqual(176, pool.Dropped);

                dists.Sort();
                float cut = dists[23];
                var got = new List<float>();
                for (int v = 0; v < pool.VoiceCount; v++)
                {
                    Assert.IsTrue(pool.Busy(v, 10f));
                    got.Add(math.distance(pool.VoicePos(v), listener));
                }
                got.Sort();
                for (int k = 0; k < 24; k++) Assert.AreEqual(dists[k], got[k], 1e-3f, $"voice {k} is not the {k}th nearest cue");
                Assert.LessOrEqual(got[23], cut + 1e-3f);

                // the next frame: one far cue cannot steal a voice, one cue nearer than the farthest playing one does
                pool.Request(SoundCue.Pistol, listener + new float3(0, 0, 400f));
                Assert.AreEqual(0, pool.Flush(listener, 10.01f));
                pool.Request(SoundCue.Pistol, listener + new float3(0.5f, 0, 0));
                Assert.AreEqual(1, pool.Flush(listener, 10.02f));
                Assert.AreEqual(24, pool.Active(10.02f));
                float farthest = 0; for (int v = 0; v < pool.VoiceCount; v++) farthest = math.max(farthest, math.distance(pool.VoicePos(v), listener));
                Assert.AreEqual(dists[22], farthest, 1e-3f, "the farthest voice was the one stolen");
            }
            finally { Object.DestroyImmediate(root); }
        }
    }
}
