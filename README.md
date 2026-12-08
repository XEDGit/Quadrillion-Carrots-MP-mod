# Quadrillion Carrots multiplayer mod (QCMP)

Two or more players share one world: everyone sees each other, the coin wallet is shared, carrots pulled by
anyone disappear for everyone, and field progress counts for the whole group. Players can chat. Play together through
Steam or by IP address.

The current version is in the `VERSION` file; `CHANGELOG.md` lists every version and its changes.

This is an unofficial fan mod, not made or endorsed by the game's developers. It contains no game files: you need
your own copy of Quadrillion Carrots (Steam, Windows). It installs next to the game without changing any game file,
and removing it puts everything back.

## Install

**Download:** [latest release](https://github.com/XEDGit/Quadrillion-Carrots-MP-mod/releases/latest)
(`QCMP-Setup.exe`, or `QCMP-mod.zip` to install by hand).

**Players:** run `QCMP-Setup.exe`. It finds the game through Steam (or asks for the folder), installs the mod, and
shows up in Windows' Installed apps for uninstalling. Running it again updates the mod (settings are kept) or removes
it. Windows may warn about an unknown publisher (the setup isn't signed): More info > Run anyway. Silent use:
`QCMP-Setup.exe /S [/D=<game folder>]`, `QCMP-Setup.exe /uninstall /S`.

Or by hand: unzip `QCMP-mod.zip` into the game folder (Steam: right-click the game > Manage > Browse local files),
so `version.dll` sits next to `Quadrillion_Carrots.exe` with the `QCMP` folder beside it. Everyone needs the same
version. To uninstall, delete `version.dll` and the `QCMP` folder. `QCMP-INSTALL.txt` in the zip says the same.

**Developers:**

Building needs Windows, Python 3.10+, the [.NET 10 SDK](https://dotnet.microsoft.com/download) (on PATH, or
unpacked in `tools/dotnet`) and Visual Studio or the Build Tools with the "Desktop development with C++" workload.
The game is expected in Steam's default folder; set `QC_GAME_DIR` if it's elsewhere.

How it works: `version.dll` (src/proxy, C) is a proxy the game loads from its own folder. It loads `QCMP\qcmp.dll`
(src/qcmp, C# compiled to native code with NativeAOT), which finds the game's classes through the IL2CPP runtime API
and hooks game methods with [MinHook](https://github.com/TsudaKageyu/minhook) (third_party/minhook). The setup
(src/installer) embeds both. `harness/` drives two copies of the game through a local control port to test it.

1. Build (`python harness/qc.py build`) or take `build/version.dll` and `build/QCMP/qcmp.dll`.
2. `python harness/qc.py deploy` copies them into the game folder (it backs up anything it replaces and
   `python harness/qc.py undeploy` puts everything back). By hand: put `version.dll` next to
   `Quadrillion_Carrots.exe` and `qcmp.dll` + `qcmp.ini` into a `QCMP` folder beside it.
3. `python harness/qc.py build` also makes `build/QCMP-Setup.exe` (src/installer);
   `python harness/qc.py package` makes `build/QCMP-mod.zip` for players. Deploying over a settings file from
   before Steam multiplayer (it had `role = off`) upgrades it and keeps the old one as `qcmp.ini.old`.
4. Releasing: change `VERSION` (MAJOR.MINOR.PATCH), add a `CHANGELOG.md` entry, build, test, package, commit and
   tag `v<version>`. Pushing the tag to GitHub builds the setup and the zip there and publishes them as a Release
   with that version's changelog (`.github/workflows/release.yml`). The mod, the setup and Windows' Installed apps all take the version from that file. Bump
   `Net.ProtocolVersion` whenever the network messages change: a host then turns away older mods and tells them
   which version it has.

## Play

### With Steam friends (default)

Start the game through Steam as usual. A **Multiplayer** panel sits in the top-right corner of the main menu
and the pause menu (Esc).

- **Host:** press **Host a game** (from the main menu or while playing), then **Host on Steam (invite friends)**
  and **Invite friends** to open
  Steam's invite window. Your friends join the world you're in, even mid-game. **Stop hosting** ends it.
- **Join:** accept the Steam invite (it works even if the game is closed), use "Join game" on the host in your
  Steam friends list, or press **Join <name>** in the panel for a friend who's hosting. If you're playing your
  own world, the panel takes you back to the main menu first (the game saves as usual).
- Everything goes through Steam's relay network: no port forwarding, and nobody sees anyone's IP address.
- **Chat:** press **Enter**, type, **Enter** sends (**Esc** cancels). Lines show at the bottom left for a few
  seconds, along with who joined or left. While the line is open the game ignores the keyboard and mouse.
- **Versions:** everyone needs the same mod version (in the panel's title). Joining a host with another version
  says which version the host has.
- While you play in a friend's world, saves go to `QCMP\client-save`; your own save is untouched and comes back
  when you return to the main menu. **Leave** disconnects you.

### By IP address (LAN, VPN, port forwarding)

- **Host:** press **Host a game**, then **Host by IP address**. The panel shows the UDP port (1234, `port` in
  `qcmp.ini`) and this PC's addresses on your network or VPN (Radmin, Hamachi, ZeroTier, Tailscale...).
- **Join:** in the main menu press **Join by IP address**, click the box, type the host's address (`host` or
  `host:port`) and press **Enter**. The last address is remembered.
- Over the internet friends type the host's public IP, and the host's router must forward that UDP port to the
  host's PC. Windows may ask to let the game through the firewall the first time.

The same works from settings alone, without the panel:

- **Host:** set `role = host` in `QCMP\qcmp.ini`, start the game, Continue or start a New Game.
- **Friends:** set `role = client` and `host = <host's IP>`, start the game and wait on the main menu: the
  host's world downloads and loads by itself (`join = 1`). It works while the host is already playing.
  The client copy of the world lives in `QCMP\client-save`, so a friend's own save is never touched.
- Over the internet the host forwards UDP port 1234 (or uses a VPN such as Tailscale/ZeroTier).
- `role = off` (or the `QCMP_DISABLE` environment variable) turns the mod off.

## When something goes wrong

- **Lost connection:** after 15 seconds without hearing from each other (`timeout` in `qcmp.ini`), the game
  keeps running for everyone. A friend whose connection dropped keeps playing and reconnects by itself as soon as
  the host answers again; then it goes back to the main menu for a moment and reloads the host's world, so both
  worlds match again (whatever the friend did while cut off is undone).
- **The host quits or crashes:** with Steam, friends are told the host stopped hosting and can keep playing that
  world on their own until they go back to the main menu (then their own save comes back). Over UDP, friends wait
  for the host to come back and then rejoin by themselves.
- **Coins:** the host's wallet is the reference; small differences (rounding with huge amounts, a lost message)
  are corrected within a couple of seconds.
- **Settings mistakes** (unknown role, a UDP port that's taken, a host name that doesn't exist) never stop the
  game: it runs as single player and the Multiplayer panel says what's wrong.
- Logs are in `QCMP\logs` (the last 30 starts).

## What is shared today

| Shared | Not yet |
| --- | --- |
| Other players as animated figures: walk, sprint, crouch, jump, look up/down, pull and dig, holding a copy of their selected tool | |
| Coin wallet | |
| Carrots pulled / dug (by tool or explosion), and the carrots flying out of a dig and lying on the ground | |
| Field sold and pulled progress | |
| Gates (whoever has the key opens it for everyone) | |
| Chests, field key pillars, loose keys | |
| Tools and upgrades (bought once from the shared wallet, everyone gets them) | |
| Joining a running game | |
| Coin piles, bought sell points, opened safes | |
| Ancient stones / teleports and rabbit holes | |
| Chain stones: energy balls fly into the great gate, which opens for everyone | |
| Doors (synced, but untested: no doors found in the current world) | |
| Personal inventories (see below) | |
| Carrot boxes: spawning, carrying (the carrier moves it for everyone), selling (only by whoever holds it) | |
| Robots: bought once for everyone; the host runs them and everyone sees them work | |
| Mandragoras near the host: the host runs them; anyone can hit, kill and catch one, the catcher keeps it | Mandragoras far from the host (only the host's surroundings have creatures) |

## Your own inventory

The coin wallet is shared, but carrots, keys, mandragoras and ultimate points belong to each player. The host
keeps every friend's inventory in its own save folder (`Game\qcmp-players-<run>.json`, next to `World.bin`), so
when you rejoin that world you get your own stuff back, not a copy of the host's. A player new to the world starts
with an empty inventory. Your copy is also kept on your PC (`qcmp-inventory` in the `QCMP` folder, or in
`QCMP\client-save` when you join by IP), so if the host
quits or crashes before saving your latest pickups, you get them back the next time you join (the newer copy wins).
You are recognised by `qcmp-player-id.txt` next to it; keep that file if you move to another PC.

## Testing

`python harness/qc.py test steam` checks the Multiplayer panel and Steam lobby hosting with one copy (joining
needs a second Steam account, so that part is tested with a friend). `python harness/qc.py test all` launches two copies of the game side by side and checks presence, the
shared wallet, carrot digging, real mouse pulling, join-in-progress, gates/chests/upgrades, the other world objects (`test interactables`),
per-player inventories (rejoin, host quitting) and buying tools/upgrades and taking field keys,
flying carrots (`test flight`), carrot boxes (`test boxes`, `test boxjoin`), robots (`test robots`) and mandragoras (`test creatures`). Logs and screenshots go to `runs/`.
`test reconnect` crashes and restarts the host, freezes the client and stops hosting; `test safety` checks bad
settings and the mod switched off; `test install` deploys and undeploys into a scratch folder and checks the zip; `test setup` installs, updates and
uninstalls with QCMP-Setup.exe in a scratch folder.
`test chat` sends chat both ways, types into the real game window (typing doesn't move the player, Esc doesn't
open the pause menu), checks the join/leave lines and the version handshake, and that an older mod is turned away.
`test avatar` checks the other player's figure (walk, crouch, jump, pulling, held tools) and saves screenshots of each pose.

## License

MIT (see `LICENSE`). MinHook in `third_party/minhook` is under its own BSD 2-Clause license.
