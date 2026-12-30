<div align="center">

<img src="res/icons/trion-logo/TrionLogoNew.png" width="72" alt="Trion logo" />

# Trion Control Panel

**A control panel for your own World of Warcraft emulator server, in the browser, on Windows and Linux**

[![CI](https://github.com/Trion-Control-Panel/TrionControlPanel/actions/workflows/dotnet.yml/badge.svg)](https://github.com/Trion-Control-Panel/TrionControlPanel/actions/workflows/dotnet.yml)
![Version](https://img.shields.io/badge/version-0.7.0-00D4FF?style=flat)
![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat)
![Platform](https://img.shields.io/badge/platform-Windows%20%7C%20Linux-22C55E?style=flat)
![License](https://img.shields.io/github/license/Trion-Control-Panel/TrionControlPanel)

[What it is](#what-is-trion) · [Install](#install) · [Setup guide](docs/SETUP.md) · [Architecture](#architecture) · [Build](#build-and-test) · [Security](#security) · [Contributing](#contributing)

</div>

---

## What is Trion?

Trion Control Panel installs, starts and looks after a private World of Warcraft emulator server
(AzerothCore, TrinityCore and its forks, CMaNGOS, vMaNGOS, AscEmu) together with the MySQL database
and the web server it needs.

It is a web application (Blazor Server) that runs as a service on the machine that hosts the game
server. You open it in a browser; on Windows it also comes with `Trion.exe`, a window with a tray
icon, so it feels like a normal program.

> **Trion Desktop (the WPF application) is retired.** Trion Control Panel with `Trion.exe` replaces
> it and takes over an existing Desktop install's database, repacks and settings at first setup.
> The old code is in this repository's history.

## What it does

Trion itself is a thin host: sign-in, the module system, the theme, the updater and the services
modules build on. Every feature is a **module** that is installed from the module store inside
Trion and talks to the host only through the SDK in this repository (`src/Trion.Plugins.Sdk`).

| Module | What it adds |
|---|---|
| Dashboard | The machine at a glance: processor, memory, disks, the game servers |
| Server Control | Start, stop and restart the database, the web server and the game servers; edit a server's configuration files |
| Repack Installer (Windows) | Install, update and repair ready-made server packages |
| Server Builder (Linux) | Build a server from its source code on your own machine and keep it up to date |
| Custom Servers | Add a server you set up yourself, by folder |
| Infrastructure | MySQL: install, versions, configuration |
| Web Server | nginx and PHP, certificates (also Let's Encrypt), and a website for your players |
| Database Access / Database Editor | The game's accounts and databases |
| Firewall, Fail2ban (Linux) | The server's firewall and protection against repeated sign-in attempts |
| DDNS | Keeps a dynamic DNS name pointed at your address |
| Event Log, Community | What happened on the server; news, bug reports, supporters |

Trion is available in English, German and Romanian.

## Install

This repository is the source. It names no server: built as it is, Trion runs and manages its own
machine, and the module store, repacks, updates and accounts stay empty until you set a server of
your own. **[docs/SETUP.md](docs/SETUP.md) explains what to set**: the server's address, the API
Trion needs from it, the signing keys and the installer.

Trion is handed out as setup packages only, never as a portable archive: `TrionSetup-X.exe` for
Windows 10 or newer (it installs Trion as the `TrionWeb` service on `http://localhost:57001` and
adds `Trion.exe` to the Start menu) and a Linux package whose `install.sh`
(`deploy/linux/install.sh`) sets up the services `trion-web` and `trion-agent` on Debian, Ubuntu,
Fedora, the RHEL family and Arch. `package-release.ps1` builds both.

The first visit opens the setup wizard: an owner account, where Trion keeps its settings
(MySQL by default) and, on Windows, what to take over from Trion Desktop.

## Architecture

```
            Browser                      Trion.exe (Windows: a window and a tray icon)
               |                                  |
               +----------------+-----------------+
                                |
                 Trion.Web  (Blazor Server, MudBlazor)
                 sign-in, module system, theme, updater
                                |
        Trion.Core  ------------+------------  modules (loaded at run time)
        settings, migrations, repacks,          use only Trion.Plugins.Sdk
        infrastructure, module loader
                                |
                 named pipe, every command HMAC-signed
                                |
                 Trion.Agent  (background service)
                 starts and stops programs, checked
                 against a fixed list of commands
                                |
                 Trion.Platform  (Windows and Linux specifics)

Trion.API  -  a separate REST service with no project references.
```

| Project | Purpose |
|---|---|
| `src/Trion.Web` | The control panel: Blazor Server, Trion's theme, the host for modules |
| `src/Trion.Web.Window` | `Trion.exe`: a WebView2 window with a tray icon (Windows only) |
| `src/Trion.Web.Updater` | Replaces an installed copy with a newer signed release |
| `src/Trion.Core` | Sign-in, settings, database migrations, repacks, infrastructure, the module loader |
| `src/Trion.Plugins.Sdk` | The contract between Trion and its modules, with the shared UI components |
| `src/Trion.Agent` | The service that starts and stops programs; the privilege boundary |
| `src/Trion.Platform` | Metrics and secret storage per operating system |
| `src/Trion.UI` | Shared Blazor components |
| `src/Trion.API` | Standalone REST service (minimal APIs, JWT) |
| `tools/Trion.ReleaseSigner` | Signs release archives |
| `deploy/linux` | The Linux install script, systemd units and the polkit rule |
| `installer` | The Windows installer (Inno Setup) |

## Build and test

You need the **.NET 10 SDK, 10.0.116 / 10.0.405 or newer**. The build refuses an older SDK
(`Directory.Build.targets`), because Trion is published self-contained and would ship that SDK's
unpatched runtime.

```bash
# Windows: the whole solution (Trion.exe is a Windows project)
dotnet build Trion.sln -c Release
dotnet test  Trion.sln -c Release

# Linux: the cross-platform projects
dotnet build src/Trion.Web/Trion.Web.csproj     -c Release
dotnet build src/Trion.Agent/Trion.Agent.csproj -c Release
dotnet build src/Trion.API/Trion.API.csproj     -c Release

dotnet test tests/Trion.Core.Tests/Trion.Core.Tests.csproj         -c Release
dotnet test tests/Trion.Agent.Tests/Trion.Agent.Tests.csproj       -c Release
dotnet test tests/Trion.Platform.Tests/Trion.Platform.Tests.csproj -c Release
```

Run it for development:

```bash
dotnet run --project src/Trion.Web/Trion.Web.csproj
```

Packages are built on Windows with `package-release.ps1` (see its header for the options).

### Writing a module

A module is a Razor class library that references `Trion.Plugins.Sdk` as a NuGet package and
nothing else of Trion:

```bash
dotnet pack src/Trion.Plugins.Sdk -c Release -o ../trion-local-nuget-feed
```

A module carries no CSS of its own: it is built from the SDK's components and MudBlazor, so it
looks like Trion. Trion loads a module only when its file is approved by the owner in Modules, or
carries a valid signature of the module store.

## Configuration

The full guide is [docs/SETUP.md](docs/SETUP.md). Nothing secret belongs in this repository. Every key and password in `appsettings.json` is a
placeholder or empty; set your own values in a file that is not checked in
(`appsettings.Production.json`, `appsettings.Local.json`) or in the environment
(`Section__Key`).

- `src/Trion.Web/appsettings.json`: logging, monitoring. Everything else is set in Trion's
  Settings and stored in its database; secrets go to the operating system's protected storage
  (DPAPI on Windows, files only the service's user can read on Linux).
- `src/Trion.API/appsettings.json`: addresses, the MySQL connection string, `AdminApiKey`,
  `Jwt:SecretKey` (32 characters or more). **Replace every `change-...` value before you run it.**
- Release signing uses a private key that is never in the repository
  (`TRION_RELEASE_SIGNING_KEY` or `~/.trion/release-signing-key.pem`). The matching public key is
  in `src/Trion.Core/Services/Update/ReleaseSignature.cs`; a fork that publishes its own releases
  replaces it with its own.

## Security

- Every page and endpoint needs a signed-in user; repeated wrong passwords lock the account and
  the address.
- Trion talks to its agent over a local pipe with signed commands, and the agent runs only
  commands from a fixed list. Game servers never run as root.
- Updates and store modules are checked against a signature before they are used.

Found a vulnerability? Please do **not** open a public issue. Report it privately through
[GitHub's security advisories](https://github.com/Trion-Control-Panel/TrionControlPanel/security/advisories/new).

## Contributing

1. Fork the repository and create a branch.
2. Keep a change to one thing, with a test where one fits.
3. Build and run the tests above, then open a pull request.

For larger changes please open an issue first to discuss the approach.

## License

Distributed under the terms of the [LICENSE](LICENSE) file in this repository.

Trion contains no game data and no game art. World of Warcraft is a trademark of Blizzard
Entertainment; this project is not affiliated with it.

---

<div align="center">

Made with care by FlyingPhoenix

</div>
