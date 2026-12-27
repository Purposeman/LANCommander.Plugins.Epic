# LANCommander.Plugins.Epic

Imports games from the Epic Games Store into LANCommander, as `LANCommander.Plugins.Amazon` does for Amazon Games. Work in progress.

- `src/LANCommander.Epic` – sign-in, library and catalog, manifests (binary v12–24, JSON, encrypted) and chunked downloads. No server dependency.
- `tools/EpicProbe` – `epic-probe`, a command-line tool that exercises the library against the real Epic services.
- `tests` – fixtures are real manifests from the owner's library, checked against Legendary's reading of the same files.

Games Epic marks as needing its DRM (ownership token), another store's launcher, an online connection or anti-cheat are flagged, not left out.

API and formats follow [Legendary](https://github.com/legendary-gl/legendary) (GPL-3.0); no code is copied from it. For personal use: the client identifies itself as the Epic Games Launcher.
