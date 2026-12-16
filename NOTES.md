# Quadrillion Carrots multiplayer mod: investigation notes

## What the game is built with
- Unity **6000.6.7f1**, **IL2CPP** backend (`GameAssembly.dll` + `global-metadata.dat` **v108**), D3D12, URP.
- Gameplay code in `Assembly-CSharp.dll` (plus `TryMyGames.*` studio libs). Notable libs: ECM2 (character controller), DOTween, UniTask, Addressables, Newtonsoft.Json, Unity Input System, Steamworks.NET 2025.163 (`steam_api64.dll`).
- Identifiers in metadata point at the core loop: a player `_character` with `_characterMovement`, `_fields` / `_currentField`, `_carrots`, `_carrotsPerPull`, `_collectedCarrots`, upgrades, explosive carrots, mandragoras, saves (`_cachedSaveId`, `_lastSaveTime`). There's even a `_multiplayerSupport` field somewhere (to check).

## Mod loader status (Dec 2026)
- Stock BepInEx 6 (be.793) fails on metadata v108: bundled Cpp2IL is too old, and the newer Cpp2IL needs Il2CppInterop ported to AsmResolver 6 ([BepInEx#1428](https://github.com/BepInEx/BepInEx/issues/1428), [Il2CppInterop#295](https://github.com/BepInEx/Il2CppInterop/issues/295)).
- MelonLoader: no confirmed Unity 6000.6 support.
- Cpp2IL `development` (e57e5d5) does support v108; built locally in `tools/cpp2il-bin` (with a local .NET 10 SDK in `tools/dotnet`).

## Proposed approach
1. **Loader**: our own small native loader, no BepInEx. A proxy DLL (e.g. `winhttp.dll`) dropped next to the exe, removable at any time, no original files modified. It waits for `GameAssembly.dll`, then uses the exported IL2CPP C API (`il2cpp_class_from_name`, `il2cpp_class_get_method_from_name`, `il2cpp_runtime_invoke`, field get/set) to read and write game objects, and MinHook to hook methods (method pointers come from `MethodInfo`).
2. **Sync model**: client-authoritative for each player's own character (position/rotation/animation at ~20 Hz, interpolated remote avatar), host-authoritative for world state (field progress, carrot pulls, unlocks); clients send intent events, host applies and broadcasts.
3. **Transport**: an abstraction with UDP loopback/LAN first (needed for testing two instances on one PC under one Steam account), then Steam Networking Messages for real play over the internet.
4. **Test harness**: launch two windowed instances (`-screen-fullscreen 0 -screen-width 960 -screen-height 540 -logFile <path>`, `steam_appid.txt` if needed), the mod exposes a local JSON control port per instance (dump state, move character, trigger actions), and a Python script asserts host and client agree.

## Class and method map
Cpp2IL run against `GameAssembly.dll` gives the class/method map used to choose what to hook. Its output (`dump/`)
is game-derived and stays out of the repository.

## Steam networking branch (steam-net), paused 2026-12-06
- Next: first `test steam --deploy` run timed out waiting for the control port (game didn't reach the mod's init or crashed): read runs/steam/*.log, fix, then rerun `test steam` and the UDP regression `test all`.
- Then merge to master and write README play steps; a real join needs a second Steam account (a friend).

## Movers (robots, mandragoras, boxes, flying carrots), merged 2026-12-07
- Unreliable `MsgType.Stream=20` (host relays) carries poses: sub-types 1 boxes, 2 robots, 3 creatures. Movers events use ids 60-79.
- Boxes get net ids `(creator << 24) | counter`; the carrier owns and streams the pose, others hold it kinematic. A sale sets `Coins.Value` directly, so `WorldService.CompleteSale` sends the coin delta.
- Robots are keyed by Fnv32(SaveId); clients skip `Robot.Update/LateUpdate`, disable the NavMeshAgent and replay two animator layers.
- Mandragoras: `WorldService._mandragoras` stays empty in this build; the live ones are the `Actor` of `_mandragoraSpawns` entries (key = save id, `runtime/<guid>`, random per machine). A connected client skips `WorldService.SpawnMandragoras` and creates the host's creatures with `SpawnMandragora(pos, GetClosestSpawnArea(pos), id)` from the stream. The host only activates creatures within 90 m of the host player.
- Drones: the game ships no `DroneSwarm` (not in the scene, not in loaded assets; only a `Robot_Drone` CollectorDrone prefab), so there is nothing to sync.


## Production audit (2026-12-07)
- Reconnects: Welcome carries a random host session id (protocol 2). A client that lost the host (timeout, host `Reset` for
  unknown senders, or the host's Bye) keeps playing, says Hello every second, and when welcomed again goes back to the main
  menu (`StateService.LoadMenu`) and reloads the host's world, because events from the gap are lost both ways.
  A connected client at the main menu always re-requests the world (its copy on disk is stale).
- Steam: lobby data `host_id`; clients leave when the host says goodbye or leaves the lobby, and refuse a lobby whose
  owner isn't its host. `Application.Quit` is hooked to say goodbye.
- Wallet: the host sends each client its total every 2 s with the last reliable seq it had sent; a client with nothing in
  flight takes it (fixes float drift at huge amounts).
- `Sync.Inventory()` reads `WorldService.Inventory`: FindAnyObjectByType sometimes returned nothing right after a load.
- Clients redirect only `World*` save files (own settings/achievements/NG+ stay); `save_dir` redirects everything
  (`save_all = 0` for the world-only mode in tests), also with role = off.
- Deploy upgrades pre-Steam qcmp.ini files (role = off, name = Player) and keeps qcmp.ini.old; `qc.py package` makes the zip.

## Scrambled names (game update of 2026-12-15, Steam build 27417433, Unity 6000.6.11f1)
- `global-metadata.dat` is encrypted (Cpp2IL can't read it) and most method names and some class names are scrambled
  (`WorldService` = `bk`, `SaveDugUpCarrot` = `oe`). Fields, Unity messages, compiler-generated classes and the order
  of the declarations are unchanged.
- The mod asks for real names; `src/qcmp/names.txt` (embedded, read by Names.cs) translates them for this build.
- Making it again after an update (tools in `harness/names`, no game window needed): `classlist` loads GameAssembly.dll
  alone and lists every class of Assembly-CSharp; `olddump` lists the last unscrambled version from
  `dump/il/Assembly-CSharp.dll` in the same format; `align.py` lines the two up by order and signature; `used.py`
  reports what changed for the members the mod uses; `gen.py` writes names.txt. `initcheck` then runs all the mod's
  Init code against the real runtime with fake hooks.
- Order can't always tell: `Field.AddPulled` is `wl`, not `wm` (`RemovePulled`, which gained a parameter). Check such
  cases with `disasm` and list them in FIX in gen.py.
- Coins, carrots and keys are ObscuredFloat/ObscuredInt (Anti-Cheat Toolkit): only read and set them through the
  stat's Value/SetExact. The game's code uses none of the toolkit's detectors.
- Saves: since this update `FileRecovery` (TryMyGames.Platform) writes the save and a history
  (`Quadrillion Carrots.recovery`, next to the save folder) to paths it fixed at startup, without GetSystemPath. That
  got around the redirect, and a test wrote over a real save on 2026-12-15 (put back from that same history). Now there
  are three layers: the redirect (Saves.cs), a guard in version.dll that makes writes to the real folders fail, and
  `harness/realsaves.py`, which copies the real saves before a test, watches them, and stops and restores on any change.
  After a game update run `harness/names/savecheck` BEFORE the first launch: it runs the game's own storage code with
  the real hooks in a scratch folder.

## Carrot desync (2026-12-16)
- `SaveDugUpCarrot` on a carrot that is already dug up only runs `ForgetDugUpCarrot`: it takes it off `_savedDugUpCarrots`,
  the list the next save is made from. Always call it before `Chunk.RemoveAt` on a lying carrot (`TakeLying`).
- `RemoveCarrotAt` / `HarvestCarrot` don't mean "picked up": with a full inventory or a tool that can't pick up, the
  carrot is only launched. The mod follows such carrots (`FollowCarrot`) and tells the others once it's clear.
- `CarrotBitSet._chunks` is now `Dictionary<int, Chunk>` with `Chunk { ulong[] Words; bool Shared }` (was `ulong[]`).
  `ReadBitSet` compares what it reads with the set's count and turns the check off when they differ.
- Not handled: a carrot that rolls into a sell point in one game only is put back there by the check (and can be sold
  again), as each game simulates the rolling itself.
