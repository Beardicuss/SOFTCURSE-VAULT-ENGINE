using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SoftcurseVaultCleaner
{
    // ══════════════════════════════════════════════════════════════════════════
    //  SIZE FORMATTER
    // ══════════════════════════════════════════════════════════════════════════

    public static class SizeFormatter
    {
        public static string Format(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = bytes; int idx = 0;
            while (value >= 1024 && idx < units.Length - 1) { value /= 1024; idx++; }
            return $"{value:F1} {units[idx]}";
        }
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  SELECTABLE BASE
    // ══════════════════════════════════════════════════════════════════════════

    public abstract class SelectableItem : INotifyPropertyChanged
    {
        private bool _isChecked;
        public bool IsChecked
        {
            get => _isChecked;
            set { if (_isChecked != value) { _isChecked = value; OnPC(nameof(IsChecked)); } }
        }
        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPC(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  MODELS
    // ══════════════════════════════════════════════════════════════════════════

    public class FolderSizeResult
    {
        public string Name     { get; set; }
        public string FullPath { get; set; }
        public long   Size     { get; set; }
        public string SizeStr  => SizeFormatter.Format(Size);
        public string PctStr   { get; set; }
        public string TileHint => $"{FullPath}\n{SizeStr} allocated\n{Note}";
        public string Note     { get; set; }
    }

    public class JunkTarget : SelectableItem
    {
        public string CatalogId { get; set; }
        public string Label    { get; set; }
        public string FullPath { get; set; }
        public long   Size     { get; set; }
        public string SizeStr  => SizeFormatter.Format(Size);
        public bool   Safe     { get; set; }
        public string SafeStr  => Safe ? "Recommended" : "Review";
        public string Category { get; set; }
        public string Note     { get; set; }
        public bool   IsFile   { get; set; }
        public CleanupPrivilege RequiredPrivilege { get; set; } = CleanupPrivilege.StandardUser;
    }

    public class LargeFileResult : SelectableItem
    {
        public string Path   { get; set; }
        public long   Size   { get; set; }
        public string SizeStr => SizeFormatter.Format(Size);
        public string Ext    { get; set; }
        public string Folder { get; set; }
    }

    public class DupeRow : SelectableItem
    {
        public int    GroupId    { get; set; }
        public bool   IsHeader   { get; set; }
        public bool   IsDupe     { get; set; }
        public string FilePath   { get; set; }
        public long   FileSize   { get; set; }
        public string SizeStr    => SizeFormatter.Format(FileSize);
        public string Hash       { get; set; }
        public string WastedInfo { get; set; }
        public string GroupLabel => IsHeader ? $"#{GroupId}" : "  ↳";
    }

    public class ProgramEntry
    {
        public string Name     { get; set; }
        public string FullPath { get; set; }
        public long   Size     { get; set; }
        public string SizeStr  => SizeFormatter.Format(Size);
    }

    public class DuplicateGroup
    {
        public int    GroupId  { get; set; }
        public string Hash     { get; set; }
        public long   FileSize { get; set; }
        public List<string> Files { get; set; } = new List<string>();
        public long   WastedSize => FileSize * (Files.Count - 1);
        public string WastedStr  => SizeFormatter.Format(WastedSize);
    }

    public class DiskAnalysisResult
    {
        public List<FolderSizeResult> TopFolders  { get; set; } = new List<FolderSizeResult>();
        public List<JunkTarget>       JunkTargets { get; set; } = new List<JunkTarget>();
        public List<LargeFileResult>  LargeFiles  { get; set; } = new List<LargeFileResult>();
        public List<ProgramEntry>     Programs    { get; set; } = new List<ProgramEntry>();
        public long TotalJunkSafe   { get; set; }
        public long TotalJunkReview { get; set; }
    }

    public class DeletionResult
    {
        public int    DeletedCount  { get; set; }
        public int    FailedCount   { get; set; }
        public long   BytesFreed    { get; set; }
        public string BytesFreedStr => SizeFormatter.Format(BytesFreed);
        public List<string> Errors  { get; set; } = new List<string>();
    }

    // ══════════════════════════════════════════════════════════════════════════
    //  SERVICE
    // ══════════════════════════════════════════════════════════════════════════

    public class DiskAnalyzerService
    {
        private readonly SafeCleanupEngine _cleanupEngine = new SafeCleanupEngine();

        public void Cancel() { }  // CancellationToken handled by caller

        // ── FULL SCAN ────────────────────────────────────────────────────────

        public async Task<DiskAnalysisResult> RunFullScanAsync(
            long minFileSizeBytes, string rootDrive,
            Action<string> statusCb,
            Action<int> progressCb, CancellationToken token = default, Action<FolderSizeResult> onFolder = null)
        {
            if (string.IsNullOrWhiteSpace(rootDrive)) throw new ArgumentException("Select an available drive.");
            return await Task.Run(() =>
                RunScan(minFileSizeBytes, rootDrive, statusCb, progressCb, token, onFolder), token);
        }

        private DiskAnalysisResult RunScan(long minFileSize, string rootDrive,
            Action<string> Status, Action<int> Progress, CancellationToken token, Action<FolderSizeResult> onFolder)
        {
            var result = new DiskAnalysisResult();

            Status($"Phase 1/4 — Mapping top-level {rootDrive} folders…"); Progress(5);
            result.TopFolders = ScanTopFolders(rootDrive, Status, token, Progress, onFolder);
            Progress(20);
            if (token.IsCancellationRequested) return result;

            Status("Phase 2/4 — Scanning junk & cache locations…");
            var junkList = BuildJunkTargets().Where(item =>
                string.Equals(Path.GetPathRoot(item.FullPath), rootDrive, StringComparison.OrdinalIgnoreCase)).ToList();
            for (int i = 0; i < junkList.Count; i++)
            {
                if (token.IsCancellationRequested) break;
                var t = junkList[i];
                Status($"Phase 2/4 — Checking: {t.Label}…");
                long sz = PreviewJunk(new[] { t })[0].EstimatedBytes;
                if (sz > 0)
                {
                    t.Size = sz;
                    result.JunkTargets.Add(t);
                    if (t.Safe) result.TotalJunkSafe   += sz;
                    else        result.TotalJunkReview += sz;
                }
                Progress(20 + (int)(i / (double)junkList.Count * 35));
            }
            result.JunkTargets.Sort((a, b) => b.Size.CompareTo(a.Size));
            Progress(55);
            if (token.IsCancellationRequested) return result;

            Status("Phase 3/4 — Finding large files…");
            result.LargeFiles = ScanLargeFiles(rootDrive, minFileSize, token);
            result.LargeFiles.Sort((a, b) => b.Size.CompareTo(a.Size));
            if (result.LargeFiles.Count > 500)
                result.LargeFiles = result.LargeFiles.Take(500).ToList();
            Progress(85);
            if (token.IsCancellationRequested) return result;

            Status("Phase 4/4 — Sizing installed programs…");
            result.Programs = ScanPrograms(rootDrive, Status, token);
            result.Programs.Sort((a, b) => b.Size.CompareTo(a.Size));
            Progress(100); Status("Deep scan complete.");
            return result;
        }

        // ── DELETE JUNK ──────────────────────────────────────────────────────

        public async Task<DeletionResult> DeleteJunkAsync(
            IEnumerable<JunkTarget> items, Action<string> statusCb,
            CancellationToken token = default)
        {
            var selected = items.ToList();
            foreach (var item in selected)
                statusCb?.Invoke($"Preparing recoverable deletion: {item.Label}…");

            var targets = selected.Select(item => new CleanupTarget(
                item.CatalogId ?? $"analyzer-junk:{item.Label}", item.Label, item.FullPath, item.Note,
                item.IsFile ? CleanupTargetType.File : CleanupTargetType.DirectoryContents,
                CleanupTargetOrigin.BuiltIn, "Analyzer",
                item.Safe ? CleanupRisk.Low : CleanupRisk.High, item.RequiredPrivilege));
            return ConvertResult(await _cleanupEngine.ExecuteAsync(targets, token));
        }

        // ── DELETE LARGE FILES ───────────────────────────────────────────────

        public async Task<DeletionResult> DeleteLargeFilesAsync(
            IEnumerable<LargeFileResult> items, Action<string> statusCb,
            CancellationToken token = default)
        {
            var selected = items.ToList();
            foreach (var item in selected)
                statusCb?.Invoke($"Preparing recoverable deletion: {System.IO.Path.GetFileName(item.Path)}…");

            var targets = selected.Select(item => new CleanupTarget(
                $"analyzer-large:{item.Path}", System.IO.Path.GetFileName(item.Path), item.Path,
                "User-selected large file", CleanupTargetType.File, CleanupTargetOrigin.UserSelected));
            return ConvertResult(await _cleanupEngine.ExecuteAsync(targets, token));
        }

        // ── DELETE DUPLICATES ────────────────────────────────────────────────

        public async Task<DeletionResult> DeleteDupesAsync(
            IEnumerable<DupeRow> rows, Action<string> statusCb,
            CancellationToken token = default)
        {
            var selected = rows.Where(row => row.IsDupe && row.IsChecked).ToList();
            foreach (var row in selected)
                statusCb?.Invoke($"Preparing recoverable deletion: {System.IO.Path.GetFileName(row.FilePath)}…");

            var keepers = rows.Where(row => row.IsHeader).ToDictionary(row => row.GroupId);
            return await Task.Run(() =>
            {
                var results = new List<CleanupItemResult>();
                foreach (var row in selected)
                {
                    token.ThrowIfCancellationRequested();
                    var target = CleanupConfig.SelectedFile(row.FilePath);
                    try
                    {
                        if (!keepers.TryGetValue(row.GroupId, out var keeper) ||
                            string.Equals(keeper.FilePath, row.FilePath, StringComparison.OrdinalIgnoreCase) ||
                            !SafeCleanupEngine.IsPlainPath(keeper.FilePath, false))
                            throw new IOException("Missing or unsafe original.");
                        using var pinned = new SafeCleanupEngine.PinnedDirectories();
                        pinned.Pin(Path.GetDirectoryName(keeper.FilePath) ?? throw new IOException("Missing original parent."));
                        pinned.Pin(Path.GetDirectoryName(row.FilePath) ?? throw new IOException("Missing duplicate parent."));
                        using var retained = File.Open(keeper.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (!SafeCleanupEngine.IsPlainPath(row.FilePath, false))
                            throw new IOException("Missing or unsafe duplicate.");
                        if (DuplicateFileVerifier.ComputeSha256(retained, token) != keeper.Hash)
                            throw new IOException("Duplicate group changed since scanning.");
                        long size = 0;
                        _cleanupEngine.RecycleVerifiedFile(target, handle =>
                        {
                            using var borrowed = new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false);
                            using var candidate = new FileStream(borrowed, FileAccess.Read);
                            if (DuplicateFileVerifier.ComputeSha256(candidate, token) != keeper.Hash)
                                throw new IOException("Duplicate group changed since scanning.");
                            size = candidate.Length;
                        });
                        results.Add(new CleanupItemResult(target, row.FilePath, true, false, size,
                            "Moved to the Recycle Bin."));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        results.Add(new CleanupItemResult(target, row.FilePath, false, true, 0, ex.Message));
                    }
                }
                return ConvertResult(new CleanupExecutionResult { Items = results });
            }, token);
        }

        public IReadOnlyList<CleanupPreviewItem> PreviewJunk(IEnumerable<JunkTarget> items) =>
            _cleanupEngine.Preview(items.Select(item => new CleanupTarget(
                item.CatalogId ?? $"analyzer-junk:{item.Label}", item.Label, item.FullPath, item.Note,
                item.IsFile ? CleanupTargetType.File : CleanupTargetType.DirectoryContents,
                CleanupTargetOrigin.BuiltIn, "Analyzer",
                item.Safe ? CleanupRisk.Low : CleanupRisk.High, item.RequiredPrivilege)));

        public IReadOnlyList<CleanupPreviewItem> PreviewFiles(IEnumerable<string> paths, string reason) =>
            _cleanupEngine.Preview(paths.Select(path => new CleanupTarget(
                $"analyzer-file:{path}", System.IO.Path.GetFileName(path), path, reason,
                CleanupTargetType.File, CleanupTargetOrigin.UserSelected)));

        private static DeletionResult ConvertResult(CleanupExecutionResult result)
        {
            var converted = new DeletionResult
            {
                DeletedCount = result.SucceededCount,
                FailedCount = result.FailedCount + result.SkippedCount,
                BytesFreed = result.BytesFreed
            };
            converted.Errors.AddRange(result.Items
                .Where(item => !item.Succeeded || item.HadPartialFailure)
                .Select(item => $"{item.Target.DisplayName}: {item.Message}"));
            return converted;
        }

        // ── DUPLICATE FINDER ─────────────────────────────────────────────────

        public async Task<List<DuplicateGroup>> FindDuplicatesAsync(string rootPath,
            Action<string> statusCb, Action<int> progressCb, CancellationToken token)
        {
            return await Task.Run(() => FindDuplicates(rootPath, statusCb, progressCb, token), token);
        }

        private List<DuplicateGroup> FindDuplicates(string root,
            Action<string> statusCb, Action<int> progressCb, CancellationToken token)
        {
            const long MIN_SIZE = 10 * 1024;
            statusCb?.Invoke("Collecting and SHA-256 verifying candidate files…");
            int groupId = 1;
            return DuplicateFileVerifier.Find(root, MIN_SIZE,
                    percent => progressCb?.Invoke(30 + (int)(percent * 0.7)), token)
                .Select(group => new DuplicateGroup
                {
                    GroupId = groupId++,
                    Hash = group.Sha256,
                    FileSize = group.FileSize,
                    Files = group.Files.ToList()
                })
                .ToList();
        }

        // ── SCAN HELPERS ─────────────────────────────────────────────────────

        internal List<FolderSizeResult> ScanTopFolders(string rootDrive, Action<string> Status, CancellationToken token, Action<int> progress = null, Action<FolderSizeResult> onFolder = null)
        {
            var results = new List<FolderSizeResult>();
            var seen = new HashSet<long>();
            long capacity = new DriveInfo(Path.GetPathRoot(rootDrive)).TotalSize;
            var entries = ReadAllocation(rootDrive, token).Where(x => !x.Name.StartsWith("$")).OrderBy(x => x.Name).ToList();
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                string path = Path.Combine(rootDrive, entry.Name);
                Status($"Sizing {path}");
                var tally = new AllocationTally(seen);
                tally.Add(entry, path);
                tally.Walk(token, Status);
                var row = new FolderSizeResult
                {
                    Name = entry.Name, FullPath = path, Size = tally.Bytes,
                    PctStr = capacity > 0 ? $"{100.0 * tally.Bytes / capacity:F1}%" : "-",
                    Note = tally.Note
                };
                results.Add(row);
                onFolder?.Invoke(row);
                progress?.Invoke(5 + 15 * results.Count / entries.Count);
            }
            return results.OrderByDescending(x => x.Size).ToList();
        }

        internal readonly record struct AllocationEntry(string Name, long Id, long Allocated, FileAttributes Attributes);

        internal sealed class AllocationTally
        {
            private readonly HashSet<long> seen;
            private readonly Stack<string> pending = new();
            private long files;
            internal long Bytes { get; private set; }
            internal int Links { get; private set; }
            internal int Unavailable { get; private set; }
            internal int Repeated { get; private set; }
            internal AllocationTally(HashSet<long> seenIds) => seen = seenIds;
            internal string Note
            {
                get
                {
                    var parts = new List<string>();
                    if (Unavailable > 0) parts.Add($"Partial: {Unavailable} unreadable folders");
                    if (Links > 0) parts.Add($"{Links} links skipped");
                    if (Repeated > 0) parts.Add($"{Repeated} hard links already counted");
                    return string.Join(" · ", parts);
                }
            }

            internal void Add(AllocationEntry entry, string path)
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) Links++;
                else if ((entry.Attributes & FileAttributes.Directory) != 0) pending.Push(path);
                else if (entry.Id != 0 && !seen.Add(entry.Id)) Repeated++;
                else
                {
                    Bytes += entry.Allocated;
                    files++;
                }
            }

            internal void Walk(CancellationToken token, Action<string> status)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                while (pending.TryPop(out var directory))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        foreach (var item in ReadAllocation(directory, token))
                        {
                            Add(item, (item.Attributes & FileAttributes.Directory) != 0 ? Path.Combine(directory, item.Name) : null);
                            if (timer.ElapsedMilliseconds >= 500)
                            {
                                status($"{files:N0} files | {SizeFormatter.Format(Bytes)} | {directory}");
                                timer.Restart();
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Unavailable++; }
                }
            }
        }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW", ExactSpelling = true)]
        private static extern SafeFileHandle OpenDirectory(string path, uint access, FileShare share, IntPtr security,
            FileMode mode, uint flags, IntPtr template);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, IntPtr buffer, uint size);

        // FILE_ID_BOTH_DIR_INFO supplies file identity and allocated bytes in one directory read.
        internal static IEnumerable<AllocationEntry> ReadAllocation(string directory, CancellationToken token)
        {
            const int fileIdBothDirectoryInfo = 10;
            const int bufferLength = 65536;
            const int nameOffset = 104;
            const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
            token.ThrowIfCancellationRequested();
            using var handle = OpenDirectory(directory, 1, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
                FileMode.Open, backupSemantics | openReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message);
            var buffer = Marshal.AllocHGlobal(bufferLength);
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (!GetFileInformationByHandleEx(handle, fileIdBothDirectoryInfo, buffer, bufferLength))
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (error == 18 || error == 2) yield break;
                        throw new IOException(new System.ComponentModel.Win32Exception(error).Message);
                    }
                    int offset = 0;
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        var record = IntPtr.Add(buffer, offset);
                        int next = Marshal.ReadInt32(record);
                        int length = Marshal.ReadInt32(record, 60);
                        if (length < 0 || length > bufferLength - offset - nameOffset || length % 2 != 0)
                            throw new IOException("Invalid directory entry.");
                        string name = Marshal.PtrToStringUni(record + nameOffset, length / 2);
                        if (name != "." && name != "..")
                            yield return new AllocationEntry(name, Marshal.ReadInt64(record, 96),
                                Math.Max(0, Marshal.ReadInt64(record, 48)), (FileAttributes)Marshal.ReadInt32(record, 56));
                        if (next == 0) break;
                        if (next < nameOffset || next > bufferLength - offset - nameOffset)
                            throw new IOException("Invalid directory entry offset.");
                        offset += next;
                    }
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        private List<LargeFileResult> ScanLargeFiles(string root, long minSize, CancellationToken token)
        {
            var results = new List<LargeFileResult>();
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "Windows", "$Recycle.Bin", "System Volume Information", "Recovery", "$WinREAgent", "ProgramData" };
            void Recurse(string path, bool isRoot)
            {
                if (token.IsCancellationRequested) return;
                try
                {
                    if (!SafeCleanupEngine.IsPlainPath(path, true)) return;
                    foreach (var info in new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }))
                    {
                        token.ThrowIfCancellationRequested();
                        try { string file = info.FullName; long sz = info.Length; if (sz >= minSize)
                            results.Add(new LargeFileResult
                            { Path = file, Size = sz, Ext = System.IO.Path.GetExtension(file).ToLower(),
                              Folder = System.IO.Path.GetDirectoryName(file) }); } catch { }
                    }
                    foreach (var dir in Directory.EnumerateDirectories(path))
                    {
                        if (token.IsCancellationRequested) return;
                        if (isRoot && skip.Contains(System.IO.Path.GetFileName(dir))) continue;
                        Recurse(dir, false);
                    }
                }
                catch { }
            }
            Recurse(root, true);
            return results;
        }

        private List<ProgramEntry> ScanPrograms(string rootDrive, Action<string> Status, CancellationToken token)
        {
            var results = new List<ProgramEntry>();
            string driveRoot = rootDrive.TrimEnd('\\') + "\\";
            var roots = new[]
            {
                Path.Combine(driveRoot, "Program Files"),
                Path.Combine(driveRoot, "Program Files (x86)"),
                System.IO.Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "Programs"),
            };
            foreach (string root in roots)
            {
                if (!string.Equals(Path.GetPathRoot(root), driveRoot, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(root)) continue;
                try
                {
                    foreach (var dir in Directory.GetDirectories(root))
                    {
                        if (token.IsCancellationRequested) return results;
                        string name = System.IO.Path.GetFileName(dir);
                        Status($"Phase 4/4 — Sizing: {name}…");
                        long sz = GetDirSize(dir);
                        if (sz > 0) results.Add(new ProgramEntry { Name = name, FullPath = dir, Size = sz });
                    }
                }
                catch { }
            }
            return results;
        }

        public static long GetDirSize(string path)
        {
            long total = 0;
            if (!SafeCleanupEngine.IsPlainPath(path, true)) return 0;
            try { foreach (var f in Directory.EnumerateFiles(path, "*", new EnumerationOptions
                { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                    try { total += new FileInfo(f).Length; } catch { } } catch { }
            return total;
        }

        // ── SUGGESTIONS TEXT ─────────────────────────────────────────────────

        public static string BuildSuggestions(DiskAnalysisResult result, string selectedDrive)
        {
            long total = 1, free = 0;
            string driveLabel = string.IsNullOrWhiteSpace(selectedDrive) ? "System drive" : selectedDrive.TrimEnd('\\');
            try { var d = new DriveInfo(selectedDrive); total = d.TotalSize; free = d.AvailableFreeSpace; } catch { }
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("╔══════════════════════════════════════════════════════════════╗");
            sb.AppendLine("║            SOFTCURSE VAULT ENGINE — ANALYSIS REPORT         ║");
            sb.AppendLine("╚══════════════════════════════════════════════════════════════╝");
            sb.AppendLine();
            sb.AppendLine($"  {driveLabel} Drive  {SizeFormatter.Format(free)} free / {SizeFormatter.Format(total)} total  ({free*100.0/total:F1}% free)");
            sb.AppendLine($"  Safe junk:    {SizeFormatter.Format(result.TotalJunkSafe)}  ← check boxes in Junk Scan tab, then DELETE SELECTED");
            sb.AppendLine($"  Review items: {SizeFormatter.Format(result.TotalJunkReview)}  ← inspect manually before deleting");
            sb.AppendLine();
            sb.AppendLine("══ IMMEDIATE SAFE WINS ════════════════════════════════════════");
            foreach (var j in result.JunkTargets.Where(j => j.Safe).Take(10))
                sb.AppendLine($"  ✅  {j.Label,-35}  {j.SizeStr,10}   {j.Note}");
            sb.AppendLine();
            sb.AppendLine("══ SUPPORTED WINDOWS MAINTENANCE ══════════════════════════════");
            sb.AppendLine("  • Settings → System → Storage → Temporary files");
            sb.AppendLine("  • Enable Windows component cleanup in Vault Cleaner (UAC required)");
            sb.AppendLine();
            sb.AppendLine("══ LARGEST FILES (check boxes in Large Files tab → DELETE SELECTED) ══");
            foreach (var f in result.LargeFiles.Take(15))
                sb.AppendLine($"  📦  {f.SizeStr,10}   {f.Path}");
            sb.AppendLine();
            sb.AppendLine("══ LARGEST PROGRAMS (uninstall via Settings → Apps) ═══════════");
            foreach (var p in result.Programs.Take(10))
                sb.AppendLine($"  🖥  {p.SizeStr,10}   {p.Name}");
            sb.AppendLine();
            sb.AppendLine("══ MORE TIPS ═══════════════════════════════════════════════════");
            sb.AppendLine("  • Settings → System → Storage → Storage Sense (auto-clean)");
            sb.AppendLine("  • Move large files to OneDrive / external drive");
            sb.AppendLine("  • OneDrive: right-click files → Free up space (cloud-only)");
            sb.AppendLine("  • Steam: Library → right-click game → Uninstall");
            return sb.ToString();
        }

        // ── JUNK TARGET DEFINITIONS ──────────────────────────────────────────

        private List<JunkTarget> BuildJunkTargets()
        {
            var config = new CleanupConfig
            {
                CleanTempFiles = true,
                CleanCache = true,
                CleanDevTools = true,
                CleanGaming = true,
                CleanSystemDumps = true
            };

            return new CleanerService().CreateCleanupPlan(config).Targets
                .Select(target => new JunkTarget
                {
                    CatalogId = target.Id, Label = target.DisplayName,
                    FullPath = target.Path,
                    Note = target.Reason,
                    Safe = target.Risk == CleanupRisk.Low,
                    Category = target.Category,
                    IsFile = target.Type == CleanupTargetType.File,
                    RequiredPrivilege = target.RequiredPrivilege
                })
                .ToList();
        }
    }
}
