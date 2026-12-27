# LANCommander.Plugins.Epic

A LANCommander server plugin that imports games from the Epic Games Store, as `LANCommander.Plugins.Amazon` does for Amazon Games.

- `src/LANCommander.Plugins.Epic` – the plugin: Library, Imports, Accounts and Settings pages under *Plugins → Epic Games*, and a background import queue.
- `src/LANCommander.Epic` – sign-in, library and catalog, manifests (binary v12–24, JSON, encrypted) and chunked downloads. No server dependency.
- `src/LANCommander.Epic.Packaging` – what a build's package holds, its scripts and report, and the `.lcx` writer.
- `tools/EpicProbe` – `epic-probe`, a command-line tool that exercises the library against the real Epic services and can build an `.lcx` by hand.
- `tests` – fixtures are real manifests from the owner's library, checked against Legendary's reading of the same files; the plugin's import runs end to end against a fake Epic.

Games Epic marks as needing its DRM (ownership token), another store's launcher, an online connection, access checks, anti-cheat or Epic Online Services are flagged, not left out. Owned items without a download are listed as such.

Each imported game gets the External ID `Epic` = its app name. DLC with its own download becomes an expansion of its game when the game was imported first.

## Install

Upload `LANCommander.Plugins.Epic.<version>.nupkg` (from the CI artifact, or `dotnet pack src/LANCommander.Plugins.Epic -c Release`) on the server's Plugins page. Built against LANCommander 2.2.1.

API and formats follow [Legendary](https://github.com/legendary-gl/legendary) (GPL-3.0); no code is copied from it. For personal use: the client identifies itself as the Epic Games Launcher.
