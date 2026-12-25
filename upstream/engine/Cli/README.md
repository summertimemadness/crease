# Engine sidecar source

This directory and `../BlobsetEngine` contain the GPL-3.0-or-later source for
`C26Customizer.Cli.exe`, the separate engine bundled with Extra Cover and with
Extra Cover Pack Studio. The same source is attached, as a zip, to every
release that ships the engine.

Build on Windows with the .NET 10 SDK:

```powershell
dotnet publish engine/Cli/C26Customizer.Cli.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

The build restores one third-party package from NuGet, `ZstdSharp.Port`
(MIT), at the exact version named in
`../BlobsetEngine/C26Customizer.BlobsetEngine.csproj`.

Extra Cover and Pack Studio are separate proprietary programs and are not
included in this source. They run the engine as its own process and talk to
it over JSON/stdio: one-shot commands for applying and removing packs, and
`serve` for read-only browsing (see `Serve.cs`). Run it without arguments to
see the command error response.
