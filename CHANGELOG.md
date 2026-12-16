# Changelog

## 1.1.4 (2026-12-16)

For the game's December 2026 update (the free expansion). Everyone needs the updated game and this version. Coming from
1.0.13, this release also has everything under 1.1.0 to 1.1.3 in the changelog: it works with the updated game, players'
names float above their heads, the freezes while friends harvest are fixed, and your own save is better protected.
The full in-game test suite hasn't been run on 1.1.4 yet. What the expansion adds (the island's boss, falling rafts,
balloon bridges, challenges) isn't shared between players yet.

- Fixed: carrots that only some players could see.
  - Hitting a loose carrot with the fork, or with a full inventory, only pushes it, but the others were told it had
    been picked up. Now they see it land where it landed for you.
  - A carrot a robot left lying on the ground disappeared for the other players.
  - A carrot that came out of the ground in an explosion for one player could stay planted for another.
  - Carrots friends had picked up were still in the host's save, so a player who joined later saw them.
- New: every 10 seconds the games compare their carrots, and a player's game puts right what stays different from the
  host's. What it fixes is in the log ("carrot check").
- Fixed: one mandragora could be caught once by every player, because the others often weren't told it was gone. Now
  it's gone for everyone, and if two players catch it at the same moment only one keeps it.
- Plays together with 1.1.0 to 1.1.3, but only fixes things between players who all have this version.

## 1.1.3 (2026-12-16)

- Every player has a colour (orange for the host, then blue, green, red, purple, yellow, cyan, pink). Their name
  shows in that colour in the chat, and floats above their head in the world, turned towards you and a little bigger
  the further away they are. Shirts and caps use the same colours.
- Fixed: after sending a chat message the chat jumped down and the "Say: ..." line stayed behind on top of the
  messages. The typing line now goes away when the chat closes, and the messages stay where they were.
