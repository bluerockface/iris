<p align="center">
  <img src="icons/icon.png" alt="Iris icon" width="72" />
</p>

<h1 align="center">Iris</h1>

<p align="center">
  A fast, GPU-accelerated system monitor and disk analyzer built with C#, .NET 11, and <a href="https://www.nuget.org/packages/CushtyUI">CushtyUI</a>.<br />
  <strong>One ~8.1 MiB native executable. &lt;100 ms startup.</strong><br />
  Truly portable — no installer, no browser, no Node.js, no WebView, no registry or <code>%APPDATA%</code> writes.
</p>

<p align="center">
  <img src="docs/screenshots/processes.png" alt="Iris Processes view (dark theme)" width="100%" />
</p>

## Highlights

- **One tiny portable binary** — NativeAOT compiles Iris to a single self-contained `~8.1 MiB` (`8.5 MB`) Windows executable (`win-x64`, zero extra DLLs or runtime required). Settings live in `iris.ini` right next to `Iris.exe` — delete the folder and nothing is left behind.
- **Fast & lightweight** — **<100 ms startup** (~71 ms measured on desktop with ~400 running processes), single-syscall `NtQuerySystemInformation` process sampling, single-pass `EnumWindows` + `IsHungAppWindow`, and deferred PDH GPU counters.
- **Processes** (`Ctrl+1`) — live CPU, GPU, RAM, and Disk I/O cards, inline sparklines, tree view (`Ctrl+T`), pinning (`Ctrl+P`), file Lock Finder (`Ctrl+L`), detail drawer, and CSV export.
- **Network** (`Ctrl+2`) — live Rx/Tx graphs, TCP/UDP (IPv4 & IPv6) connections, per-process summary (`Ctrl+M`), optional reverse DNS (`Ctrl+D`), and CSV export.
- **Storage** (`Ctrl+3`) — drive usage cards, parallel directory scanner with interactive treemap, and a nine-phase disk benchmark (`Ctrl+B`).
- **Startup** (`Ctrl+4`) — Windows Run keys & Startup folder entries with Enable/Disable toggles (read-only macOS LaunchAgents support).
- **Themes & keyboard-first** — dark/light mode, 4 accent colors, command palette (`Ctrl+K`), search (`Ctrl+F`), and shortcut sheet (`F1`).

## More views

<table>
  <tr>
    <td width="50%"><strong>Network Inspector</strong><br /><img src="docs/screenshots/network.png" alt="Iris Network view" /></td>
    <td width="50%"><strong>Storage Analyzer</strong><br /><img src="docs/screenshots/storage.png" alt="Iris Storage treemap view" /></td>
  </tr>
  <tr>
    <td colspan="2"><strong>Light Theme</strong><br /><img src="docs/screenshots/processes-light.png" alt="Iris Processes view (light theme)" /></td>
  </tr>
</table>

## Process filter syntax

Combine space-separated terms in the search box:

```text
chrome cpu>10 mem>200mb
pid:1234
gpu>5 status:running
```

## Download

Don't want to build from source? Grab the latest standalone Windows x64 binary from **[Releases](https://github.com/bluerockface/iris/releases/latest)** — just download `Iris.exe` (~8.1 MiB), put it anywhere, and run it.

Settings are saved portably in `iris.ini` beside the executable — no installer, no .NET runtime, no registry keys, and no `%APPDATA%` folder.

## Build & run

Requires a .NET SDK supporting `net11.0`.

```powershell
dotnet run --project src\Iris.csproj
```

Publish a standalone NativeAOT binary for Windows (requires Visual Studio Build Tools with **Desktop development with C++**):

```powershell
dotnet publish src\Iris.csproj -c Release -r win-x64
dotnet publish src\Iris.csproj -c Release -r win-arm64
```

Output: `src\bin\Release\net11.0\<rid>\publish\Iris.exe` (~8.1 MiB / 8.5 MB standalone binary on `win-x64`, plus an optional `.pdb` for debugging).

## Tests

```powershell
dotnet run --project tests\Iris.Checks.csproj
```

## License

[MIT](LICENSE) — see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for attributions.
