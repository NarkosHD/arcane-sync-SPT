# Arcane Sync

Keeps players' client mods in sync with the server, for **SPT 5.0**.

When a player starts the game, Arcane Sync compares their client mods with the server's. If the server has new, updated or removed mods, it shows the changes and downloads them after the player agrees. This happens before BepInEx loads the plugins, so most updates need no restart.

![The update window lists new, updated and removed mods](docs/images/update.png)

## Features

- Syncs `BepInEx/plugins` and `BepInEx/patchers`, downloading only the files that differ.
- Checks every download (SHA-256) before installing. If a download or an install fails, the previous files stay in place.
- Makes the client mods identical to the server's: mods the server does not have are removed, also if the player installed them by hand (unless the server owner [lets players keep them](#server-owner)). A copy stays in `BepInEx/ArcaneSync/removed`.
- Keeps settings files that a player changed inside a mod's folder, until the server's copy changes.
- Lets the server owner exclude mods from the sync, and choose whether players keep them.
- Lets the server owner update SPT and the server's mods, on a page in the browser.
- Starts the game normally if the server cannot be reached.
- Updates without windows when it detects a Fika headless client.
- Interface in English and Italian.

The sync does not include server mods or `BepInEx/config`, and it never replaces SPT's own files on the players' PCs.

## Requirements

- Windows x64
- SPT 5.0.x on the server and on every client

SPT can be installed on any drive and in any folder, but avoid `Program Files`: Windows may block changes there. Linux is untested.

## Installation

