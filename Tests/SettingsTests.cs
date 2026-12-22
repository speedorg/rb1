using System.IO;
using NUnit.Framework;
using System.Reflection;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UIElements;

namespace Vice.Tests
{
    /// Ticket #19: pause menu settings (ViceSettings) and the Esc order (console, then pause panel) on the real ViceUI.
    public class SettingsTests
    {
        string m_Dir;

        [SetUp]
        public void SetUp()
        {
            m_Dir = Path.Combine(Path.GetTempPath(), "vice-settings-" + System.Guid.NewGuid().ToString("N"));
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(m_Dir)) Directory.Delete(m_Dir, true);
        }

        [Test]
        public void SaveLoadRoundTrip()
        {
            string path = Path.Combine(m_Dir, "settings.json");

            // in range: every value survives the file as written
            var a = new ViceSettings
            {
                MasterVolume = 0.3f, SfxVolume = 0.4f, MusicVolume = 0.5f, VoiceVolume = 0.6f,
                MouseSensitivity = 0.25f, PadSensitivity = 3.5f, InvertY = true, FieldOfView = 80f,
            };
            a.Save(path);
            Assert.IsTrue(File.Exists(path), "settings file written");
            var b = ViceSettings.Load(path);
            Assert.AreEqual(0.3f, b.MasterVolume, 1e-5f);
            Assert.AreEqual(0.4f, b.SfxVolume, 1e-5f);
            Assert.AreEqual(0.5f, b.MusicVolume, 1e-5f);
            Assert.AreEqual(0.6f, b.VoiceVolume, 1e-5f);
            Assert.AreEqual(0.25f, b.MouseSensitivity, 1e-5f);
            Assert.AreEqual(3.5f, b.PadSensitivity, 1e-5f);
            Assert.IsTrue(b.InvertY);
            Assert.AreEqual(80f, b.FieldOfView, 1e-5f);

            // out of range in the file (hand-edited / old build): clamped on load
            File.WriteAllText(path, "{\"MasterVolume\":2,\"SfxVolume\":-1,\"MusicVolume\":7,\"VoiceVolume\":-0.5," +
                                    "\"MouseSensitivity\":0.01,\"PadSensitivity\":9,\"InvertY\":false,\"FieldOfView\":400}");
            var c = ViceSettings.Load(path);
            Assert.AreEqual(1f, c.MasterVolume);
            Assert.AreEqual(0f, c.SfxVolume);
            Assert.AreEqual(1f, c.MusicVolume);
            Assert.AreEqual(0f, c.VoiceVolume);
            Assert.AreEqual(0.1f, c.MouseSensitivity, 1e-6f);
            Assert.AreEqual(5f, c.PadSensitivity);
            Assert.IsFalse(c.InvertY);
            Assert.AreEqual(ViceSettings.MaxFov, c.FieldOfView);

            // out of range in memory: clamped on save, so the file never holds a bad value
            var d = new ViceSettings { MouseSensitivity = 50f, PadSensitivity = 0f, MasterVolume = 3f, VoiceVolume = -2f };
            d.Save(path);
            var e = ViceSettings.Load(path);
            Assert.AreEqual(5f, e.MouseSensitivity);
            Assert.AreEqual(0.1f, e.PadSensitivity, 1e-6f);
            Assert.AreEqual(1f, e.MasterVolume);
            Assert.AreEqual(0f, e.VoiceVolume);
            StringAssert.Contains("\"MouseSensitivity\": 5", File.ReadAllText(path));

            // missing file: defaults
            var f = ViceSettings.Load(Path.Combine(m_Dir, "none.json"));
            Assert.AreEqual(1f, f.MouseSensitivity);
            Assert.AreEqual(1f, f.MasterVolume);
        }

