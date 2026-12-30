# Security

- Every page and endpoint needs a signed-in user; repeated wrong passwords lock the account and
  the address.
- Trion talks to its agent over a local pipe with signed commands, and the agent runs only
  commands from a fixed list. Game servers never run as root.
- Updates and store modules are checked against a signature before they are used.

Found a vulnerability? Please do **not** open a public issue. Report it privately through
[GitHub's security advisories](https://github.com/Trion-Control-Panel/TrionControlPanel/security/advisories/new).

## Where secrets belong

The full guide is [docs/SETUP.md](SETUP.md). Nothing secret belongs in this repository. Every key and password in `appsettings.json` is a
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

---

[Back to the README](../README.md)
