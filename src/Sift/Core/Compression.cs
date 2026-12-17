using System.Diagnostics;
using System.IO.Compression;
using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace Sift.Core;

/// <summary>Logical size (what the files hold) and size on disk (what they take up) of a folder.</summary>
public readonly record struct DiskUsage(long Logical, long OnDisk, long Files, long NewestWriteTicks)
{
    public long Saved => Math.Max(0, Logical - OnDisk);
    public bool LooksCompressed => Logical > 0 && OnDisk < Logical * 0.85;
    public DateTime NewestWriteUtc => NewestWriteTicks > 0 ? new DateTime(NewestWriteTicks, DateTimeKind.Utc) : DateTime.MinValue;
}

public readonly record struct CompressOutcome(bool Ok, long Before, long After, string? Error)
{
    /// <summary>Space freed (negative when undoing compression takes space back).</summary>
    public long Freed => Before - After;
}

/// <summary>
/// Windows' own file compression (the same thing as <c>compact /EXE:LZX</c>): files stay where they are and
/// open as normal, they just take less space. Writing to a file stores it uncompressed again.
/// </summary>
public static class Compression
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);

    private static readonly EnumerationOptions Walk = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        // Don't skip reparse points here: compressed files can carry one. Junctions are kept out below.
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
        BufferSize = 64 * 1024,
    };

    private readonly record struct Entry(string Path, long Length, long Ticks);

    private static IEnumerable<Entry> Files(string dir) => new FileSystemEnumerable<Entry>(dir,
        (ref FileSystemEntry e) => new Entry(e.ToFullPath(), e.Length, e.LastWriteTimeUtc.UtcTicks), Walk)
    {
        ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory && !DiskScanner.IsCloudOnly(e.Attributes),
        ShouldRecursePredicate = (ref FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) == 0,
    };

    /// <summary>Space a single file takes on disk (follows Windows compression and sparse files).</summary>
    public static long OnDiskSize(string file, long fallback)
    {
        uint low = GetCompressedFileSizeW(@"\\?\" + file, out uint high);
        if (low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0) return fallback;
        return ((long)high << 32) | low;
    }

    /// <summary>Logical size and size on disk of everything below a folder. Doesn't follow junctions.</summary>
    public static DiskUsage Measure(string dir, CancellationToken ct = default)
    {
        long logical = 0, onDisk = 0, files = 0, newest = 0;
        try
        {
            if (!Directory.Exists(dir)) return default;
            foreach (var f in Files(dir))
            {
                if ((files & 511) == 0) ct.ThrowIfCancellationRequested();
                logical += f.Length;
                onDisk += f.Length == 0 ? 0 : OnDiskSize(f.Path, f.Length);
                files++;
                if (f.Ticks > newest) newest = f.Ticks;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* inaccessible: return what we have */ }
        return new DiskUsage(logical, onDisk, files, newest);
    }

    /// <summary>True when the folder is on a drive that supports Windows compression (NTFS).</summary>
    public static bool Supported(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            var d = new DriveInfo(root);
            return d.IsReady && d.DriveType == DriveType.Fixed && string.Equals(d.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static readonly HashSet<string> AlreadyPacked = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".gz", ".xz", ".zst", ".cab", ".msi", ".iso",
        ".mp4", ".mkv", ".webm", ".avi", ".mov", ".bik", ".bk2", ".usm",
        ".mp3", ".ogg", ".opus", ".flac", ".aac", ".m4a", ".wem",
        ".jpg", ".jpeg", ".png", ".webp", ".heic", ".avif",
    };

    /// <summary>
    /// Estimates how much smaller a folder gets. Reads a few slices of a sample of its files (picked by size, so the
    /// big files that matter most get sampled most) and compresses them in 32 KB blocks, the way Windows does.
    /// </summary>
    /// <returns>Estimated bytes on disk after compression.</returns>
    public static long EstimateCompressed(string dir, DiskUsage now, CancellationToken ct, int samples = 32)
    {
        if (now.Logical <= 0) return now.OnDisk;
        var all = Files(dir).Where(f => f.Length >= 4096).ToList();
        if (all.Count == 0) return now.OnDisk;
        long total = all.Sum(f => f.Length);

        // Evenly spaced points through the folder's bytes → the files they land in.
        var picks = new HashSet<int>();
        long step = Math.Max(1, total / samples), acc = 0, next = step / 2;
        for (int i = 0; i < all.Count && picks.Count < samples; i++)
        {
            acc += all[i].Length;
            while (acc > next && picks.Count < samples) { picks.Add(i); next += step; }
        }

        double raw = 0, packed = 0;
        var buf = new byte[32 * 1024];
        using var ms = new MemoryStream(40 * 1024);
        foreach (var i in picks)
        {
            ct.ThrowIfCancellationRequested();
            var f = all[i];
            double weight = f.Length;
            if (AlreadyPacked.Contains(Path.GetExtension(f.Path))) { raw += weight; packed += weight; continue; }
            try
            {
                using var fs = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
                long sRaw = 0, sPacked = 0;
                // Start, middle and end of the file, a few blocks each.
                foreach (var at in new[] { 0L, f.Length / 2, Math.Max(0, f.Length - 3 * buf.Length) })
                {
                    fs.Position = Math.Min(at, Math.Max(0, f.Length - 1));
                    for (int b = 0; b < 3; b++)
                    {
                        int n = fs.Read(buf, 0, buf.Length);
                        if (n <= 0) break;
                        ms.SetLength(0);
                        using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(buf, 0, n);
                        sRaw += n;
                        // A block that doesn't shrink is stored as it is; space is used in 4 KB clusters.
                        sPacked += Math.Min(n, (ms.Length + 4095) / 4096 * 4096);
                    }
                }
                if (sRaw == 0) continue;
                raw += weight;
                packed += weight * sPacked / sRaw;
            }
            catch { /* locked or unreadable: leave it out */ }
        }
        if (raw <= 0) return now.OnDisk;
        // LZX usually does a little better than Deflate; stay on the careful side and call it even.
        long after = (long)(now.Logical * (packed / raw));
        return Math.Min(now.OnDisk, after);
    }

    /// <summary>True when the folder can be written without administrator rights (decides whether to elevate).</summary>
    public static bool NeedsAdmin(string dir)
    {
        if (Native.IsElevated()) return false;
        try
        {
            var file = Files(dir).FirstOrDefault(f => f.Length > 0);
            if (file.Path is null) return false;
            using var fs = new FileStream(file.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (UnauthorizedAccessException) { return true; }
        catch { return false; } // in use etc.: not a permissions problem
    }

    /// <summary>Full paths of the programs running right now (those Sift is allowed to see).</summary>
    public static List<string> RunningPrograms()
    {
        var list = new List<string>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, p.Id);
                if (h == IntPtr.Zero) continue;
                try
                {
                    var sb = new System.Text.StringBuilder(1024);
                    int len = sb.Capacity;
                    if (QueryFullProcessImageNameW(h, 0, sb, ref len)) list.Add(sb.ToString(0, len));
                }
                finally { CloseHandle(h); }
            }
            catch { /* gone */ }
            finally { p.Dispose(); }
        }
        return list;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, System.Text.StringBuilder name, ref int size);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    /// <summary>Compresses (or uncompresses) everything in a folder with Windows' compact tool, then measures the result.</summary>
    public static async Task<CompressOutcome> RunAsync(string dir, bool compress, bool elevated)
    {
        if (!Directory.Exists(dir)) return new CompressOutcome(false, 0, 0, "Folder not found");
        if (!Supported(dir)) return new CompressOutcome(false, 0, 0, "Only NTFS drives support compression");
        var before = await Task.Run(() => Measure(dir));

        if (!compress)
        {
            // Uncompressing needs the room the files will take again.
            try
            {
                var d = new DriveInfo(Path.GetPathRoot(dir)!);
                long need = before.Saved + (64L << 20);
                if (d.AvailableFreeSpace < need)
                    return new CompressOutcome(false, before.OnDisk, before.OnDisk, $"Needs {Format.Bytes(need)} free to undo; {Format.Bytes(d.AvailableFreeSpace)} is free");
            }
            catch { /* carry on */ }
        }

        var compact = Path.Combine(Environment.SystemDirectory, "compact.exe");
        string q = dir.TrimEnd('\\');
        if (q.Length == 2) q += "\\";
        // /S:dir with the * pattern = every file below the folder; /A includes hidden and system files; /I keeps going past
        // files that are in use. /EXE compression doesn't mark folders, so new files aren't affected.
        // Uncompressing also undoes older NTFS ("blue folder") compression; both run in one go so Windows asks
        // for administrator permission at most once.
        var (exe, args) = compress
            ? (compact, $"/C /S:\"{q}\" /A /I /Q /EXE:LZX *")
            : (Path.Combine(Environment.SystemDirectory, "cmd.exe"),
               $"/d /s /c \"\"{compact}\" /U /S:\"{q}\" /A /I /Q /EXE * & \"{compact}\" /U /S:\"{q}\" /A /I /Q *\"");
        var (ok, msg) = await RecycleBin.RunCommandAsync(exe, args, elevated, TimeSpan.FromHours(6), anyExitCode: true);
        var after = await Task.Run(() => Measure(dir));
        if (!ok) return new CompressOutcome(false, before.OnDisk, after.OnDisk, msg);
        if (compress && after.OnDisk >= before.OnDisk)
            return new CompressOutcome(false, before.OnDisk, after.OnDisk, "Windows couldn't make it any smaller (files in use or already compressed)");
        return new CompressOutcome(true, before.OnDisk, after.OnDisk, null);
    }
}
