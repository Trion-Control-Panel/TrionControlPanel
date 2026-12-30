# Architecture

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

---

[Back to the README](../README.md)
