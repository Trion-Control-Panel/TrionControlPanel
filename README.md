<div align="center">

<img src="res/icons/trion-logo/TrionLogoNew.png" width="72" alt="Trion logo" />

# Trion Control Panel

**A control panel for your own World of Warcraft emulator server, in the browser, on Windows and Linux**

[![CI](https://github.com/Trion-Control-Panel/TrionControlPanel/actions/workflows/dotnet.yml/badge.svg)](https://github.com/Trion-Control-Panel/TrionControlPanel/actions/workflows/dotnet.yml)
![Version](https://img.shields.io/badge/version-0.7.0-00D4FF?style=flat)
![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat)
![License](https://img.shields.io/github/license/Trion-Control-Panel/TrionControlPanel)

</div>

Trion Control Panel installs, starts and looks after a private World of Warcraft emulator server
(AzerothCore, TrinityCore and its forks, CMaNGOS, vMaNGOS, AscEmu) together with the MySQL database
and the web server it needs. It runs as a service on the machine that hosts the game server, and
you use it in a browser; on Windows it also comes with `Trion.exe`, a window with a tray icon.

Trion itself is small: every feature is a module you add inside it.

## Documentation

| Page | What is in it |
|---|---|
| [Setup](docs/SETUP.md) | Build and run this source, the server Trion talks to, the API it needs, signing keys |
| [Modules](docs/MODULES.md) | What Trion does, module by module, and how to write one |
| [Module sources](modules/README.md) | The thirteen modules in this repository and how to build them |
| [Architecture](docs/ARCHITECTURE.md) | The projects and how they fit together |
| [Build and test](docs/BUILD.md) | The commands for Windows and Linux |
| [Security](docs/SECURITY.md) | How Trion is protected, where secrets belong, how to report a vulnerability |
| [Contributing](docs/CONTRIBUTING.md) | How to send a change |

## License

Distributed under the terms of the [LICENSE](LICENSE). Trion contains no game data and no game art;
World of Warcraft is a trademark of Blizzard Entertainment, and this project is not affiliated with it.

<div align="center">

Made with care by FlyingPhoenix

</div>
