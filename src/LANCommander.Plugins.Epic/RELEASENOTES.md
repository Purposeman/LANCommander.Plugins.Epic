## 0.1.1

- Mark games you have tested as not DRM-free, from the flag button on each row or for all selected games, with an optional note on what happened. They show a red "Not DRM-free" tag (the note and date on hover) and have their own filter. Importing a marked game still works, with a warning. The marks are kept in `tested.json` in the plugin's folder and survive refreshing the library.

## 0.1.0

First version.

- Link Epic Games accounts by signing in on Epic's page and pasting back the code it shows. Tokens are kept encrypted with the plugin's own key ring.
- The library lists every game and DLC the accounts own, with flags for what may need the Epic launcher: Epic's DRM (ownership token), another store's launcher, not approved for offline play, access checks, anti-cheat and Epic Online Services. Nothing is hidden; owned items without a download are shown as such.
- Import in the background: the live build's manifest is read, its files are downloaded chunk by chunk and checked against their SHA-1, and the package gets the launch action from the manifest (run from the program's own folder).
- The game's Epic app name becomes its External ID (provider `Epic`). Importing again updates the same game; a newer build on Epic shows as an update.
- A runtime prerequisite is left out when the Runtime Pack is linked, and runs from an install script otherwise. Other prerequisites run from an install script.
- DLC with a download of its own is imported as an expansion of its game, installed into the game's folder, when the game was imported first. Games are queued before their DLC.
- Settings for the Runtime Pack and other redistributables, platform (PC (Microsoft Windows) by default), where the import report goes (file `Epic-import.txt` in the archive, notes, or both), compression, download parallelism and work folders.
