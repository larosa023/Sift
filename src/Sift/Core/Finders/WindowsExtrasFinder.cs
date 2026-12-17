using System.Text.RegularExpressions;

namespace Sift.Core.Finders;

/// <summary>
/// Big Windows files that don't show up as "junk" anywhere else: the hibernation file, a previous Windows
/// installation and upgrade leftovers, and crash memory dumps. Each one is removed the way Windows expects.
/// </summary>
public sealed class WindowsExtrasFinder : ICleanupFinder
{
    public string Id => "windows";
    public string Title => "Windows extras";
    public string Description => "The hibernation file, old versions of Windows components (WinSxS), older System Restore points, a previous Windows installation, upgrade leftovers and crash memory dumps. Each is removed the way Windows expects — with Windows' own tools, through its Storage settings, or by deleting dumps. Your newest restore point is always kept.";
    public string Glyph => "\uE770";
    public bool Grouped => false;
    public bool NeedsScan => false;

    public Task<IReadOnlyList<CleanupItem>> FindAsync(FinderContext ctx, CancellationToken ct) => Task.Run<IReadOnlyList<CleanupItem>>(() =>
    {
        var result = new List<CleanupItem>();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var sysRoot = Path.GetPathRoot(windows) ?? "C:\\";
        bool admin = Native.IsElevated();
        string needsAdmin = admin ? "" : " · asks for administrator";

        // ---- Hibernation file: 40% of RAM by default.
        ctx.Status?.Report("Checking the hibernation file…");
        long hiber = RootFileSize(sysRoot, "hiberfil.sys");
        if (hiber > 256L << 20)
        {
            result.Add(new CleanupItem
            {
                Path = Path.Combine(sysRoot, "hiberfil.sys"),
                Title = "Hibernation file",
                Detail = "Turns off hibernation and Fast Startup; sleep still works" + needsAdmin,
                Size = hiber,
                Risk = Risk.Review,
                Action = ItemAction.RunCommand,
                Command = "powercfg.exe",
                CommandArgs = "/hibernate off",
                CommandElevated = true,
                CommandFrees = Path.Combine(sysRoot, "hiberfil.sys"),
                UninstallLabel = "Turn off hibernation",
                Source = "Windows",
                Glyph = "\uE708",
            });
        }

        // ---- Component store (WinSxS): Windows' own cleanup removes old versions of updated components.
        ct.ThrowIfCancellationRequested();
        var winsxs = Path.Combine(windows, "WinSxS");
        if (Directory.Exists(winsxs))
        {
            result.Add(new CleanupItem
            {
                Path = winsxs,
                Title = "Old Windows component versions (WinSxS)",
                Detail = "Windows' own cleanup of components replaced by updates; often several GB. Takes a few minutes" + needsAdmin,
                SizeUnknown = true,
                Risk = Risk.Review,
                Action = ItemAction.RunCommand,
                Command = Path.Combine(Environment.SystemDirectory, "Dism.exe"),
                CommandArgs = "/Online /Cleanup-Image /StartComponentCleanup /Quiet /NoRestart",
                CommandElevated = true,
                CommandTimeoutMinutes = 90,
                UninstallLabel = "Clean up Windows components",
                ConfirmNote = "Windows will remove old versions of its components that updates have replaced (it runs DISM's component cleanup). Updates you already have stay installed, and it can take 5–20 minutes. Sift shows what was freed when it's done.",
                Source = "Windows",
                Glyph = "\uE74C",
            });
        }

        // ---- System Restore points.
        ctx.Status?.Report("Checking System Restore points…");
        var restore = RestorePoints(sysRoot, admin, ct);
        if (restore is not null) result.Add(restore);

        // ---- A previous Windows installation and upgrade leftovers: Windows removes these itself.
        ctx.Status?.Report("Checking for old Windows installations…");
        var leftovers = new[] { "Windows.old", "$WINDOWS.~BT", "$Windows.~WS", "$GetCurrent", "ESD" }
            .Select(n => Path.Combine(sysRoot, n))
            .Where(Directory.Exists)
            .ToList();
        foreach (var dir in leftovers)
        {
            ct.ThrowIfCancellationRequested();
            var m = FsUtil.Measure(dir, ct);
            if (m.Size < 64L << 20) continue;
            bool old = Path.GetFileName(dir).Equals("Windows.old", StringComparison.OrdinalIgnoreCase);
            result.Add(new CleanupItem
            {
                Path = dir,
                Title = old ? "Previous Windows installation" : $"Windows upgrade files ({Path.GetFileName(dir)})",
                Detail = old
                    ? "Lets you roll back a Windows upgrade. Remove it in Storage › Temporary files › Previous Windows installation(s)"
                    : "Left over from a Windows upgrade. Remove it in Storage › Temporary files",
                Size = m.Size,
                LastUsedUtc = m.NewestWriteUtc,
                LastUsedLabel = "Last changed",
                Risk = Risk.Review,
                Action = ItemAction.Uninstall,
                UninstallUri = "ms-settings:storagesense",
                UninstallLabel = "Open Storage settings",
                Source = "Windows",
                Glyph = "\uE770",
            });
        }

        // ---- Crash memory dumps (only useful to whoever is debugging the crash).
        ctx.Status?.Report("Checking for crash dumps…");
        var fullDump = Path.Combine(windows, "MEMORY.DMP");
        try
        {
            if (File.Exists(fullDump))
            {
                var fi = new FileInfo(fullDump);
                result.Add(new CleanupItem
                {
                    Path = fullDump,
                    Title = "Full crash dump (MEMORY.DMP)",
                    Detail = "Written when Windows crashed (blue screen)" + needsAdmin,
                    Size = fi.Length,
                    LastUsedUtc = fi.LastWriteTimeUtc,
                    LastUsedLabel = "Written",
                    Risk = Risk.Safe,
                    Suggested = admin,
                    Source = "Windows",
                    Glyph = "\uE7BA",
                });
            }
        }
        catch { /* access denied without admin */ }
        foreach (var (folder, title) in new[] { (Path.Combine(windows, "Minidump"), "Small crash dumps"), (Path.Combine(windows, "LiveKernelReports"), "Driver crash reports") })
        {
            if (!Directory.Exists(folder)) continue;
            var m = FsUtil.Measure(folder, ct);
            if (m.Size < 16L << 20) continue;
            result.Add(new CleanupItem
            {
                Path = folder,
                Title = title,
                Detail = "Diagnostic dumps from past crashes" + needsAdmin,
                Size = m.Size,
                LastUsedUtc = m.NewestWriteUtc,
                LastUsedLabel = "Last written",
                Risk = Risk.Safe,
                Action = ItemAction.DeleteContents,
                Suggested = admin,
                Source = "Windows",
                Glyph = "\uE7BA",
            });
        }

        return result.OrderByDescending(r => r.Size).ToList();
    }, ct);

