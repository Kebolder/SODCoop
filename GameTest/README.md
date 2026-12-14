# GameTest

Two ways to test: a simulation without the game (seconds, start here), and the real game with the mod inside.

```
python GameTest/gt.py sim                  # no game: three players, all simulation tests, about 40 seconds
python GameTest/gt.py sim -k door          # one thing, about 15 seconds
python GameTest/gt.py test crime           # only one area: use this while working on a fix
python GameTest/gt.py test items doors     # or several
python GameTest/gt.py test coop            # everything, about 12 minutes: before a release
python GameTest/gt.py test solo            # all tests that need one game only, about 1 minute
python GameTest/gt.py test coop -k alarm   # only tests with "alarm" in the name
```

| Area | Run it after changing |
|---|---|
| `chat` | chat, hotkeys (one game starts, two for the last test) |
| `menu` | size and place of the buttons in the main menu (one game) |
| `items` | items, inventory, furniture, breaking |
| `doors` | doors, locks, lights |
| `world` | the world scan, time, weather, state dump |
| `crime` | fines, wanted, alarms, police, who chases whom |
| `evidence` | what citizens leave behind: deaths, calls, sales, mail, footprints, prints, blood, what witnesses remember; the shared map |
| `jobs` | side jobs, murder cases, conversations |
| `players` | avatars, citizens, knockout, hospital |
| `motion` | how smoothly others move, whether citizens' legs go with them (part of `players`) |
| `join` | joining, leaving, save transfer, player progress |

## Without the game: `sim`

The mod itself runs, unchanged, in a small program of ours (`Sim/`), once per player. The players really connect, send the save, talk and move.
The game's classes are stand-ins made from its libraries: properties keep their values, lists work, methods do nothing unless `Fake.cs` says what they do.
The city has 8 doors and 5 citizens. Neither the game nor Steam is started, and no save of yours is touched, so it can run while you play.

Good for: connecting, messages and their order, who gets what, relaying between clients, rules, late joining, movement, anything with three players.
Not for: what the game does by itself (citizens, physics, menus, saves) and the item scan of `Net.World.cs`, which reads the game's memory.
A test is a function with `@sim` in `tests.py`; it may carry `@coop(...)` as well and then runs in both. If it needs a method of the game to do
something, add a line to `TheGame` in `Fake.cs`. `cmd host skip 60` lets a minute pass at once.

## Without restarting: `swap`, `try`, `--running`

Start once with `gt.py up coop` (or `up sim`), then as often as needed, about 5 seconds each:

```
python GameTest/gt.py swap                          # builds the mod, puts the changed methods into the running games
python GameTest/gt.py test doors --running          # the same, then runs tests (simulated players: sim --running)
python GameTest/gt.py try host "players.Count"      # runs C# inside the mod, with everything Net can reach; several statements end with return
```

The session goes on with all its data. You are told when a change needs `down` and `up`: new fields in objects, generic methods. New settings,
new starting values of existing fields and changed `[HarmonyPatch]` targets only count after a restart as well.

## In the real game

Starting two games takes a minute and a half, so leave them running while you work and end with `gt.py down`.
Before every two-game test both players are healed, cleared of crimes and put back at the start, so the tests do not depend on each other.

Needs Python 3.10+, Steam running, the game installed with BepInEx (already started once), and at least one save: the newest is loaded.
The game folder is the one in `gt.py`; set `SOD_GAME_DIR` for another.
The games run on a Windows desktop of their own which is never shown: no window, no sound, and your keyboard, mouse and focus are not touched.
They draw as usual (at 30 fps and low priority), so `cmd host shot <file>` and the pictures of failed tests work. `SODTEST_SHOW=1` shows the windows.
You can use the PC meanwhile, but do not play Shadows of Doubt: the saves are put back afterwards.

`SODTEST_LAG="150 50 5"` puts a bad line between the two games: round trip in ms, jitter in ms, loss in %. Use it with any test after changing how things are sent.

## Poking at a running game

```
python GameTest/gt.py up coop                  # start, join, leave running
python GameTest/gt.py cmd host state
python GameTest/gt.py cmd client get SessionData.Instance.gameTime
python GameTest/gt.py cmd client get Net.chatOpen
python GameTest/gt.py keys host W Return
python GameTest/gt.py diff                     # what differs between the two cities: items, doors, rooms, places
python GameTest/gt.py savediff                 # saves both games and compares everything in the saves (MAY_DIFFER in gt.py: what may differ)
python GameTest/gt.py cmd client state-dump    # same as F10
python GameTest/gt.py test coop --running      # tests on the games already running
python GameTest/gt.py down                     # always finish with this
```

`get` and `set` reach any static or instance member of the mod or the game: `Type.member.member[3].Method()`.
The other commands are the `switch` in `Agent.cs` and `World.cs`: `tp x y z`, `doors n`, `dooropen key ajar`, `items n`, `pickup id`, `drop id`, `npcs`, `chat text`, `shot file`, ...

## What it does to the PC

- The installed game is only read. Each test game has its own BepInEx folder in `.gametest/host` and `.gametest/client` (logs and pictures are there too).
- Saves, cities and game settings are backed up to `.gametest/backup/<time>` first and put back at the end.
  The backup is deleted once all files are proven equal. If something else wrote a save meanwhile, it is kept in `<time>/kept` and you are told.
  If a run was cut off, `gt.py down` does it. Do that **before** playing: it puts back the saves from before the test.
- The test games are muted; set `SODTEST_SOUND=1` to hear them. Your normal game keeps its sound.
- Steam shows you as playing. The game's exe itself reports to Steam before the mod is loaded, so this cannot be switched off from here; `sim` avoids it.
  To hide it from friends: Steam library, right click the game, Manage, Mark as Private. Steam lobby, voice and update check are off in the test games, and the server has a password.
- The agent listens on 127.0.0.1 only. It is compiled in only with `-p:GameTest=true`, which no release build uses.

## Files

- `gt.py` - build, profiles, backup, start/stop, log check, command line
- `tests.py` - the tests; add a function with `@solo("area")` or `@coop("area")`
- `check.ps1` - runs after every test build: patches that are not in the list, point to nothing or name a wrong parameter, message numbers used twice. Alone: `gt.py check` (seconds, no game)
- `Sim/` - the program that runs the mod without the game and makes the stand-ins; `Fake.cs` - what the stand-ins do
- `Swap.cs` - puts changed methods into a running game
- `Agent.cs`, `World.cs` - the part inside the game; `World.cs` has the commands for items, crimes, alarms and comparing cities
- `known_issues.txt` - log problems that are not reported again

## Not covered

Steam invites and the Steam relay (needs two accounts), three or more players in the real game, voice, long sessions.
