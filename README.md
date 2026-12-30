<p align="center">
  <img src="icons/icon.png" alt="Iris icon" width="72" />
</p>

<h1 align="center">Iris</h1>

<p align="center">
  A fast, GPU-accelerated system monitor and disk analyzer built with C#, .NET 11, and <a href="https://www.nuget.org/packages/CushtyUI">CushtyUI</a>.<br />
  <strong>One ~8 MB native executable. &lt;100 ms startup.</strong><br />
  Truly portable — no installer, no browser, no Node.js, no WebView, no registry or <code>%APPDATA%</code> writes.
</p>

<p align="center">
  <img src="docs/screenshots/demo.gif" alt="Iris demo (Processes, Tree View, Command Palette, Hardware Thermals, Light/Dark Theme)" width="100%" />
</p>

<p align="center">
  <sub>Recorded natively at 60 fps with CushtyUI — <a href="docs/screenshots/demo.mp4">download the full 1280×760 MP4 (1.8 MB)</a>.</sub>
</p>

## Highlights

- **Single portable exe.** Compiles with NativeAOT to ~8 MB on Windows with no extra DLLs or runtime needed. Settings live in `iris.ini` next to `Iris.exe`.
- **Fast startup.** Opens in under 100 ms (~71 ms with ~400 processes running) without waiting on GPU counters or disk scans.
- **Processes (`Ctrl+1`).** Live CPU, GPU, RAM, and disk graphs, sparklines, tree view (`Ctrl+T`), pinning (`Ctrl+P`), process details, and CSV export.
- **Lock Finder (`Ctrl+L`).** Shows what's holding a file or folder open, including nested files, directory watchers, and terminals with that folder as their working directory.
- **Network (`Ctrl+2`).** Live Rx/Tx throughput, TCP/UDP connections (IPv4 & IPv6), per-process totals (`Ctrl+M`), optional reverse DNS (`Ctrl+D`), and CSV export.
- **Storage (`Ctrl+3`).** Drive usage, fast folder scanner with a treemap, and a disk benchmark (`Ctrl+B`).
- **Startup (`Ctrl+4`).** Turn Windows Run keys and Startup folder items on or off.
- **Hardware (`Ctrl+5`).** Live temps, power, fan, and load graphs (NVIDIA, AMD, Intel, and ACPI, no admin required), plus CPU topology, caches, RAM/DIMMs, motherboard/BIOS, and GPU info. Exports as plain text with serial numbers and UUIDs left out.
- **Themes & shortcuts.** Light/dark mode, 4 accents, command palette (`Ctrl+K`), search (`Ctrl+F`), and shortcut sheet (`F1`).

## More views

<table>
  <tr>
    <td width="50%"><strong>Network Inspector</strong><br /><img src="docs/screenshots/network.jpg" alt="Iris Network view" /></td>
    <td width="50%"><strong>Storage Analyzer</strong><br /><img src="docs/screenshots/storage.png" alt="Iris Storage treemap view" /></td>
  </tr>
  <tr>
    <td width="50%"><strong>Hardware</strong><br /><img src="docs/screenshots/hardware.png" alt="Iris Hardware view" /></td>
    <td width="50%"><strong>Light Theme</strong><br /><img src="docs/screenshots/processes-light.png" alt="Iris Processes view (light theme)" /></td>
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

Grab the latest standalone Windows binary (`x64` or `arm64`) from **[Releases](https://github.com/bluerockface/iris/releases/latest)** — download `Iris-win-x64.exe` or `Iris-win-arm64.exe` (~8 MB), put it anywhere, and run it.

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

Output: `src\bin\Release\net11.0\<rid>\publish\Iris.exe` (~8 MB standalone binary on `win-x64`, plus an optional `.pdb` for debugging).

## Tests

```powershell
dotnet run --project tests\Iris.Checks.csproj
```

## License

[MIT](LICENSE) — see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for attributions.