- The setup can update the mod also when a leftover game process still holds the old files (it stopped with "Windows
  didn't let the setup write to the game folder", even as administrator).
- Plays together with 1.1.0 and 1.1.1, but only players with 1.1.2 or newer see the names.

## 1.1.1 (2026-12-16)

- Fixed: short freezes twice a second while others harvest carrots. Carrots a friend picked up that hadn't landed on
  your side yet were looked for one at a time, each time going over every carrot in the world; now all of them are
  looked for in one go. Plays together with 1.1.0.

## 1.1.0 (2026-12-15)

For the "Free Expansion" version of the game (December 2026). Everyone needs 1.1.0 and the updated game: it doesn't
work with the older game, and older mods can't join.

- Works with the game's December 2026 update, which renamed most of its internal functions and changed how it keeps
  coins, carrots and keys (1.0.13 stopped while starting, so there was no multiplayer).
- Your own save stays separate from a friend's world with the game's new way of saving too, and the mod now also blocks
  any write to it while you're in a friend's world.
- The pause menu keeps the world running for the others also where the game uses its new way of pausing.
- Explosions shown for others make a sound only when they did for whoever caused them.
- Not shared yet: what the expansion adds (the new island's boss, falling rafts, balloon bridges and challenges).

## 1.0.13 (2026-12-08)

- Fixed: friends of a host digging lots of carrots got long freezes (seconds at a time). For every carrot dug by
  someone else the game searched the whole scene for the carrot fields, up to three times, and since 1.0.12 those
  carrots arrive many at once. The fields and the tool used to knock carrots out are now looked up once and kept.
  Works with 1.0.12 players, but everyone should update: the friends are the ones who need it most.

## 1.0.12 (2026-12-08)

- The robot beacon is shared: there is one beacon for everyone and the last one placed wins. Whoever places it, the
  previous one goes away for everyone and the robots head to the new one (before, a friend's beacon stayed next to
  yours and robots ignored it).
- Fixed: with friends digging lots of carrots at once (big tools, robots) the game got slower and slower and friends
  saw the world later and later. Every dug carrot went out as its own network packet and only a few could travel at
  once, so tens of thousands piled up. Events now travel packed together (about 30 carrots per packet), the queue no
  longer gets scanned whole on every reply, and the sending rate no longer gets stuck at its lowest. Everyone needs
  1.0.12: older versions can't join a 1.0.12 host.

## 1.0.11 (2026-12-08)

- Play by IP address, no Steam needed:
  - "Host a game" now asks how: "Host on Steam (invite friends)" or "Host by IP address".
  - Hosting by IP shows the port and this PC's addresses on your network or VPN (Hamachi, Radmin, ZeroTier,
    Tailscale...) for friends to type. Over the internet they type your public IP, and your router must forward the
    UDP port (1234 unless `port` is set in qcmp.ini) to your PC.
  - Friends click "Join by IP address" in the main menu, click the box, type the address (`host` or `host:port`)
    and press Enter (Esc cancels). The last address is remembered for next time.
  - If nobody answers after 10 seconds the panel says so and what to check. When the host stops, friends are told
    and go back to the menu.
- Fixed: a friend reloading the host's world after a reconnect could stay stuck at the main menu, because the menu
  ignored "Continue" when it had only just come back. It presses Continue again after 8 seconds.
- Tests: a new test hosts and joins by IP with real clicks and real typing.

## 1.0.10 (2026-12-08)

Everyone must update: friends on 1.0.9 can't join a 1.0.10 host (protocol 5).

- Fixed: the game could crash for a friend after the host loaded another world (a creature the friend's game
  followed was freed with the old world).
- Fixed: carrots a friend knocked out without picking them up never landed for anyone else (the game needs a tool
  to knock a carrot out, and none was given), so robots couldn't collect them.
- Fixed: carrots the host's collector robots picked up stayed on the ground for friends, who could collect them again.
- Fixed: after a grenade that picks up only some carrots, the others' games either kept the picked ones lying around
  or removed every carrot. Now the picked ones go and the rest lie there for everyone.
- Fixed: after a long freeze a friend could stay stuck "rejoining" in the old world when the game ignored the
  request to go back to the menu; it asks again.
- Fixed: carrot pickups still waiting to be applied could carry over into the next world loaded and remove carrots
  there.
- Fixed: a friend who already held a propeller when you first saw them showed empty hands.
- Fixed: boxes could swap places for a friend joining (they were matched by list order, now by where they are).
- A put-down propeller shows where it actually lands.
- The chat box sits higher, clear of the rest of the UI.
- Tests: the whole suite runs in one go with one host and one client game (`python harness/qc.py suite`), with new
  tests for propellers, collector robots, a big world over a slow, lossy link, slow fields settling, and hatches.

## 1.0.9 (2026-12-07)

- Propellers ("elica") are shared, and the host decides who has each one:
  - Picking one up asks the host. Whoever asks first gets it; everyone else's copy disappears, so the same propeller
    can no longer be picked up by two players.
  - Putting it down shows it again, in the same place, for everyone.
  - Fitting it to a robot asks the host too, and the host fits it only if that robot has none yet. Otherwise the
    carrier keeps the propeller (a chat line says why). Before, a friend could fit a second propeller to a robot that
    already had one, and that propeller was lost.
  - Other players see the propeller in the carrier's hands.
- Fixed: a field could show all its carrots sold but no checkmark. The checkmark needs the field's propeller to be
  collected, and a propeller a friend picked up only counted on the friend's side. It now counts for everyone.
- Fixed: fields that had every carrot dug up but stayed short, often underground. Carrots a grenade blast threw into
  walls or under the floor (before 1.0.6) never came back to be sold. The host already counted a few missing carrots
  as sold after 2 minutes without progress. It now also settles a bigger gap after 5 minutes without progress, so
  existing saves repair themselves while the host plays. The host's log lists unfinished fields every 5 minutes.
## 1.0.8 (2026-12-07)

- Fixed: friends still couldn't lift robots (1.0.2 only handled what happens after the pickup). The game refuses to
  pick up a robot that can't navigate, is asleep or angry, or is busy with a box, and on a friend's side every robot
  the host runs has its navigation switched off and its AI frozen mid-task. Robot.TryCarry now sees such a robot as
  an idle, awake robot on the navmesh for the attempt, and puts everything back if the game still says no. A robot
  someone else is carrying can't be grabbed. `test robotcarry`.

## 1.0.7 (2026-12-07)

- Fixed: joining a big world still hung with 1.0.5: 64 packets in flight, all resent every 250 ms, was still more
  than a Steam relay carried, so Steam's send queue filled up again. Sending now adapts to the link like TCP: the
  window grows while acks come back and shrinks when they don't, the resend timer follows the measured round trip,
  and only the oldest missing packet is resent (the rest are waiting on the other side). Steam's send buffer is
  raised to 8 MB and its send rate cap to 4 MB/s. In a simulation of a slow, lossy relay a 1.5 MB world arrives
  with no refused sends. The host logs the transfer's progress every 3 seconds, and a refused send logs Steam's
  reason.

## 1.0.6 (2026-12-07)

- Fixed: carrots a friend's grenade picked up straight away still landed in everyone else's game, where anyone
  (and any robot) could collect them a second time. The other games replay a blast without the friend's launcher, so
  every carrot it knocked out lay there. Lorenzo's save had 33,000 loose carrots, most likely from this, which is why it grew to 2.7 MB.
  Every pickup of a flying or lying carrot (grenades, tools collecting loose carrots, robots) now removes it for
  everyone. `test blastpickup`. The extra carrots already in a save stay where they are.

## 1.0.5 (2026-12-07)

- Fixed: friends couldn't join a big world (they hung on "Downloading the world" or "Can't reach"). The host sent
  the whole world at once, thousands of packets, and resent them all every 250 ms; past a couple of MB that
  overflowed Steam's send queue, so nothing got through at all, not even the messages that keep players connected.
  Reliable messages are now paced (at most 64 in flight) and the world is sent compressed. Protocol 4: everyone
  needs 1.0.5. A failing send is logged once a second instead of every time (one log had 2.3 million lines).

## 1.0.4 (2026-12-07)

- Fixed: you couldn't see or hear a friend's grenade explosions (grenade launcher, cluster grenades, air strikes).
  Every explosion now plays for everyone. The carrots a grenade knocks out were already shared. `test explosion`.

## 1.0.3 (2026-12-07)

- Fixed: elevators weren't shared. Each player's elevator only went where they had called it, so friends saw it in
  different places and rode different elevators. The host now decides where every elevator goes: a lever, button or
  ride on the platform anywhere is sent to the host, and everyone's elevator heads to the floor the host says. Each
  game still moves its own copy, so riding stays smooth, and a copy that ends up far from the host's is moved to it.
  Two calls at once end the same for everyone (the host's order wins). Opening an elevator hatch opens it for
  everyone. `test elevator`.

## 1.0.2 (2026-12-07)

- Fixed: a field could stay a few carrots short of complete when carrots got lost on the way (for example in a
  friend's robot that only existed on their side). The host now finishes a field whose carrots are all pulled,
  that is at most a handful short and hasn't moved for two minutes. `test fieldsettle`.
- Fixed: carrots a friend knocked out without picking them up (a tool that can't pick up, a full inventory) only lay
  on the ground on their side, so the host's robots never collected them, and they vanished if that friend's
  world was reloaded (one way the field above lost its carrots). They now land for everyone. `test drops`.
- Fixed: only the host could pick up a robot. Anyone can now carry one: while a friend carries it, the host and
  everyone else follow that friend, and the host runs it again from where it was put down. `test robotcarry`.
- Fixed: when the host opened the pause menu, the robots (and everything else the host runs) stopped for everyone.
  With other players in the game the pause menu no longer stops time. `test pause`.

## 1.0.1 (2026-12-07)

- Fixed: robots bought by pressing E weren't shared. The other players didn't see them working and could buy the
  same robot again. The game buys a robot inside Robot.Interact without calling Robot.Purchase, which is all the
  mod listened to; it now watches every robot's purchased flag. `test robots` buys with E now, as players do, and
  checks that a robot can't be bought twice.
- The setup also comes zipped (QCMP-Setup-<version>.zip) for browsers that block .exe downloads.

## 1.0.0 (2026-12-07)

First release.

- Shared world over Steam (lobbies, invites, relay network) or plain UDP: other players as animated figures, the
  shared coin wallet, carrots, fields, gates, chests, keys, tools and upgrades, coin piles, sell points, safes,
  teleport stones, chain stones, carrot boxes, robots and mandragoras.
- Join a game in progress; personal inventories kept per player by the host.
- Reconnecting after a dropped connection, host quitting or crashing, wallet corrections.
- Text chat: Enter to type, lines at the bottom left, join and leave notices.
- Versions: the version shows in the Multiplayer panel, the setup and Windows' Installed apps. Players with a
  different mod version are told which version the host has.
- QCMP-Setup.exe: installs, updates and uninstalls; keeps settings and player data.