Download the zip from the [Releases page](https://github.com/NarkosHD/arcane-sync-SPT/releases) and extract it into the SPT folder, the one with `EscapeFromTarkov.exe`.

- **Server:** extract everything, then restart the server.
- **Players:** only the `BepInEx` folder is needed, and only once. Later versions of Arcane Sync also arrive through the sync.

Remove any old version of Corter-ModSync first, including `BepInEx/patchers/Corter-ModSync-Prepatch.dll`.

## Usage

### Server owner

Add, update or delete client mods in the server's `BepInEx` folder. Arcane Sync picks up the changes without a server restart. If a mod also has a server part, restart the server for that part.

By default, players receive **all** the client mods in that folder. To leave some out, edit `SPT_Runtime/user/mods/ArcaneSync/config.json`:

```json
{ "exclude": ["BepInEx/plugins/MyMod", "BepInEx/plugins/**/*.cfg"] }
```

`*` matches inside one folder, and `**` also matches subfolders. By default, players who have an excluded mod lose it too, because they only keep what the server sends. It stays in the server's own folder.

To let players keep excluded mods, set `keepExcluded` to `true`:

```json
{ "exclude": ["BepInEx/plugins/MyMod"], "keepExcluded": true }
```

Arcane Sync then neither sends nor removes the files that match `exclude`. This also works for mods that only the players have. Mods that are neither on the server nor excluded are still removed.

- Before turning it on, let all players sync once with a version of Arcane Sync that has this option. Older versions ignore it and still remove excluded mods, also during the sync that updates them.
- The entries in `exclude` are then sent to the players, so anyone who can reach the server can read them.

### Updating the server's mods

When the server starts, it asks the [Forge](https://sp-mod.com) whether the installed client and server mods have a newer version. If so, a window appears on the server's PC. **Yes** opens `https://<server address>:6969/arcanesync/mods` in the browser. Whoever runs the server gets the same notice when starting the game, which then closes. The page is also in SPT's web panel.

![Notice on the server's PC: 5 mods can be updated](docs/images/updates-notice.png)

![The updates page with SPT and five mods that can be updated](docs/images/updates-page.png)

There you can read the release notes of each mod and update all of them or only the ones you select. If a server mod changed, the page asks to restart the server: **Restart now** saves the profiles and restarts it, which disconnects the players. If you wait, the sync is paused until the restart. Client mods alone need no restart.

![Release notes of a mod, shown in the page](docs/images/updates-notes.png)

![After an update, the page asks to restart the server](docs/images/updates-restart.png)

- **Server on the same PC:** nothing to set up.
- **Server on another PC:** sign in with an SPT administrator account, after changing its starting password. To be told at game start, create an empty file `BepInEx/ArcaneSync/admin` on your PC.
- The browser warns about the certificate, because SPT uses a self-signed one.
- **Files you edited are kept.** If the author changed the same file, the new one is saved next to it with `.nosync` at the end of the name.
- The files replaced by the last update of each mod are in `SPT_Runtime/user/ArcaneSync/backup`.
- Compatibility goes by SPT series: a mod for 5.0.0 is fine on 5.0.1, but not on 5.1.0, where it is listed as "blocked" until it is updated.
- Updates are listed as "blocked" when they do not fit the other mods or need a mod you do not have. The Forge does not mark optional dependencies, so you may still be able to update such a mod by hand.
- If the server closes during an update, the previous files come back at the next start, and the page asks for one more restart. If SPT no longer loads any mods, copy the files from the backup folder into the SPT folder yourself and delete `SPT_Runtime/user/ArcaneSync/pending.json`.
- Mods listed as "not recognised" are unknown to the Forge, or declare a version other than the published one. Check them yourself.

This needs a Windows server. It does not install new mods.

**Updating SPT:** the same page reports new SPT patches of your series, for example from 5.0.0 to 5.0.1. **Update SPT** downloads the official package from GitHub (about 700 MB), checks its SHA-256, stops the server, replaces the files and starts it again. If you already have the newest version, **Reinstall** puts the original files back. Close the game and the launcher on the server's PC first.

![Confirmation before SPT is downloaded and reinstalled](docs/images/spt-update.png)

- **Kept:** profiles, mods, their settings and the values in `http.json`.
- **Reset,** as when updating by hand: other changes in `SPT_Data` and `BepInEx.cfg`. The page first lists the SPT configs you edited.
- **Backup:** the replaced files and the profiles are in `SPT_Runtime/user/ArcaneSync/spt/backup`, for the last update only (about 1.7 GB). If SPT no longer starts, run `restore.cmd` there.
- A new series, such as 5.1, is only reported, because it needs a new installation.
- Other players have to update SPT on their own PCs.

### Players

Start the game from the launcher as usual. Choose **Yes** to update, or **No** to skip until the next start.

> **Yes** also removes the client mods that the server does not have, including the ones you added yourself, unless the server owner lets you keep them. They are moved to `BepInEx/ArcaneSync/removed`. Settings that the server's mods saved on your PC stay.

![Download progress](docs/images/progress.png)

If something in `BepInEx/patchers` changed, the game closes and must be started again from the launcher.

![Restart message](docs/images/restart.png)

> On the first sync, files that differ from the server's are replaced, including settings stored inside a mod's folder.

## Security

Synced DLLs run on the player's PC, so **only connect to servers you trust**.

SPT servers use self-signed certificates. Arcane Sync remembers the certificate from the first connection and asks for confirmation if it changes:

![Certificate warning](docs/images/certificate.png)

Anyone who can reach the server can download the client mods it shares. Only SPT administrators can update the server's mods.

To look for updates, the server connects to `api.github.com` for SPT and to `sp-mod.com` for mods, where it sends the identifier and version of each installed mod. Packages are downloaded only after an administrator chooses to update, from the addresses listed on the Forge, usually GitHub. The Forge publishes no checksums, so this needs the same trust as installing a mod by hand.

## Troubleshooting

- Messages are in `BepInEx/LogOutput.log`. Look for `ArcaneSync`.
- If players cannot connect, check the server address in `SPT_Runtime/SPT_Data/configs/http.json` and the firewall port (6969 by default).
- To reset the sync, delete `BepInEx/ArcaneSync`. This also deletes the copies of removed mods in `BepInEx/ArcaneSync/removed`.

## Building

Requires PowerShell 7, the .NET 10 SDK and an SPT 5.0 installation.

```powershell
pwsh -File build.ps1 -SptDir "D:\SPT"
```

This runs the tests, builds the mod and creates the zip in `dist`.

## Credits

Inspired by [ModSync](https://github.com/Dildz/ModSync-for-SPT4) by Corter and Dildz.

Made with the help of [Claude](https://claude.com/claude-code), Anthropic's AI assistant.

Released under the [MIT License](LICENSE).

*The screenshots show example mods. The language of the buttons follows Windows.*
