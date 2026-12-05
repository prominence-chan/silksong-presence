using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongPresence
{
    [BepInPlugin("com.prominence-chan.silksongpresence", "Silksong Presence", "1.0.0")]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string DefaultClientId = "1578725167696183326";

        private static Plugin _self;
        private static ManualLogSource _log;
        private static StreamWriter _debugLog;
        private static float _nextPoll;

        internal static bool ShowCoop => _self._showCoop.Value;

        private ConfigEntry<string> _clientId;
        private ConfigEntry<bool> _showCoop, _debug;
        private ConfigEntry<float> _pollSeconds;
        private DiscordIpc _ipc;
        private readonly Tracker _tracker = new Tracker();
        private bool _pollFailed;

        private void Awake()
        {
            _self = this;
            _log = Logger;
            _clientId = Config.Bind("Discord", "ClientId", DefaultClientId, "Discord application (client) id used for Rich Presence.");
            _showCoop = Config.Bind("Presence", "ShowCoop", true, "Show SSMP co-op status (e.g. \"co-op · 2 players\").");
            _pollSeconds = Config.Bind("Presence", "PollSeconds", 2f, "How often game state is sampled. Discord updates are only sent when something changed (at most one per 5s).");
            _debug = Config.Bind("Debug", "PayloadLog", true, "Write every presence payload to BepInEx/plugins/SilksongPresence/presence-debug.log.");

            if (_debug.Value)
            {
                try
                {
                    string dir = Path.GetDirectoryName(Info.Location);
                    _debugLog = new StreamWriter(Path.Combine(dir, "presence-debug.log"), false) { AutoFlush = true };
                }
                catch (Exception e) { Logger.LogWarning("Could not open debug log: " + e.Message); }
            }

            new Harmony(Info.Metadata.GUID).PatchAll(typeof(BossTracker));
            SceneManager.activeSceneChanged += (_, __) => Poke();
            Application.quitting += () => _ipc?.Dispose();
            _ipc = new DiscordIpc(_clientId.Value.Trim(), m => { Logger.LogInfo(m); Debug(m); }, Debug);
            Logger.LogInfo($"Silksong Presence loaded (client id {_clientId.Value})");
        }

        private void Update()
        {
            if (Time.unscaledTime < _nextPoll) return;
            _nextPoll = Time.unscaledTime + Mathf.Max(0.5f, _pollSeconds.Value);
            try
            {
                _ipc.SetActivity(_tracker.Read().ToActivityJson());
            }
            catch (Exception e)
            {
                if (!_pollFailed) Logger.LogWarning("Presence poll failed (further errors go to the debug log only): " + e);
                else Debug("poll failed: " + e.Message);
                _pollFailed = true;
            }
        }

        private void OnDestroy() => _ipc?.Dispose();

        /// <summary>Re-sample on the next frame (scene change, boss title).</summary>
        internal static void Poke() => _nextPoll = 0;

        internal static void Debug(string msg)
        {
            var w = _debugLog;
            if (w == null) return;
            lock (w) w.WriteLine(DateTime.Now.ToString("HH:mm:ss ") + msg);
        }
    }
}
