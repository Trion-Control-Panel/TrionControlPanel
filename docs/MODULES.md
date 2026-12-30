# What Trion does: its modules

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
| Database Access / Database Editor | The game's accounts and realms, bans, tickets and the players online |
| Backup | Backs up the databases and configuration files, by hand or on a schedule, encrypted if wanted, to a folder, an S3 bucket, a WebDAV server or a second MySQL server; checks and restores them |
| Firewall, Fail2ban (Linux) | The server's firewall and protection against repeated sign-in attempts |
| DDNS | Keeps a dynamic DNS name pointed at your address |
| Event Log, Community | What happened on the server; news, bug reports, supporters |

Trion is available in English, German and Romanian.

The source of these modules is in [`modules/`](../modules/), one folder each. The Repack Installer
and the Server Builder are not part of this repository.

## Writing a module

A module is a Razor class library that references `Trion.Plugins.Sdk` as a NuGet package and
nothing else of Trion:

```bash
# from the repository root: the SDK as a package, where the modules look for it
dotnet pack src/Trion.Plugins.Sdk -c Release -o modules/trion-local-nuget-feed

# build a module; the optional property copies the DLL into a Trion's plugins folder
dotnet build modules/Trion.Plugin.Dashboard -c Release -p:TrionWebPluginsDir=<Trion.Web>/plugins
```

After changing the SDK without raising its version, delete
`~/.nuget/packages/trion.plugins.sdk/<version>` before packing again, or the old copy is used.
Each module in [`modules/`](../modules/) is a working example.

A module carries no CSS of its own: it is built from the SDK's components and MudBlazor, so it
looks like Trion. Trion loads a module only when its file is approved by the owner in Modules, or
carries a valid signature of the module store.

---

[Back to the README](../README.md)