    private sealed record Shadow(string Id, DateTime? Created);

    /// <summary>
    /// Restore points (Volume Shadow Copies) on the Windows drive. With administrator rights Sift reads how many there
    /// are and how much space they use, and offers to delete all but the newest. Without them it can only point to
    /// System Protection.
    /// </summary>
    private static CleanupItem? RestorePoints(string sysRoot, bool admin, CancellationToken ct)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore");
            if (k?.GetValue("DisableSR") is int off && off == 1) return null;
        }
        catch { /* can't tell: carry on */ }

        var drive = sysRoot.TrimEnd('\\'); // "C:"
        var svi = Path.Combine(sysRoot, "System Volume Information");
        if (!admin)
        {
            return new CleanupItem
            {
                Path = svi,
                Title = "System Restore points",
                Detail = "Run Sift as administrator to see how much space they use. System Protection lets you limit it",
                SizeUnknown = true,
                Risk = Risk.Review,
                Action = ItemAction.Uninstall,
                UninstallUri = "SystemPropertiesProtection.exe",
                UninstallLabel = "Open System Protection",
                Source = "Windows",
                Glyph = "\uE777",
            };
        }

        var vss = Path.Combine(Environment.SystemDirectory, "vssadmin.exe");
        var list = Capture(vss, "list shadows", ct);
        if (list is null) return null;
        var shadows = new List<Shadow>();
        // Each shadow copy is a block; keep those of the Windows drive. Parsing goes by the GUIDs and the "(C:)" marker,
        // which read the same in every language.
        foreach (var block in Regex.Split(list, @"\r?\n\s*\r?\n(?=[^\r\n]*\{[0-9a-fA-F-]{36}\})"))
        {
            var ids = Regex.Matches(block, @"\{[0-9a-fA-F-]{36}\}").Select(m => m.Value).ToList();
            if (ids.Count == 0 || !block.Contains($"({drive})", StringComparison.OrdinalIgnoreCase)) continue;
            // Lines: set ID, then shadow copy ID; the shadow copy's own ID is the second GUID in the block.
            var id = ids.Count >= 2 ? ids[1] : ids[0];
            DateTime? when = null;
            foreach (Match m in Regex.Matches(block, @"\d{1,4}[./-]\d{1,2}[./-]\d{1,4}[^\r\n]*"))
                if (DateTime.TryParse(m.Value.Trim(), out var t)) { when = t; break; }
            if (!shadows.Any(x => x.Id == id)) shadows.Add(new Shadow(id, when));
        }
        if (shadows.Count < 2) return null; // the newest is always kept

        // vssadmin lists them oldest first; when every date was read, go by the dates.
        var ordered = shadows.All(x => x.Created is not null) ? shadows.OrderBy(x => x.Created).ToList() : shadows;
        var newest = ordered[^1];
        var older = ordered.Take(ordered.Count - 1).ToList();

        long used = 0;
        var storage = Capture(vss, $"list shadowstorage /for={drive}", ct);
        if (storage is not null)
        {
            // "Used Shadow Copy Storage space: 12.3 GB (5%)" is the first size in the block.
            var m = Regex.Match(storage, @"([\d.,]+)\s*(KB|MB|GB|TB|B)\b");
            if (m.Success) used = ParseSize(m.Groups[1].Value, m.Groups[2].Value);
        }
        // The space belongs to the restore points together; the older ones hold most of it.
        long estimate = used * older.Count / ordered.Count;

        var cmd = string.Join(" & ", older.Select(o => $"\"{vss}\" delete shadows /shadow={o.Id} /quiet"));
        string newestText = newest.Created is { } nc ? $" from {nc:d}" : "";
        return new CleanupItem
        {
            Path = svi,
            Title = $"Older System Restore points ({older.Count} of {ordered.Count})",
            Detail = $"Keeps your newest restore point{newestText}. All restore points use {Format.Bytes(used)}",
            Size = estimate,
            SizeUnknown = used == 0,
            LastUsedUtc = newest.Created?.ToUniversalTime() ?? DateTime.MinValue,
            LastUsedLabel = "Newest kept",
            Risk = Risk.Review,
            Action = ItemAction.RunCommand,
            Command = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            CommandArgs = $"/d /s /c \"{cmd}\"",
            CommandElevated = true,
            CommandTimeoutMinutes = 15,
            UninstallLabel = "Delete older restore points",
            ConfirmNote = $"Deleting {older.Count} older System Restore point{(older.Count == 1 ? "" : "s")} frees about {Format.Bytes(estimate)}. Your newest restore point{newestText} is kept, so you can still go back to it.",
            Source = "Windows",
            Glyph = "\uE777",
        };
    }

    private static long ParseSize(string number, string unit)
    {
        // "1,234.5" or "1.234,5" or "12,3": the last separator is the decimal one when two digits or fewer follow… mostly.
        var n = number;
        int lastDot = n.LastIndexOf('.'), lastComma = n.LastIndexOf(',');
        int dec = Math.Max(lastDot, lastComma);
        if (dec >= 0 && n.Length - dec - 1 <= 2)
            n = n[..dec].Replace(".", "").Replace(",", "") + "." + n[(dec + 1)..];
        else n = n.Replace(".", "").Replace(",", "");
        if (!double.TryParse(n, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)) return 0;
        double mult = unit.ToUpperInvariant() switch { "KB" => 1L << 10, "MB" => 1L << 20, "GB" => 1L << 30, "TB" => 1L << 40, _ => 1 };
        return (long)(v * mult);
    }

    /// <summary>Runs a quick Windows tool and returns what it printed, or null.</summary>
    private static string? Capture(string exe, string args, CancellationToken ct)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEndAsync(ct);
            if (!p.WaitForExit(30_000)) { try { p.Kill(); } catch { } return null; }
            return output.Result;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    /// <summary>Size of a protected file in a drive root, read from the folder listing (opening it would fail).</summary>
    private static long RootFileSize(string root, string name)
    {
        try
        {
            var fi = new DirectoryInfo(root).EnumerateFiles(name, new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true }).FirstOrDefault();
            return fi?.Length ?? 0;
        }
        catch { return 0; }
    }
}