        [Test]
        public void PauseFreezesOnlySinglePlayer()
        {
            // #74: one host player stops time; split screen, a second player or connection, or a client role keep running
            Assert.IsTrue(ViceUI.ShouldFreeze(true, "host", false, 1, 1), "single player host freezes");
            Assert.IsTrue(ViceUI.ShouldFreeze(true, "host", false, 0, 1), "before the player spawns: still single player");
            Assert.IsFalse(ViceUI.ShouldFreeze(false, "host", false, 1, 1), "panel closed: no freeze");
            Assert.IsFalse(ViceUI.ShouldFreeze(true, "host", true, 1, 1), "split screen keeps running");
            Assert.IsFalse(ViceUI.ShouldFreeze(true, "host", false, 2, 2), "second player keeps running");
            Assert.IsFalse(ViceUI.ShouldFreeze(true, "host", false, 1, 2), "a joining connection keeps running");
            Assert.IsFalse(ViceUI.ShouldFreeze(true, "client", false, 1, 1), "a remote client cannot stop the server");
            Assert.IsFalse(ViceUI.ShouldFreeze(true, "server", false, 0, 0), "dedicated server never pauses");
        }

        [Test]
        public void EscClosesConsoleBeforePause()
        {
            // the real player path: a keyboard device gets an Esc press, ViceUI.Update reads it (Update -> PauseKeys ->
            // Escape), and the pause panel's visibility in the built UI tree is checked, not only the flags
            // run player input updates in edit mode, so wasPressedThisFrame works as in a game frame; the flag is put back
            const string flag = "RUN_PLAYER_UPDATES_IN_EDIT_MODE";
            var settings = InputSystem.settings;
            bool flagWas = (bool)typeof(InputSettings).GetMethod("IsFeatureEnabled", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Invoke(settings, new object[] { flag });
            settings.SetInternalFeatureFlag(flag, true);
            var kb = InputSystem.AddDevice<Keyboard>("SettingsTestsKeyboard");
            kb.MakeCurrent();
            var go = new GameObject("ViceUI test");
            try
            {
                var ui = go.AddComponent<ViceUI>();
                var root = new VisualElement();
                ui.Build(root);
                var pause = root.Q(className: "vice-pause");
                Assert.IsNotNull(pause, "pause panel built");
                Assert.IsFalse(ViceUI.PauseOpen);
                Assert.AreEqual(DisplayStyle.None, pause.style.display.value);

                Press(kb, Key.Backquote, ui);                  // backquote opens the console
                Assert.IsTrue(ViceUI.ConsoleOpen, "backquote opens the console");
                Assert.IsTrue(ClientInputSystem.Suppressed, "console blocks local input");

                Press(kb, Key.Escape, ui);                     // first Esc: the console closes, no pause
                Assert.IsFalse(ViceUI.ConsoleOpen, "Esc closes the console");
                Assert.IsFalse(ViceUI.PauseOpen, "the pause panel stays closed");
                Assert.AreEqual(DisplayStyle.None, pause.style.display.value, "pause panel hidden");
                Assert.IsFalse(ClientInputSystem.Suppressed);

                Press(kb, Key.Escape, ui);                     // second Esc: the pause panel opens
                Assert.IsTrue(ViceUI.PauseOpen, "second Esc opens the pause panel");
                Assert.AreEqual(DisplayStyle.Flex, pause.style.display.value, "pause panel shown");
                var labels = pause.Query<Button>().ToList().ConvertAll(b => b.text);
                CollectionAssert.IsSubsetOf(new[] { "Resume", "Settings", "Quit" }, labels);
                Assert.IsTrue(ClientInputSystem.Suppressed, "pause blocks local input");
                Assert.AreEqual(1f, Time.timeScale, "no host world here: no time stop");
                Assert.IsFalse(ViceUI.TimeFrozen);
            }
            finally
            {
                // reset by hand: closing through SetPause(false) would save to the user's persistentDataPath
                ViceUI.PauseOpen = false; ViceUI.ConsoleOpen = false; ViceUI.MapOpen = false; ClientInputSystem.Suppressed = false;
                Object.DestroyImmediate(go);
                InputSystem.RemoveDevice(kb);
                settings.SetInternalFeatureFlag(flag, flagWas);
            }
        }

        /// One frame with the key down (ViceUI.Update runs, as the player loop would), then one with it up.
        static void Press(Keyboard kb, Key key, ViceUI ui)
        {
            var update = typeof(ViceUI).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(update, "ViceUI.Update");
            InputSystem.QueueStateEvent(kb, new KeyboardState(key));
            InputSystem.Update();
            Assert.IsTrue(kb[key].wasPressedThisFrame, key + " press reached the keyboard");
            update.Invoke(ui, null);
            InputSystem.QueueStateEvent(kb, new KeyboardState());
            InputSystem.Update();
            update.Invoke(ui, null);
        }
    }
}
