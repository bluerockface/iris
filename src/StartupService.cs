using Microsoft.Win32;
using System.Runtime.Versioning;

namespace Iris.Cushty;

public sealed class StartupItemRow
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string ApprovalName { get; init; } = "";
    public string Command { get; init; } = "";
    public string Location { get; init; } = "";
    public string Scope { get; init; } = "user";
    public string SourceKind { get; init; } = "registry";
    public bool Enabled { get; set; } = true;
    public bool ReadOnly { get; init; }
}

/// <summary>
/// Pure C# AOT-safe Windows Startup Apps reader/toggler matching Task Manager's StartupApproved convention.
/// </summary>
public sealed class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedRunPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ApprovedFolderPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

    public List<StartupItemRow> Items { get; } = [];

    public void Refresh()
    {
        Items.Clear();
        if (OperatingSystem.IsWindows())
        {
            CollectRegistry(Registry.CurrentUser, "user", "HKCU Run");
            CollectRegistry(Registry.LocalMachine, "system", "HKLM Run");
            CollectFolder(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "user", "Startup Folder", Registry.CurrentUser);
            CollectFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "system", "Common Startup", Registry.LocalMachine);
        }
        else if (OperatingSystem.IsMacOS())
        {
            CollectMacLaunchAgents(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents"),
                "user",
                "LaunchAgents");
            CollectMacLaunchAgents("/Library/LaunchAgents", "system", "System LaunchAgents");
        }

        Items.Sort(static (a, b) =>
        {
            int cmp = b.Enabled.CompareTo(a.Enabled);
            return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
    }

    private void CollectMacLaunchAgents(string folder, string scope, string location)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        try
        {
            foreach (string file in Directory.EnumerateFiles(folder, "*.plist"))
            {
                Items.Add(new StartupItemRow
                {
                    Id = $"launchagent|{scope}|{Path.GetFileName(file)}",
                    Name = Path.GetFileNameWithoutExtension(file),
                    Command = file,
                    Location = location,
                    Scope = scope,
                    SourceKind = "launchagent",
                    Enabled = true,
                    ReadOnly = true,
                });
            }
        }
        catch
        {
            // Ignore unreadable LaunchAgents directory.
        }
    }

    public static bool TrySetEnabled(StartupItemRow item, bool enabled, out string? error)
    {
        error = null;
        if (!OperatingSystem.IsWindows())
        {
            error = "Toggling startup items is supported on Windows only.";
            return false;
        }

        if (item.ReadOnly)
        {
            error = "Administrator privileges required for system-wide items.";
            return false;
        }

        try
        {
            RegistryKey hive = item.Scope == "system" ? Registry.LocalMachine : Registry.CurrentUser;
            string approvedPath = item.SourceKind == "folder" ? ApprovedFolderPath : ApprovedRunPath;
            using RegistryKey? key = hive.CreateSubKey(approvedPath, writable: true);
            if (key == null)
            {
                error = "Unable to open StartupApproved registry key.";
                return false;
            }

            string valueName = string.IsNullOrEmpty(item.ApprovalName) ? item.Name : item.ApprovalName;
            byte[]? existing = key.GetValue(valueName) as byte[];
            byte[] data = existing is { Length: >= 12 } ? (byte[])existing.Clone() : new byte[12];
            data[0] = enabled ? (byte)0x02 : (byte)0x03;
            key.SetValue(valueName, data, RegistryValueKind.Binary);
            item.Enabled = enabled;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private void CollectRegistry(RegistryKey hive, string scope, string location)
    {
        try
        {
            using RegistryKey? runKey = hive.OpenSubKey(RunKeyPath, writable: false);
            if (runKey == null)
            {
                return;
            }

            Dictionary<string, bool> disabledMap = ReadApprovedDisabledMap(hive, ApprovedRunPath);
            bool readOnly = scope == "system";

            foreach (string name in runKey.GetValueNames())
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                string cmd = runKey.GetValue(name)?.ToString()?.Trim() ?? "";
                if (cmd.Length == 0)
                {
                    continue;
                }

                bool enabled = !disabledMap.TryGetValue(name, out bool disabled) || !disabled;
                Items.Add(new StartupItemRow
                {
                    Id = $"registry|{scope}|{name}",
                    Name = name,
                    ApprovalName = name,
                    Command = cmd,
                    Location = location,
                    Scope = scope,
                    SourceKind = "registry",
                    Enabled = enabled,
                    ReadOnly = readOnly,
                });
            }
        }
        catch
        {
            // Ignore unreadable hive.
        }
    }

    [SupportedOSPlatform("windows")]
    private void CollectFolder(string folder, string scope, string location, RegistryKey hive)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            return;
        }

        try
        {
            Dictionary<string, bool> disabledMap = ReadApprovedDisabledMap(hive, ApprovedFolderPath);
            bool readOnly = scope == "system";

            foreach (string file in Directory.EnumerateFiles(folder))
            {
                string name = Path.GetFileName(file);
                if (string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool enabled = !disabledMap.TryGetValue(name, out bool disabled) || !disabled;
                Items.Add(new StartupItemRow
                {
                    Id = $"folder|{scope}|{name}",
                    Name = Path.GetFileNameWithoutExtension(name),
                    ApprovalName = name,
                    Command = file,
                    Location = location,
                    Scope = scope,
                    SourceKind = "folder",
                    Enabled = enabled,
                    ReadOnly = readOnly,
                });
            }
        }
        catch
        {
            // Ignore unreadable folder.
        }
    }

    [SupportedOSPlatform("windows")]
    private static Dictionary<string, bool> ReadApprovedDisabledMap(RegistryKey hive, string subKeyPath)
    {
        var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using RegistryKey? key = hive.OpenSubKey(subKeyPath, writable: false);
            if (key == null)
            {
                return map;
            }

            foreach (string name in key.GetValueNames())
            {
                if (key.GetValue(name) is byte[] bytes && bytes.Length > 0)
                {
                    // Even bytes (e.g. 0x02) = enabled; odd bytes (e.g. 0x03) = disabled.
                    map[name] = (bytes[0] & 1) == 1;
                }
            }
        }
        catch
        {
            // Ignore.
        }

        return map;
    }
}
