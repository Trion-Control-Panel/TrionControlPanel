# Trion's modules

Every feature of Trion Control Panel is a module: a Razor class library that references only
`Trion.Plugins.Sdk` (in `../src/Trion.Plugins.Sdk`) and MudBlazor. Each folder here is one module.

| Folder | Module | Runs on | Needs |
|---|---|---|---|
| `Trion.Plugin.Dashboard` | Dashboard | Windows, Linux | |
| `Trion.Plugin.ServerControl` | Server Control | Windows, Linux | |
| `Trion.Plugin.CustomServers` | Custom Servers | Windows, Linux | |
| `Trion.Plugin.Infrastructure` | Infrastructure (MySQL) | Windows, Linux | |
| `Trion.Plugin.WebServer` | Web Server (nginx, PHP, the game website) | Windows, Linux | Database Access |
| `Trion.Plugin.DatabaseAccess` | Database Access | Windows, Linux | |
| `Trion.Plugin.DatabaseEditor` | Database Editor | Windows, Linux | Database Access |
| `Trion.Plugin.Backup` | Backup (databases and configuration files, to a folder, S3, WebDAV or a second MySQL server) | Windows, Linux | |
| `Trion.Plugin.Firewall` | Firewall | Linux | |
| `Trion.Plugin.Fail2ban` | Fail2ban | Linux | |
| `Trion.Plugin.DdnsSettings` | DDNS | Windows, Linux | |
| `Trion.Plugin.EventLog` | Event Log | Windows, Linux | |
| `Trion.Plugin.Community` | Community (news, bug reports, supporters) | Windows, Linux | |

The Repack Installer and the Server Builder are not part of this repository.

## Build

From the repository root:

```bash
dotnet pack src/Trion.Plugins.Sdk -c Release -o modules/trion-local-nuget-feed
dotnet build modules/Trion.Plugin.Dashboard -c Release
```

Each module's `nuget.config` reads the SDK from `modules/trion-local-nuget-feed` (not checked in).
Add `-p:TrionWebPluginsDir=<Trion.Web>/plugins` to copy the built DLL into a Trion; approve it once
on Trion's Modules page.

## Rules a module keeps

- It talks to Trion and to other modules only through the SDK, never through a project reference.
- No CSS, no `style=` and no class names of its own: SDK components and MudBlazor only. The one
  exception is the website the Web Server module serves to players, in its `PublicSite/` folder.
- Every visible text is `T("English text")`, with the translations in `Localization/de.json` and
  `ro.json`.
- `module.json` and the plugin class say the same about name, platforms and required modules.

No module holds an address, key or password. The Community module's support links
(`Components/SupportButton.razor`) are empty: set your own.
