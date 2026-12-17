namespace Sift.Core.Finders;

/// <summary>
/// Big game and app folders that Windows' built-in compression would shrink, without deleting anything.
/// Folders that are already compressed are listed too, so compression can be undone.
/// </summary>
public sealed class CompressFinder : ICleanupFinder
{
    public string Id => "compress";
    public string Title => "Compress big folders";
    public string Description => "Shrinks installed games and big apps with Windows' own compression instead of deleting them. Everything stays installed and opens as normal, and you can undo it any time. Games often get 20–40% smaller; videos and already-packed files don't shrink, so the sizes here are estimates. When a game updates, the files it changes are stored uncompressed again, so it's worth running this again now and then.";
    public string Glyph => "\uE7B8";
    public bool Grouped => true;
    public bool NeedsScan => false;

    /// <summary>Only worth listing when compressing would free at least this much.</summary>
    public const long MinSaving = 256L << 20;
    /// <summary>App folders smaller than this aren't considered.</summary>
    public const long MinAppFolder = 1L << 30;

    public Task<IReadOnlyList<CleanupItem>> FindAsync(FinderContext ctx, CancellationToken ct) => Task.Run<IReadOnlyList<CleanupItem>>(() =>
    {
        var result = new List<CleanupItem>();
        ctx.Status?.Report("Finding installed games…");
        var candidates = GameFinder.InstalledGameFolders()
            .Select(g => (g.Name, g.Dir, g.Source, IsGame: true))
            .ToList();
        var games = candidates.Select(c => c.Dir).ToList();

        // Big app folders, skipping Windows' own and anything that holds a game library (like Steam itself).
        ctx.Status?.Report("Looking through program folders…");
        var appRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
        }.Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase);
        var apps = new List<(string Name, string Dir, long Size)>();
        foreach (var root in appRoots)
        {
            foreach (var dir in FsUtil.SafeDirectories(root))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(dir);
                if (SkipApp(name)) continue;
                if (games.Any(g => FsUtil.IsUnder(g, dir) || FsUtil.IsUnder(dir, g))) continue;
                ctx.Status?.Report($"Measuring {name}…");
                var m = FsUtil.Measure(dir, ct);
                if (m.Size >= MinAppFolder) apps.Add((name, dir, m.Size));
            }
        }
        // The biggest ones are where the space is; measuring every file's size on disk takes a moment each.
        candidates.AddRange(apps.OrderByDescending(a => a.Size).Take(20).Select(a => (a.Name, a.Dir, Source: "App", IsGame: false)));

        ctx.Status?.Report("Checking what's running…");
        var running = Compression.RunningPrograms();

        // Measuring every file of a huge app folder takes a while; don't let one slow drive hold the check up forever.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var c in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!c.IsGame && clock.Elapsed > TimeSpan.FromSeconds(90)) break;
            if (!Compression.Supported(c.Dir)) continue;
            ctx.Status?.Report($"Estimating {c.Name}…");
            var now = Compression.Measure(c.Dir, ct);
            if (now.Logical < MinSaving) continue;
            bool needsAdmin = Compression.NeedsAdmin(c.Dir);
            string admin = needsAdmin ? " · asks for administrator" : "";
            string source = c.Source == "App" ? "App" : c.Source;

            if (now.LooksCompressed && now.Saved >= MinSaving)
            {
                result.Add(new CleanupItem
                {
                    Path = c.Dir,
                    Title = $"{c.Name} (compressed)",
                    Detail = $"Already saving {Format.Bytes(now.Saved)}. Undoing it takes that space back" + admin,
                    Size = 0,
                    LastUsedUtc = now.NewestWriteUtc,
                    LastUsedLabel = "Last changed",
                    Risk = Risk.Review,
                    Action = ItemAction.Decompress,
                    UninstallLabel = "Undo compression",
                    CommandElevated = needsAdmin,
                    ConfirmNote = $"Undoing compression on {c.Name} will use {Format.Bytes(now.Saved)} more space.",
                    Source = source,
                    Group = "Already compressed",
                    Glyph = "\uE7B8",
                });
                continue;
            }

            long after = Compression.EstimateCompressed(c.Dir, now, ct);
            long saving = now.OnDisk - after;
            if (saving < MinSaving || saving < now.OnDisk / 10) continue;

            bool isRunning = running.Any(p => FsUtil.IsUnder(p, c.Dir));
            result.Add(new CleanupItem
            {
                Path = c.Dir,
                Title = c.Name,
                Detail = (isRunning ? "Running now — close it first, or files in use are skipped · " : "") +
                         $"{(c.IsGame ? source : "App")} · {Format.Bytes(now.OnDisk)} now, about {Format.Bytes(after)} compressed" + admin,
                Size = saving,
                LastUsedUtc = now.NewestWriteUtc,
                LastUsedLabel = "Last changed",
                Risk = Risk.Safe,
                Action = ItemAction.Compress,
                UninstallLabel = "Compress",
                CommandElevated = needsAdmin,
                Source = source,
                Group = c.IsGame ? "Games" : "Apps",
                Glyph = c.IsGame ? "\uE7FC" : "\uE8B7",
            });
        }

        int Order(CleanupItem i) => i.Group switch { "Games" => 0, "Apps" => 1, _ => 2 };
        return result.OrderBy(Order).ThenByDescending(r => r.Size).ToList();
    }, ct);

    private static readonly string[] SkippedApps =
    {
        "WindowsApps", "Windows Defender", "Windows Defender Advanced Threat Protection", "Windows Mail", "Windows Media Player",
        "Windows NT", "Windows Photo Viewer", "Windows Portable Devices", "Windows Security", "Windows Sidebar", "WindowsPowerShell",
        "Common Files", "ModifiableWindowsApps", "Microsoft Update Health Tools", "Internet Explorer", "Reference Assemblies",
        "dotnet", "Windows Kits",
    };

    private static bool SkipApp(string name) =>
        SkippedApps.Any(s => string.Equals(s, name, StringComparison.OrdinalIgnoreCase));
}
