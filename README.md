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

- **One tiny portable binary** — NativeAOT compiles Iris to a single self-contained `~8 MB` Windows executable (`win-x64`, zero extra DLLs or runtime required). Settings live in `iris.ini` right next to `Iris.exe` — delete the folder and nothing is left behind.
- **Fast & lightweight** — **<100 ms startup** (~71 ms measured on desktop with ~400 running processes), single-syscall `NtQuerySystemInformation` process sampling, single-pass `EnumWindows` + `IsHungAppWindow`, and deferred PDH GPU counters.
- **Processes** (`Ctrl+1`) — live CPU, GPU, RAM, and Disk I/O cards, inline sparklines, tree view (`Ctrl+T`), pinning (`Ctrl+P`), detail drawer, and CSV export.
- **Lock Finder** (`Ctrl+L`) — find processes locking a file or folder using OS handle scanning (`NtQuerySystemInformation` + `FileProcessIdsUsingFileInformation`) and Windows Restart Manager, catching deep files, open directories, watchers, and process working directories with no 512-file limit.
- **Network** (`Ctrl+2`) — live Rx/Tx graphs, TCP/UDP (IPv4 & IPv6) connections, per-process summary (`Ctrl+M`), optional reverse DNS (`Ctrl+D`), and CSV export.
- **Storage** (`Ctrl+3`) — drive usage cards, parallel directory scanner with interactive treemap, and a nine-phase disk benchmark (`Ctrl+B`).
- **Startup** (`Ctrl+4`) — Windows Run keys & Startup folder entries with Enable/Disable toggles.
- **Hardware** (`Ctrl+5`) — live temperature graphs (non-admin NVIDIA NVML, AMD ADL2, Intel IGCL, and Windows ACPI thermal zones with power, fan, and load readouts), plus CPUID/ARM64 info, P/E-core topology, log-scaled cache hierarchy bars, ISA flags, SMBIOS motherboard/BIOS details, visual memory breakdown and DIMM table, and vendor-accented DXGI graphics cards with plain-text copy export. Serial numbers and SMBIOS UUIDs are omitted for privacy.
- **Themes & keyboard-first** — dark/light mode, 4 accent colors, command palette (`Ctrl+K`), search (`Ctrl+F`), and shortcut sheet (`F1`).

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
