# Arcane Sync

Keeps players' client mods in sync with the server, for **SPT 5.0**.

When a player starts the game, Arcane Sync compares their client mods with the server's. If the server has new, updated or removed mods, it shows the changes and downloads them after the player agrees. This happens before BepInEx loads the plugins, so most updates need no restart.

![The update window lists new, updated and removed mods](docs/images/update.png)

## Features

- Syncs `BepInEx/plugins` and `BepInEx/patchers`, downloading only the files that differ.
- Checks every download (SHA-256) before installing. If a download or an install fails, the previous files stay in place.
- Removes only mods that Arcane Sync installed. Players keep their own mods.
- Keeps settings files that a player changed inside a mod's folder, until the server's copy changes.
- Lets the server owner exclude mods from the sync.
- Starts the game normally if the server cannot be reached.
- Updates without windows when it detects a Fika headless client.
- Interface in English and Italian.

It does not sync server mods or `BepInEx/config`, and it never replaces SPT's own files.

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

`*` matches inside one folder, and `**` also matches subfolders. If you exclude a mod that players already received through Arcane Sync, it is removed from their game.

### Players

Start the game from the launcher as usual. Choose **Yes** to update, or **No** to skip until the next start.

![Download progress](docs/images/progress.png)

If something in `BepInEx/patchers` changed, the game closes and must be started again from the launcher.

![Restart message](docs/images/restart.png)

> On the first sync, files that differ from the server's are replaced, including settings stored inside a mod's folder.

## Security

Synced DLLs run on the player's PC, so **only connect to servers you trust**.

SPT servers use self-signed certificates. Arcane Sync remembers the certificate from the first connection and asks for confirmation if it changes:

![Certificate warning](docs/images/certificate.png)

Anyone who can reach the server can download the client mods it shares.

## Troubleshooting

- Messages are in `BepInEx/LogOutput.log`. Look for `Arcane Sync`.
- If players cannot connect, check the server address in `SPT_Runtime/SPT_Data/configs/http.json` and the firewall port (6969 by default).
- To reset the sync, delete `BepInEx/ArcaneSync`. Arcane Sync then forgets which mods it installed and no longer removes them automatically.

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
