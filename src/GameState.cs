using System;
using System.Linq;
using System.Text.RegularExpressions;
using GlobalEnums;
using HarmonyLib;
using HutongGames.PlayMaker.Actions;
using TeamCherry.Localization;
using UnityEngine;

namespace SilksongPresence
{
    /// <summary>What we show. Built on the main thread (Unity reads), serialised to JSON for the IPC thread.</summary>
    internal sealed class Snapshot
    {
        public bool InMenu;
        public string Area, Boss, Mode, Coop;
        public int Act, Percent;
        public long Start;

        public string ToActivityJson()
        {
            string details, state, large;
            if (InMenu)
            {
                details = "In the main menu";
                state = null;
                large = "Hollow Knight: Silksong";
            }
            else
            {
                details = Boss != null ? "Fighting " + Boss : Area;
                state = string.Join(" · ", new[] { Boss != null ? Area : null, "Act " + Act, Percent + "%", Mode != "Normal" ? Mode : null, Coop }.Where(s => s != null));
                large = Area;
            }
            // the game's own save-slot mode emblems (art/normal.png, art/steelsoul.png)
            string small = Mode.StartsWith("Steel Soul") ? "steelsoul" : "normal";
            string smallText = InMenu ? null : Mode;
            return "{"
                + "\"details\":" + Json.Str(Clip(details))
                + (state != null ? ",\"state\":" + Json.Str(Clip(state)) : "")
                + ",\"timestamps\":{\"start\":" + Start + "}"
                + ",\"assets\":{\"large_image\":\"silksong\",\"large_text\":" + Json.Str(Clip(large))
                + (smallText != null ? ",\"small_image\":\"" + small + "\",\"small_text\":" + Json.Str(Clip(smallText)) : "")
                + "}}";
        }

        private static string Clip(string s) => s == null || s.Length <= 128 ? s : s.Substring(0, 127) + "…";
    }

    /// <summary>Reads PlayerData / GameManager. Call <see cref="Read"/> from the main thread only.</summary>
    internal sealed class Tracker
    {
        private static readonly string[] MenuScenes = { "Menu_Title", "Pre_Menu_Intro", "Quit_To_Menu", "Title_Screens" };

        private readonly long _launched = Now();
        private long _sessionStart;
        private bool _wasInMenu = true;
        private int _zoneCacheVersion = -1;
        private string _zoneName;

        public Snapshot Read()
        {
            var gm = GameManager.SilentInstance;
            string scene = gm ? gm.GetSceneNameString() : null;
            if (!gm || string.IsNullOrEmpty(scene) || MenuScenes.Contains(scene) || gm.playerData == null)
            {
                _wasInMenu = true;
                BossTracker.Clear();
                return new Snapshot { InMenu = true, Start = _launched, Mode = "Normal" };
            }

            PlayerData pd = gm.playerData;
            if (_wasInMenu)
            {
                _sessionStart = Now();  // every save load passes through the menu: restart the session clock
                _wasInMenu = false;
            }

            BossTracker.Update(scene);
            return new Snapshot
            {
                Area = AreaName(gm, scene),
                Boss = BossTracker.Name,
                Mode = pd.permadeathMode == PermadeathModes.On ? "Steel Soul"
                     : pd.permadeathMode == PermadeathModes.Dead ? "Steel Soul (shattered)"
                     : pd.bossRushMode ? "Boss Rush" : "Normal",
                Act = pd.blackThreadWorld ? 3 : pd.act2Started ? 2 : 1,
                Percent = Mathf.FloorToInt(pd.completionPercentage),
                Coop = Coop.Describe(),
                Start = _sessionStart,
            };
        }

        private string AreaName(GameManager gm, string scene)
        {
            if (scene == "Cinematic_Stag_travel") return "Riding the Bell Beast";
            if (gm.IsCinematicScene()) return "Watching a cutscene";

            // The game's own localised region name ("Map Zones" sheet), cached per scene-manager version.
            if (_zoneCacheVersion != CustomSceneManager.Version)
            {
                _zoneCacheVersion = CustomSceneManager.Version;
                MapZone zone = gm.GetCurrentMapZoneEnum();
                _zoneName = zone switch
                {
                    MapZone.NONE or MapZone.TEST_AREA => null,
                    MapZone.MEMORY => "A memory",
                    _ => Localised(zone.ToString(), "Map Zones") ?? Pretty(zone.ToString()),
                };
            }
            return _zoneName ?? Pretty(scene);
        }

        internal static string Localised(string key, string sheet)
        {
            if (!Language.Has(key, sheet)) return null;
            string s = Clean(Language.Get(key, sheet));
            return s.Length > 0 ? s : null;
        }

