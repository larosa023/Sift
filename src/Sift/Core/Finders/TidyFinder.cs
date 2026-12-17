namespace Sift.Core.Finders;

/// <summary>
/// Empty folders and shortcuts whose target is gone. Neither frees much space, but both clutter the places you look.
/// Only your own folders are checked (your user folder, minus AppData, and the scanned folder), never Windows, program
/// folders or ProgramData, where empty folders are normal and expected.
/// </summary>
public sealed class TidyFinder : ICleanupFinder
{
    public string Id => "tidy";
    public string Title => "Empty folders & broken shortcuts";
    public string Description => "Folders with nothing in them and shortcuts that point to something that no longer exists. Only your own folders are checked — Windows, program folders and AppData are left alone because empty folders there are normal. Shortcuts to network or removable drives are skipped, since those may just be disconnected.";
    public string Glyph => "\uE8B7";
    public bool Grouped => true;
    public bool NeedsScan => false;

    private const int MaxDepth = 24;
    private static List<string>? _system;

    public Task<IReadOnlyList<CleanupItem>> FindAsync(FinderContext ctx, CancellationToken ct) => FileDeleter.RunSta<IReadOnlyList<CleanupItem>>(() =>
    {
        var result = new List<CleanupItem>();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cutoff = DateTime.UtcNow.AddDays(-Math.Max(0, ctx.Settings.EmptyFolderMinAgeDays));
        var keep = ProtectedFolders(profile);
        _system = SystemFolders().ToList();

        var roots = new List<string>();
        if (Directory.Exists(profile)) roots.Add(profile);
        var scanned = ctx.Scan?.Root.FullPath;
        if (!string.IsNullOrEmpty(scanned) && Directory.Exists(scanned) && !IsSystemPlace(scanned, keep)
            && !roots.Any(r => FsUtil.IsUnder(scanned, r)))
        {
            roots.RemoveAll(r => FsUtil.IsUnder(r, scanned));
            roots.Add(scanned);
        }

        var shortcuts = new List<string>();
        foreach (var root in roots)
        {
            ctx.Status?.Report($"Looking for empty folders in {root}…");
            Walk(root, 0, isRoot: true, keep, cutoff, result, shortcuts, ct);
        }

        // Shortcuts in the places Windows shows them, which the walk above doesn't reach.
        ctx.Status?.Report("Checking shortcuts…");
        foreach (var place in ShortcutPlaces())
            foreach (var f in SafeFilesDeep(place, ct))
                if (f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) shortcuts.Add(f);

        bool admin = Native.IsElevated();
        var commonRoots = CommonShortcutRoots();
        dynamic? shell = null;
        try { shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!); } catch { }
        if (shell is not null)
        {
            foreach (var lnk in shortcuts.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                var target = Target(shell, lnk);
                if (target is null || !IsCheckable(target)) continue;
                if (File.Exists(target) || Directory.Exists(target)) continue;
                bool common = commonRoots.Any(r => FsUtil.IsUnder(lnk, r));
                DateTime written = DateTime.MinValue;
                try { written = File.GetLastWriteTimeUtc(lnk); } catch { }
                result.Add(new CleanupItem
                {
                    Path = lnk,
                    Title = Path.GetFileNameWithoutExtension(lnk),
                    Detail = $"Points to {target}, which is gone" + (common && !admin ? " · for all users, asks for administrator" : ""),
                    Size = SafeLength(lnk),
                    LastUsedUtc = written,
                    LastUsedLabel = "Made",
                    Risk = Risk.Safe,
                    Suggested = !common || admin,
                    Group = "Broken shortcuts",
                    Source = "Shortcut",
                    Glyph = "\uE71B",
                });
            }
            try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); } catch { }
        }

        return result
            .OrderBy(r => r.Group == "Broken shortcuts" ? 0 : 1)
            .ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    });

    /// <summary>
    /// Walks one folder. Returns true when it holds no files at all (only empty folders, or nothing). The top-most such
    /// folder is reported, and its empty children are not reported again.
    /// </summary>
    private static bool Walk(string dir, int depth, bool isRoot, HashSet<string> keep, DateTime cutoff,
                             List<CleanupItem> result, List<string> shortcuts, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > MaxDepth) return false;

        bool empty = true;
        var emptyChildren = new List<string>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                empty = false;
                if (f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) shortcuts.Add(f);
            }
        }
        catch { return false; } // can't read it: don't call it empty

        IEnumerable<string> subs;
        try { subs = Directory.EnumerateDirectories(dir).ToList(); }
        catch { return false; }

        foreach (var sub in subs)
        {
            if (SkipFolder(sub, keep)) { empty = false; continue; }
            if (Walk(sub, depth + 1, isRoot: false, keep, cutoff, result, shortcuts, ct)) emptyChildren.Add(sub);
            else empty = false;
        }

        // The whole folder is empty: let the caller report it (unless it is a root, a known folder or too new).
        if (empty && !isRoot && !keep.Contains(Norm(dir)) && OldEnough(dir, cutoff)) return true;

        // Otherwise report the empty sub-folders here.
        foreach (var sub in emptyChildren) result.Add(EmptyItem(sub));
        return false;
    }

    private static CleanupItem EmptyItem(string dir)
    {
        DateTime when = DateTime.MinValue;
        try { when = Directory.GetLastWriteTimeUtc(dir); } catch { }
        int nested = 0;
        try { nested = Directory.EnumerateDirectories(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Count(); } catch { }
        return new CleanupItem
        {
            Path = dir,
            Title = Path.GetFileName(dir),
            Detail = nested == 0 ? $"Empty folder in {Path.GetDirectoryName(dir)}" : $"Holds only {nested} empty folder{(nested == 1 ? "" : "s")} · in {Path.GetDirectoryName(dir)}",
            Size = 0,
            LastUsedUtc = when,
            LastUsedLabel = "Last changed",
            Risk = Risk.Review,
            Suggested = false,
            Group = "Empty folders",
            Source = "Folder",
            Glyph = "\uE8B7",
        };
    }

    private static bool OldEnough(string dir, DateTime cutoff)
    {
        try
        {
            if (Directory.GetCreationTimeUtc(dir) > cutoff) return false;
            if (Directory.GetLastWriteTimeUtc(dir) > cutoff) return false;
            foreach (var d in Directory.EnumerateDirectories(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                if (Directory.GetLastWriteTimeUtc(d) > cutoff || Directory.GetCreationTimeUtc(d) > cutoff) return false;
            return true;
        }
        catch { return false; }
    }

    private static bool SkipFolder(string dir, HashSet<string> keep)
    {
        var name = Path.GetFileName(dir);
        if (name.StartsWith('.') || name.StartsWith('$')) return true;
        if (name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Equals("AppData", StringComparison.OrdinalIgnoreCase)) return true;
        if (IsSystemPlace(dir, keep)) return true;
        try
        {
            var a = File.GetAttributes(dir);
            if ((a & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0) return true;
            if (DiskScanner.IsCloudOnly(a)) return true;
        }
        catch { return true; }
        return false;
    }

    /// <summary>Windows, program folders and other places where empty folders are expected.</summary>
    private static bool IsSystemPlace(string path, HashSet<string> keep)
    {
        foreach (var sys in _system ?? SystemFolders())
            if (FsUtil.IsUnder(path, sys)) return true;
        var root = Path.GetPathRoot(path);
        if (root is not null)
        {
            foreach (var n in new[] { "$Recycle.Bin", "System Volume Information", "Recovery", "PerfLogs", "Config.Msi", "MSOCache", "Intel", "AMD", "NVIDIA", "OneDriveTemp", "inetpub", "XboxGames", "SteamLibrary" })
                if (FsUtil.IsUnder(path, Path.Combine(root, n))) return true;
        }
        // Other people's user folders, and every AppData.
        var users = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (users is not null && FsUtil.IsUnder(path, users) && !FsUtil.IsUnder(path, profile)) return true;
        if (path.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase) || path.EndsWith(@"\AppData", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static IEnumerable<string> SystemFolders()
    {
        foreach (var f in new[]
                 {
                     Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                     Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
                 })
        {
            var p = Environment.GetFolderPath(f);
            if (!string.IsNullOrEmpty(p)) yield return p;
        }
        // Game libraries: an empty folder in a game's install is the game's business.
        IEnumerable<(string Name, string Dir, string Source)> games;
        try { games = GameFinder.InstalledGameFolders(); } catch { games = Array.Empty<(string, string, string)>(); }
        foreach (var g in games) yield return g.Dir;
    }

    /// <summary>Your known folders (Documents, Pictures, …) are never offered even when empty.</summary>
    private static HashSet<string> ProtectedFolders(string profile)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Norm(profile) };
        foreach (var f in Enum.GetValues<Environment.SpecialFolder>())
        {
            try
            {
                var p = Environment.GetFolderPath(f);
                if (!string.IsNullOrEmpty(p)) set.Add(Norm(p));
            }
            catch { }
        }
        var dl = Native.KnownFolder(Native.FolderDownloads);
        if (dl is not null) set.Add(Norm(dl));
        foreach (var n in new[] { "Contacts", "Downloads", "Favorites", "Links", "Saved Games", "Searches", "3D Objects", "OneDrive" })
            set.Add(Norm(Path.Combine(profile, n)));
        return set;
    }

    private static string Norm(string p) => p.TrimEnd('\\', '/');

    private static IEnumerable<string> ShortcutPlaces()
    {
        var places = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Internet Explorer\Quick Launch"),
        };
        return places.Where(p => !string.IsNullOrEmpty(p) && Directory.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static List<string> CommonShortcutRoots() => new[]
    {
        Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
    }.Where(p => !string.IsNullOrEmpty(p)).ToList();

    private static IEnumerable<string> SafeFilesDeep(string root, CancellationToken ct)
    {
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                MaxRecursionDepth = 8,
            }).ToList();
        }
        catch { yield break; }
        foreach (var f in files) { ct.ThrowIfCancellationRequested(); yield return f; }
    }

    private static string? Target(dynamic shell, string lnk)
    {
        try
        {
            dynamic sc = shell.CreateShortcut(lnk);
            string? t = sc.TargetPath as string;
            try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(sc); } catch { }
            return string.IsNullOrWhiteSpace(t) ? null : Environment.ExpandEnvironmentVariables(t);
        }
        catch { return null; }
    }

    /// <summary>
    /// Only targets on a fixed, ready drive can be judged missing. Network, removable and cloud targets may just be
    /// away right now; Windows Installer "advertised" shortcuts point into the Installer cache.
    /// </summary>
    private static bool IsCheckable(string target)
    {
        if (target.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        if (!Path.IsPathFullyQualified(target)) return false;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (FsUtil.IsUnder(target, Path.Combine(windows, "Installer"))) return false;
        try
        {
            var root = Path.GetPathRoot(target);
            if (root is null) return false;
            var d = new DriveInfo(root);
            return d.DriveType == DriveType.Fixed && d.IsReady;
        }
        catch { return false; }
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }
}
