# Build and test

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

For the settings a build of your own needs (the server address, signing keys, the installer), see
[SETUP.md](SETUP.md).

---

[Back to the README](../README.md)
