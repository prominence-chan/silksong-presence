# Silksong Presence

Discord Rich Presence for Hollow Knight: Silksong (BepInEx 5). Shows:

- **area** — the game's own localised region name (e.g. "Bone Bottom", "Deep Docks"), from the scene's `MapZone`
- **boss** — "Fighting &lt;boss&gt;" while a boss title card has been shown and the boss is alive
- **elapsed time** for the current session (restarts whenever a save is loaded)
- **mode** — small icon = the game's own save-slot mode emblem (red disc = normal, black disc = Steel Soul),
  tooltip = mode name; non-normal modes are also appended to the text ("Act 1 · 0% · Steel Soul")
- **act** (1–3) and **completion %** (as of the last save, same number the save menu shows)
- **co-op** — "co-op · N players" when SSMP is connected (read via reflection, SSMP optional)

The Discord IPC client is pure managed C# over the unix socket (`$TMPDIR/discord-ipc-N`), no native
discord-rpc library, so it works fine with the game running under Rosetta. All socket I/O runs on a
background thread; the main thread only samples a few fields every 2s. Discord is updated only when
the payload changes, at most once per 5s.

## Install

1. Copy `SilksongPresence.dll` to `<game>/BepInEx/plugins/SilksongPresence/`.
2. Launch the game once; it creates `BepInEx/config/com.prominence-chan.silksongpresence.cfg`:

   ```ini
   [Discord]
   ClientId = <discord application id>
   [Presence]
   ShowCoop = true
   PollSeconds = 2
   [Debug]
   PayloadLog = true
   ```

   The Discord application needs Rich Presence art assets named `silksong` (large), `normal` and
   `steelsoul` (small). Source images are in `art/`: the game icon, and the `mode_select__0003_standard_tiny` /
   `mode_select__0000_ss_tiny` sprites from the game's `menu.spriteatlas` bundle, padded to 512² on transparent.
3. Discord desktop must be running with *Settings → Activity Privacy → Share your activity* on.

Every payload sent is logged to `BepInEx/plugins/SilksongPresence/presence-debug.log`
(boss title keys too, handy if a boss name comes out wrong); connection events go to `BepInEx/LogOutput.log`.

## Build

Needs the .NET SDK (8+) and the game's DLLs for compile-time references only (not redistributed, `lib/` is gitignored):

```sh
mkdir lib
G="$HOME/Library/Application Support/Steam/steamapps/common/Hollow Knight Silksong"
cp "$G/Hollow Knight Silksong.app/Contents/Resources/Data/Managed/"*.dll lib/
cp "$G/BepInEx/core/"*.dll lib/
dotnet build -c Release   # -> bin/Release/netstandard2.1/SilksongPresence.dll
```

## Where the data comes from

| shown | source |
|---|---|
| area | `GameManager.GetCurrentMapZoneEnum()` → `Language.Get(zone, "Map Zones")` |
| boss | Harmony postfix on PlayMaker action `DisplayBossTitle.OnEnter` → `Titles` sheet `KEY_SUPER` + `KEY_MAIN`; cleared when the boss's `HealthManager` dies/disappears (6s grace) or the scene changes |
| mode | `PlayerData.permadeathMode` (`On` = Steel Soul), `PlayerData.bossRushMode` |
| act | `PlayerData.blackThreadWorld` → 3, `act2Started` → 2, else 1 |
| % | `PlayerData.completionPercentage` |
| session | reset when leaving the main menu into a save |
| co-op | `SSMPPlugin._gameManager._clientManager` → `_netClient.IsConnected`, `Players.Count + 1` |

## License

Code: MIT. Not affiliated with Team Cherry.

The images in `art/` are from Hollow Knight: Silksong, © Team Cherry, used here for fan purposes only. They're not covered by the MIT license; all rights belong to Team Cherry.
