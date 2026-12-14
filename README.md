# SodCoop

Co-op mod for Shadows of Doubt, 2 to 4 players. Everyone plays in the same city with the same citizens, cases and side jobs.

This is a fork of [SODCoop by GhostW1ng](https://github.com/GhostW1ng-Work/SODCoop), based on version 0.17.0. It is a massive fix up and clean up of the original. GhostW1ng made the mod, and a lot of the code here is still theirs. If something breaks in this version, report it [here](https://github.com/Kebolder/SODCoop/issues) and not to them.

Download it from [Releases](https://github.com/Kebolder/SODCoop/releases/latest). Everyone needs the same mod version and the same game version. It does not work with players who use the original mod.

## Features

<details>
<summary>Show all features</summary>

<br>

New in this fork:
- Autosave, for the host and for playing alone. It saves everyone's money, items and boards. The options are in the game's Gameplay settings.
- Shared case boards. Pins, crossed out evidence and sticky notes are the same for everyone.
- Everyone finds the same blood, wounds, footprints, fingerprints, call logs, shop sales and mail.
- Shared map. Rooms and vents one player finds show up for all.
- A settings window for voice, names, map markers and keys.
- Names over players' heads. You can also turn on seeing players through walls.
- Crimes are per player. Only the one who did it gets fined and chased.
- The host can split case money between players.
- Works with r2modman.

World:
- Citizens, doors, locks, windows, lights, elevators, furniture and items are shared.
- Alarms, cameras and guards react to every player.
- Time and weather are the same for everyone.

Cases and side jobs:
- Murder cases, crime scenes, evidence, side jobs and phone calls are shared.
- Right-click something on your case board to share it with the others.
- Rewards go to everyone, only to the player who hands the case in, or get split. The host decides.

Players:
- Make your own character with a name and look.
- Everyone has their own inventory, money and keys.
- You can revive players who are down.
- Voice chat that gets quieter with distance, and text chat.
- Players show up on the map.
- Invite other players to live in your apartment.

Hosting:
- Play over Steam without port forwarding, or over LAN or IP.
- Password and server rules.
- The game's modifiers work for everyone, such as Permadeath, Ironman and Rat Detective.
- Players download the host's save when they join.

</details>

## Install

You need `Kebolder-SodCoop-x.y.z.zip` from [Releases](https://github.com/Kebolder/SODCoop/releases/latest). If you used the original SODCoop, remove it first. Also remove other autosave mods.

### r2modman

1. Install [r2modman](https://thunderstore.io/package/ebkr/r2modman/), pick Shadows of Doubt and open a profile.
2. Search for `BepInExPack_IL2CPP` under Online and install it.
3. Open Settings, click "Import local mod" and pick the zip. Don't unpack it.
4. Click "Start modded".

### Manual

1. Go to the [BepInExPack IL2CPP page](https://thunderstore.io/c/shadows-of-doubt/p/BepInEx/BepInExPack_IL2CPP/) and click "Manual Download". The mod is made for version 6.0.788.
2. Open the game folder. In Steam, right-click the game, then Manage, then Browse local files.
3. Open the BepInEx zip and copy everything inside its `BepInExPack` folder into the game folder.
4. Make a new folder `BepInEx\plugins\SodCoop` in the game folder.
5. Unpack the mod zip into it, so that you have `BepInEx\plugins\SodCoop\SODCoop.dll`.
6. Start the game.

The first start takes 1 to 3 minutes. If it worked, the main menu has a Multiplayer and a Character button.

To update, click Install when the main menu tells you about a new version, then restart the game. r2modman keeps showing the old version number after that, which is fine. You can also import the new zip in r2modman or replace the files in `BepInEx\plugins\SodCoop` yourself.

To uninstall, remove the mod in r2modman or delete `BepInEx\plugins\SodCoop`. To get rid of BepInEx too, delete `BepInEx`, `dotnet`, `winhttp.dll`, `doorstop_config.ini` and `.doorstop_version`.

## How to play

To host, open Multiplayer, click Host, and load a save or start a new game. Server rules and modifiers are on the same page.

To join, open Multiplayer, pick a server and click Connect. Steam friends who are hosting show up in the list. Use Direct to join by IP. You download the host's save when you join, and your own saves are not touched.

| Key | |
|---|---|
| V | Hold to talk |
| / | Text chat |
| H | Hold to revive a player |
| F7 | Invite a player to live in your apartment |
| F10 | Save info for a bug report |

All keys except F10 can be changed in the Multiplayer settings.

## Bugs

If players see different things, everyone should press F10 right away. Then open Multiplayer, Settings, and click "Collect logs". That puts a zip on your desktop. Open an [issue](https://github.com/Kebolder/SODCoop/issues), write what happened and add the zip from every player.

## Credits

- [GhostW1ng](https://github.com/GhostW1ng-Work/SODCoop) for the original SODCoop
- [Co-op Anything](https://github.com/cranebeaker/coop-anything) (MIT)
- [BepInEx](https://github.com/BepInEx/BepInEx) (LGPL-2.1)
- [LiteNetLib](https://github.com/RevenantX/LiteNetLib) (MIT)
- Shadows of Doubt by ColePowered Games

MIT license, same as the original. See [LICENSE.txt](LICENSE.txt).

## Original README

<details>
<summary>SODCoop 0.17.0 by GhostW1ng</summary>

<br>

The links and contacts here belong to the original mod. The full README is in [their repository](https://github.com/GhostW1ng-Work/SODCoop#readme).

Play Shadows of Doubt together with friends: one city, one clock, the same citizens, cases and side jobs, for 2–4 players.

**SodCoop is completely free.** If you enjoy it and want to support development: [Boosty](https://boosty.to/flyingfrogs) · [Patreon](https://patreon.com/FlyingFrogs)

### Features

**Shared world**
- Citizens are synced.
- Doors, locks, windows, lights, breakers, elevators, furniture and items are synced.
- Security systems: alarms, cameras, shutters and guards react to every player.
- Time and weather are shared.

**Cases and side jobs together**
- Job boards, accepted jobs, objectives, phone calls and hand-in forms are shared.
- Murder cases are shared: victims, crime scenes and evidence.
- Right-click an item on your case board and choose **Share with players** to send it to the others.
- Rewards (money, social credit, reward items) go to every player, or only to whoever handed the case in, depending on the server rules.

**Players**
- Your own look, first name and surname in the **Character** editor.
- Each player has their own inventory, money and keys on every server.
- A downed player can be revived by a teammate (hold **H**).
- Player markers on the map.
- Proximity voice chat: hold **V** to talk, players nearby hear you, and voices fade with distance.
- Invite other players to live in your apartment: stand inside it and press **F7**. Only the owner can invite and evict roommates.

**Game modifiers**
- The host's game modifiers apply to every player. The host picks them in **Modifiers...** when creating the server.
- Film Noir and Short-Sighted.
- Gambling Debt: every player has their own debt, and debt collectors come for every player who misses a payment.
- House Arrest.
- Fame & Fortune: fans and haters approach every player.
- Snail Nemesis: every player has their own snail, and the others can see it.
- Rat Detective: every player is rat-sized; the others see you as a tiny detective.
- Permadeath and Ironman: a client who dies becomes a ghost and can only watch; if the host dies, the game is over for everyone. Without Ironman the last save is loaded instead.

**Hosting**
- Configurable server rules.
- **New game** opens the sandbox city selection right away.
- LAN discovery, optional password, direct connect by IP.
- Connect through Steam: Steam friends who host appear in the Multiplayer list, no port forwarding needed. When creating a server, choose **Steam** or **LAN / IP**.
- Joining players download the host's save automatically.

### Use it for your own mods
The code is MIT-licensed: fork it, copy parts of it, or use this repository as the base for your own Shadows of Doubt mods.

</details>
