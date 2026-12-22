using NUnit.Framework;
using UnityEngine;

namespace Vice.Tests
{
    /// Ticket #73: the built game plays sound unless started with -vice-mute; the pause menu's Sfx and Music sliders (their
    /// ViceSettings values, applied the way the sliders apply them) reach the ViceMixer group volumes.
    public class AudioDefaultTests
    {
        [Test]
        public void PlayerBuildIsAudibleByDefault()
        {
            Assert.IsTrue(AudioMute.AudibleWith(new[] { "Vice.exe" }), "no args: audible");
            Assert.IsTrue(AudioMute.AudibleWith(new[] { "Vice.exe", "-vice-scene", "MiniCity" }), "other args: audible");
            Assert.IsFalse(AudioMute.AudibleWith(new[] { "Vice.exe", "-vice-mute" }), "-vice-mute: silent");

            var s = ViceSettings.Current;
            float master = s.MasterVolume, sfx = s.SfxVolume, music = s.MusicVolume, listener = AudioListener.volume;
            bool on = AudioMute.On;
            try
            {
                AudioMute.On = true; s.MasterVolume = 0.8f; s.SfxVolume = 0.5f; s.MusicVolume = 0.25f;
                ViceSettings.Apply();
                Assert.AreEqual(0.8f, AudioListener.volume, 1e-4f, "master on the listener");
                var mixer = ViceSound.Mixer;
                Assert.IsNotNull(mixer, "ViceMixer");
                Assert.IsTrue(mixer.GetFloat(AudioMute.SfxParam, out _), "SfxVolume exposed");
                Assert.IsTrue(mixer.GetFloat(AudioMute.MusicParam, out _), "MusicVolume exposed");
                Assert.AreEqual(20f * Mathf.Log10(0.5f), AudioMute.SfxDb, 0.05f, "sfx slider -> Sfx group dB");
                Assert.AreEqual(20f * Mathf.Log10(0.25f), AudioMute.MusicDb, 0.05f, "music slider -> Music group dB");
                s.SfxVolume = 0f; ViceSettings.Apply();
                Assert.LessOrEqual(AudioMute.SfxDb, -79f, "sfx 0 = off");

                AudioMute.On = false; ViceSettings.Apply();
                Assert.AreEqual(0f, AudioListener.volume, "-vice-mute keeps the listener at 0");
            }
            finally
            {
                s.MasterVolume = master; s.SfxVolume = sfx; s.MusicVolume = music; AudioMute.On = on;
                ViceSettings.Apply(); AudioListener.volume = listener;
            }
        }
    }
}
