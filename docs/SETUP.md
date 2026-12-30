# Setting Trion up from this source

This repository holds Trion Control Panel's source and **no addresses, keys or passwords of any
running service**. Built as it is, Trion starts, lets you sign in and manages what is on its own
machine; everything that comes from a server (modules from the store, repacks, updates, accounts,
news) is unavailable until you name a server of your own. This page says what to set.

Contents: [Build and run](#1-build-and-run) · [The Phoenix server](#2-the-phoenix-server) ·
[The API Trion needs](#3-the-api-trion-needs) · [Signing keys](#4-signing-keys) ·
[Trion.API](#5-trionapi) · [Packages and the installer](#6-packages-and-the-installer) ·
[What never goes into the repository](#7-what-never-goes-into-the-repository)

## 1. Build and run

You need the .NET 10 SDK, 10.0.116 / 10.0.405 or newer (an older one is refused by
`Directory.Build.targets`).

```bash
dotnet build src/Trion.Web/Trion.Web.csproj -c Release
dotnet run --project src/Trion.Web/Trion.Web.csproj
```

Open the address it prints. The first visit is the setup wizard: an owner account and where Trion
keeps its settings. For process control (starting game servers, installing packages on Linux) the
agent must run too: `src/Trion.Agent`; on Linux `deploy/linux/install.sh` installs both as services.

Without modules Trion shows only Modules and Settings. A module is a DLL in the `plugins/` folder
next to Trion; one you built yourself is approved once by the owner on the Modules page (see
[Signing keys](#4-signing-keys)).

## 2. The Phoenix server

"Phoenix" is the name of the server Trion asks for modules, repacks, its own updates and accounts.
Its address is one setting:

| Setting | Environment variable | Meaning |
|---|---|---|
| `Phoenix:Host` | `Phoenix__Host` | The server's address, e.g. `https://phoenix.example.org`. Empty = none. |
| `Phoenix:Backend` | `Phoenix__Backend` | `beta` switches to the test server below. |
| `Phoenix:BetaHost` | `Phoenix__BetaHost` | The test server's address, used only with `Phoenix:Backend` = `beta`. |

Set it in `src/Trion.Web/appsettings.json`, in an `appsettings.Production.json` next to the program
(not checked in), or in the service's environment (`/etc/trion/environment` on Linux).

While it is empty, Trion uses the stand-in `https://phoenix.invalid`, an address that can never be
reached, so every such call fails like a server that is offline and the log says once at startup
that no Phoenix server is set. Nothing else stops working.

The code that reads it: `src/Trion.Core/Constants/PhoenixBackend.cs`. The links a build may show to
its own website, support page and Discord are the empty constants at the top of
`src/Trion.Core/Constants/ExternalLinks.cs`.

## 3. The API Trion needs

A server that wants to be Trion's Phoenix answers the paths below, all under `/api/v1`, as JSON.
They are listed in `src/Trion.Core/Constants/ApiEndpoints.cs`; the classes named in the last
column are what Trion reads from each answer, so they are the exact field names.

**Every call carries the header `X-API-Key`** (never in the address). Only the first call, which
hands out a guest key, comes without one. A key is a guest key or the key of a signed-in account;
Trion stores it in the operating system's protected storage.

### Keys and the account

| Call | What for | Read by |
|---|---|---|
| `POST /keys/guest` (no key) | A guest key for an install nobody signed in to. Answer 429 with `Retry-After` when an address asked too often. | `Auth/PhoenixIdentityService.cs` |
| `POST /auth/login` (form: `login`, `password`) | Sign in to an account; answers the account's key, or a two-factor challenge. | `PhoenixIdentityService.SendLoginAsync` |
| `POST /auth/two-factor` (form: `challenge`, `code`) | Finish a sign-in with two factors. | same |
| `GET /keys/current`, `GET /me` | Who the key belongs to and what it may use. | `Services/Phoenix/PhoenixAccountService.cs` |
| `POST /heartbeat` | Sent about every 90 s; its answer also tells Trion about maintenance. | `Services/Phoenix/PhoenixHeartbeatWorker.cs` |
| `GET /ip` | The public address of the machine. | `Services/Network/NetworkInfoService.cs` |

### Modules (the store)

| Call | What for | Read by |
|---|---|---|
| `GET /modules` (`?channel=beta`) | The modules on offer: slug, name, description, version, platforms, requires, minimum SDK. | `Plugins/PluginStoreEntry.cs` |
| `GET /modules/{slug}/download` (`?channel=beta`) | `version`, `channel`, `platforms`, `requires`, `filename`, a short-lived `url` to the file, its `sha256` and its `signature`. | `Plugins/PluginInstaller.cs` (`ModuleDownload`) |

Trion downloads the file from `url`, compares the SHA-256 and checks the signature
([Signing keys](#4-signing-keys)) before it loads the module.

### Trion's own updates

| Call | What for | Read by |
|---|---|---|
| `GET /trion/update?channel=stable\|beta&os=windows-setup\|linux-setup` | The newest release for that system: `version`, `channel`, `os`, `download_url`, `file_size`, `notes`, `released_at`, `signature`. | `Services/Update/TrionWebRelease.cs` |

Only an installed copy updates itself (the Windows installer, or `install.sh` on Linux), and only
with an archive whose signature matches and whose version is newer.

### Repacks

| Call | What for | Read by |
|---|---|---|
| `GET /repacks` | The catalog of server packages. | `Services/Repack/RepackCatalogEntry.cs` |
| `GET /repacks/{slug}/versions`, `/changelog` | A repack's builds and what changed. | `Services/Repack/RepackManager.cs` |
| `GET /repacks/{slug}/files?version=` | Every file of a build with its size and SHA-256, for repair and update by file. | `Services/Repack/RepackFileList.cs` |
| `POST /repacks/{slug}/download` | A short-lived signed `url` to the build's zip (which must allow HTTP Range requests) and its SHA-256. | `Services/Repack/RepackInstaller.cs` |
| `GET /custom-repacks`, `GET /custom-repacks/{id}/download` | An account's own repacks. | `Services/Phoenix/PhoenixAccountService.cs` |
| `GET /linux-builder/catalog` | Suggested cores for the Server Builder (name, type, git address, branch). The builder works without it. | `Services/Repack/LinuxRepackBuilder.cs` |

### Content

| Call | What for | Read by |
|---|---|---|
| `GET /news?limit=` | News posts for the bell in the header. | `Services/Phoenix/PhoenixContentService.cs` |
| `GET /supporters`, `GET /donation-goal` | The supporter wall and the donation bar. | same |
| `GET /site-ads` | Ads for the game website a server owner hosts. | same |
| `POST /bug-reports`, `GET /bug-reports`, `GET /bug-reports/{id}`, `POST /bug-reports/{id}/messages` | Report a bug and talk about it. | same |

### Maintenance

A server that is closed answers 503 with `{"error": "maintenance", "message": "..."}`; one whose
website alone is closed adds the header `X-Phoenix-Maintenance: website` to its answers. Trion
shows either on every page (`Services/Phoenix/PhoenixMaintenance.cs`).

## 4. Signing keys

Trion trusts two public keys that are compiled in. They belong to the project's official builds;
**a build of your own replaces both with its own keys**, otherwise it can load only official
modules and updates.

| What is signed | Public key in | Private key |
|---|---|---|
| Trion's releases | `src/Trion.Core/Services/Update/ReleaseSignature.cs` (`PublicKeyPem`) | Read by `tools/Trion.ReleaseSigner` from `TRION_RELEASE_SIGNING_KEY` or `~/.trion/release-signing-key.pem` |
| Store modules | `src/Trion.Core/Plugins/PluginVerifier.cs` (`PublicKeyPem`) | Kept by the server that signs the modules it hands out |

Make a pair (RSA, 3072 bits or more):

```bash
openssl genrsa -out release-signing-key.pem 3072
openssl rsa -in release-signing-key.pem -pubout
```

Paste the public part into the file above, keep the private file outside the repository, and
rebuild the signer after changing `ReleaseSignature.cs` (the updater links the same file).

A module you built yourself needs no signature: put its DLL into `plugins/` and approve it on the
Modules page (its SHA-256 is then remembered). `Plugins:StrictMode` = `false` in
`appsettings.json` loads every DLL there without asking: for development only.

**Windows code signing** is separate: `scripts/create-cert.ps1` makes a self-signed certificate
(set your own address and contact in the script first). Its `.pfx` is the private key; it and
`thumbprint.txt` are ignored by git and must stay out of the repository.

## 5. Trion.API

`src/Trion.API` is a separate REST service that shares no code with the control panel. Before it
runs, set in its `appsettings.json` (or the environment):

| Setting | Meaning |
|---|---|
| `ConnectionStrings:Default` | Its MySQL database; replace `CHANGE_ME`. |
| `AdminApiKey` | A long random value; replace the placeholder. |
| `Jwt:SecretKey` | 32 characters or more, random; replace the placeholder. |
| `Repack:ServiceUrl`, `Repack:HmacSecret`, `Repack:PublicBaseUrl` | Only with a build service of your own. |
| `Cors:AllowedOrigins` | The websites that may call it from a browser, e.g. `["https://example.org"]`. Empty = none. |

Make a random value with `openssl rand -base64 48`.

## 6. Packages and the installer

- `package-release.ps1` (Windows, PowerShell) builds the archives and the setup packages into
  `dist/` and signs them with your release key.
- `installer/TrionSetup.iss` (Inno Setup) is the Windows installer; `AppURL` and `AppSupportURL`
  at its top are the links it shows.
- `deploy/linux/` holds `install.sh`, the systemd units and the polkit rule of the Linux package.

## 7. What never goes into the repository

- Private keys and certificates with a key: `*.pem`, `*.key`, `*.pfx`, `*.p12`.
- `appsettings.Production.json`, `.env` files, anything with a real password or key.
- A real server's address in `ExternalLinks.cs` or `appsettings.json`, if you want it kept out
  of public view: set it in the environment of the machine that builds or runs Trion.

All of these are in `.gitignore`. Before a commit, `git status` should show none of them.
