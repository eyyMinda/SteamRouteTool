using Microsoft.Win32;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace SteamRouteTool.Services;

public static class DotaInstall
{
    public static string? Validate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.GetFileName(path), "dota2.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            return null;
        return Path.GetFullPath(path);
    }

    public static string? Find()
    {
        try
        {
            using RegistryKey? user = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            using RegistryKey? machine = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
            foreach (string root in new[] { user?.GetValue("SteamPath") as string, machine?.GetValue("InstallPath") as string }
                .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            {
                HashSet<string> libraries = new(StringComparer.OrdinalIgnoreCase) { root };
                string vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                {
                    foreach (Match match in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                        libraries.Add(match.Groups[1].Value.Replace(@"\\", @"\"));
                }
                foreach (string library in libraries)
                {
                    string steamApps = Path.Combine(library, "steamapps");
                    string manifest = Path.Combine(steamApps, "appmanifest_570.acf");
                    if (!File.Exists(manifest)) { continue; }
                    Match match = Regex.Match(File.ReadAllText(manifest), "\"installdir\"\\s+\"([^\"]+)\"");
                    if (!match.Success) { continue; }
                    string? exe = Validate(Path.Combine(steamApps, "common", match.Groups[1].Value, "game", "bin", "win64", "dota2.exe"));
                    if (exe != null) { return exe; }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return null;
    }

    public static bool IsRunning(string executable)
    {
        bool found = false;
        foreach (Process process in Process.GetProcessesByName("dota2"))
        {
            using (process)
            {
                try { found |= string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            }
        }
        return found;
    }
}