        internal static string Clean(string s) =>
            Regex.Replace(Regex.Replace(s ?? "", "<br>|<[^>]+>", " "), @"\s+", " ").Trim();

        /// <summary>"PATH_OF_BONE" / "Bone_East_10" → "Path Of Bone" / "Bone East"</summary>
        internal static string Pretty(string raw)
        {
            string s = Regex.Replace(raw.Replace('_', ' '), @"\b\d+\b|\b[a-z]\b", " ");
            s = Regex.Replace(s, @"\s+", " ").Trim().ToLowerInvariant();
            return s.Length == 0 ? raw : Regex.Replace(s, @"\b[a-z]", m => m.Value.ToUpperInvariant());
        }

        private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    /// <summary>
    /// Bosses announce themselves with the big title card (PlayMaker action DisplayBossTitle).
    /// We hook that, remember the boss's HealthManager, and drop the boss when it dies, vanishes or we leave the scene.
    /// </summary>
    [HarmonyPatch(typeof(DisplayBossTitle), nameof(DisplayBossTitle.OnEnter))]
    internal static class BossTracker
    {
        public static string Name { get; private set; }
        public static string LastKey { get; private set; }
        private static HealthManager _hm;
        private static bool _hadHm;
        private static string _scene;
        private static float _goneSince = -1;

        private static void Postfix(DisplayBossTitle __instance)
        {
            try
            {
                string key = __instance.bossTitle?.Value;
                if (string.IsNullOrEmpty(key)) return;
                GameObject owner = __instance.Owner;
                _hm = owner ? owner.GetComponent<HealthManager>() ?? owner.GetComponentInParent<HealthManager>() ?? owner.GetComponentInChildren<HealthManager>() : null;
                if (!_hm) _hm = HealthManager.EnumerateActiveEnemies().Where(h => h && !h.isDead).OrderByDescending(h => h.hp).FirstOrDefault();
                _hadHm = _hm;
                _scene = GameManager.SilentInstance ? GameManager.SilentInstance.GetSceneNameString() : null;
                _goneSince = -1;
                LastKey = key;
                Name = Title(key);
                Plugin.Debug($"boss title '{key}' -> '{Name}' (owner {(owner ? owner.name : "?")}, hm {(_hm ? _hm.name + " hp " + _hm.hp : "none")})");
                Plugin.Poke();
            }
            catch (Exception e) { Plugin.Debug("boss hook failed: " + e); }
        }

        /// <summary>Titles sheet holds KEY_SUPER + KEY_MAIN (e.g. "Moss" + "Mother"); fall back to the raw key.</summary>
        private static string Title(string key)
        {
            string main = Tracker.Localised(key + "_MAIN", "Titles");
            if (main == null) return Tracker.Localised(key, "Titles") ?? Tracker.Pretty(key);
            string super = Tracker.Localised(key + "_SUPER", "Titles");
            return super == null ? main : super + " " + main;
        }

        public static void Update(string scene)
        {
            if (Name == null) return;
            if (scene != _scene) { Clear(); return; }
            if (!_hadHm) return; // no health bar to watch: keep until the scene changes
            bool gone = !_hm || _hm.isDead || !_hm.gameObject.activeInHierarchy;
            if (!gone) { _goneSince = -1; return; }
            if (_goneSince < 0) _goneSince = Time.unscaledTime;
            else if (Time.unscaledTime - _goneSince > 6f) Clear(); // grace period for phase changes
        }

        public static void Clear()
        {
            if (Name != null) Plugin.Debug("boss cleared: " + Name);
            Name = null;
            _hm = null;
            _hadHm = false;
        }
    }

    /// <summary>SSMP co-op status via reflection, so the plugin has no hard dependency on SSMP.</summary>
    internal static class Coop
    {
        private static bool _broken;

        public static string Describe()
        {
            if (_broken || !Plugin.ShowCoop) return null;
            try
            {
                if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("ssmp", out var info) || info.Instance == null) return null;
                object client = Field(Field(info.Instance, "_gameManager"), "_clientManager");
                object net = Field(client, "_netClient");
                if (net == null || !(bool)AccessTools.Property(net.GetType(), "IsConnected").GetValue(net)) return null;
                var players = (System.Collections.ICollection)AccessTools.Property(client.GetType(), "Players").GetValue(client);
                int n = players.Count + 1; // remote players + us
                return n > 1 ? $"co-op · {n} players" : "co-op";
            }
            catch (Exception e)
            {
                _broken = true;
                Plugin.Debug("SSMP status unavailable: " + e.Message);
                return null;
            }
        }

        private static object Field(object o, string name) => o == null ? null : AccessTools.Field(o.GetType(), name)?.GetValue(o);
    }
}
