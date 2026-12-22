using NUnit.Framework;
using UnityEngine;

namespace Vice.Tests
{
    /// Ticket #41: the car radio's station data, key cycle and shared station clock (CarRadio, the code CarRadioSystem runs).
    public class CarRadioTests
    {
        [Test]
        public void ThreeStationsOfStreamedMusicOutsideResources()
        {
            var t = CarRadio.Table;
            Assert.IsNotNull(t, "Resources/RadioStations");
            Assert.AreEqual(3, t.Stations.Length);
            foreach (var s in t.Stations)
            {
                Assert.IsFalse(string.IsNullOrEmpty(s.Name));
                Assert.Greater(s.Playlist.Length, 0, s.Name);
                foreach (var c in s.Playlist)
                {
                    Assert.IsNotNull(c, s.Name);
                    Assert.Greater(c.length, 30f, c.name);
                    Assert.AreEqual(AudioClipLoadType.Streaming, c.loadType, c.name);
#if UNITY_EDITOR
                    string path = UnityEditor.AssetDatabase.GetAssetPath(c);
                    StringAssert.StartsWith("Assets/Vice/Art/Audio/Radio/", path);
                    StringAssert.DoesNotContain("/Resources/", path);
#endif
                }
            }
        }

        [Test]
        public void KeyCyclesThreeStationsAndOff()
        {
            int s = 0;
            var seen = new System.Collections.Generic.List<int> { s };
            for (int i = 0; i < 5; i++) { s = CarRadio.Next(s, 3); seen.Add(s); }
            CollectionAssert.AreEqual(new[] { 0, 1, 2, CarRadio.Off, 0, 1 }, seen);
        }

        [Test]
        public void SharedClockResumesMidSong()
        {
            var len = new[] { 90f, 110f };
            Assert.IsTrue(CarRadio.Locate(len, 30.0, out int tr, out float pos));
            Assert.AreEqual(0, tr); Assert.AreEqual(30f, pos, 1e-3f);
            Assert.IsTrue(CarRadio.Locate(len, 150.0, out tr, out pos));    // leave at 30 s, come back 2 min later: song 2, 60 s in
            Assert.AreEqual(1, tr); Assert.AreEqual(60f, pos, 1e-3f);
            Assert.IsTrue(CarRadio.Locate(len, 200.0 + 45.0, out tr, out pos)); // wraps around the playlist
            Assert.AreEqual(0, tr); Assert.AreEqual(45f, pos, 1e-3f);
            Assert.IsFalse(CarRadio.Locate(new float[0], 10.0, out _, out _));
        }
    }
}
