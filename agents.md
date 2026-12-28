# Iris agent guide

Iris is a .NET 11 desktop app. CushtyUI renders the interface directly from C#. Work from the repository root in PowerShell.

## Source map

| File under `src/` | Responsibility |
| --- | --- |
| `Iris.csproj` | Target framework, CushtyUI package, NativeAOT, warning policy, and resources from `icons/` |
| `Program.cs` | Load settings, configure the window, fonts, and icon, and start the desktop host |
| `IrisApp.cs` | Shared app state, startup, navigation, palette, shortcuts, settings, and shutdown |
| `IrisApp.Processes.cs` | Process table, tree, drawer, commands, lock lookup, and export |
| `ProcessFilter.cs` | Parse search terms once per query and match sampled process rows |
| `SystemSampler.cs`, `GpuSampler.cs` | Process and system telemetry, rate baselines, histories, and Windows GPU counters |
| `LockFinderService.cs` | Windows Restart Manager file-lock lookup |
| `IrisApp.Network.cs`, `NetworkService.cs` | Connection and process views, interface rates, Windows IP Helper tables, and reverse DNS |
| `IrisApp.Storage.cs`, `StorageService.cs` | Drive discovery, directory scanning, treemap layout, and disk benchmarks |
| `IrisApp.Startup.cs`, `StartupService.cs` | Windows startup entries and toggles, plus read-only macOS LaunchAgents |
| `IrisTheme.cs`, `IrisSettings.cs` | Theme palettes and INI persistence |

The four view files extend the same partial `IrisApp` class. Keep UI state and command handlers there. Put sampling, filesystem work, and platform calls in the relevant service. Check the package version in `src/Iris.csproj` before consulting the restored CushtyUI package's README and `docs/cushtyui.md`.

## Build and verify

```powershell
dotnet build src\Iris.csproj
dotnet run --project tests\Iris.Checks.csproj
dotnet run --project src\Iris.csproj
```

- [Iris.Checks](tests/Iris.Checks.csproj) is a console regression runner. Use `dotnet run` to execute its assertions. Add focused checks in [tests/Program.cs](tests/Program.cs) when changing filters or storage behavior.
- For UI edits, run a headless check (`dotnet run --project src\Iris.csproj -- --headless -c "size 1280 780; advance 2; check; shot src/bin/iris-check.png; quit"`), inspect the screenshot, and exercise affected commands in the desktop app. The check covers the rendered state only. It shares `iris.ini` in the build output directory with runs from that folder — back up and restore it or preserve user preferences.
- For changes affecting native interop, dependencies, or trimming, verify a NativeAOT publish (`dotnet publish src\Iris.csproj -c Release -r win-x64` or `win-arm64`; see [Build & run](README.md#build--run)). A Release build alone does not run the native linker.

## Performance and correctness

- Keep first paint independent of process enumeration, GPU counter initialization, and disk scans. Start the process baseline in the background, defer GPU counters until a subsequent poll, and discover drives when Storage opens.
- Keep rendering cheap. Use the existing `At` schedules for active views and `Post` completion commands for background polls. Respect paused intervals and minimized windows. Use `.Snap()` on live polling visuals (gauges, plots, progress bars, table rows) so updates don't trigger display-rate spring bursts, and cache treemap layouts unless the active node or canvas size changes. Avoid overlapping samples and reuse the immutable published PID-to-name map for network data.
- On 64-bit Windows, prefer the single-syscall `NtQuerySystemInformation` path and single-pass `EnumWindows` + `IsHungAppWindow` check in `SystemSampler`, plus reused pinned buffers in `NetworkService`. Avoid per-process `MainWindowHandle` / `Responding` calls inside loops.
- Keep `IrisSettings.LoadFrom` / `SaveTo` usable by tests so `Iris.Checks` never touches `iris.ini` next to the executable.
- Reserve `Task.Run` for blocking or CPU-bound work. Bound parallel scans, propagate cancellation, join outstanding workers before disposing shared resources, and throttle progress updates.
- Preserve scan totals independently of treemap limits. Keep benchmark files temporary and clean them up on failure or cancellation.
- Keep native handles valid through in-flight calls. Guard platform-specific code and handle inaccessible processes, files, and drives. Prefer trim-safe APIs and avoid reflection-based serialization.
- Persist settings on explicit changes or coarse checkpoints. Keep the temporary-file replacement in `IrisSettings.Save` and avoid synchronous logging or settings writes in render and polling loops.
