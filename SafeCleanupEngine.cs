#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;
using System.Threading;
using System.Threading.Tasks;

namespace SoftcurseVaultCleaner
{
    public enum CleanupTargetOrigin
    {
        BuiltIn,
        UserSelected
    }

    public enum CleanupTargetType
    {
        File,
        DirectoryContents
    }

    public enum CleanupRisk
    {
        Low,
        Moderate,
        High
    }

    public enum CleanupPrivilege
    {
        StandardUser,
        Administrator
    }

    public enum CleanupDeletionMode
    {
        RecycleBin
    }

    internal sealed class CleanupFilter
    {
        private readonly string[] excluded;
        private readonly int days;
        internal CleanupFilter(string paths, int minimumDays)
        {
            days = minimumDays;
            excluded = (paths ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(Environment.ExpandEnvironmentVariables).Select(path =>
                    Path.IsPathFullyQualified(path) && !path.Contains('*') && !path.Contains('?')
                        ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))
                        : throw new ArgumentException("Enter one absolute path per line.")).ToArray();
        }

        internal bool Allows(string path, bool file)
        {
            if (days < 0) return false;
            foreach (string root in excluded)
                if (path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase)) return false;
            if (!file || days == 0) return true;
            try { return File.GetLastWriteTimeUtc(path) <= DateTime.UtcNow.AddDays(-days); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    public sealed record CleanupTarget(
        string Id,
        string DisplayName,
        string Path,
        string Reason,
        CleanupTargetType Type,
        CleanupTargetOrigin Origin,
        string Category = "General",
        CleanupRisk Risk = CleanupRisk.Moderate,
        CleanupPrivilege RequiredPrivilege = CleanupPrivilege.StandardUser,
        CleanupDeletionMode DeletionMode = CleanupDeletionMode.RecycleBin);

    public sealed record CleanupPlan(
        string Id,
        DateTimeOffset CreatedAt,
        IReadOnlyList<CleanupTarget> Targets)
    {
        public static CleanupPlan Create(string id, IEnumerable<CleanupTarget> targets) =>
            new(id, DateTimeOffset.UtcNow, targets.ToArray());
    }

    public sealed record CleanupPreviewItem(
        CleanupTarget Target,
        string CanonicalPath,
        bool IsAllowed,
        string ValidationMessage,
        long EstimatedBytes);

    public sealed record CleanupItemResult(
        CleanupTarget Target,
        string CanonicalPath,
        bool Succeeded,
        bool WasSkipped,
        long BytesFreed,
        string Message,
        bool HadPartialFailure = false);

    public sealed class CleanupExecutionResult
    {
        public IReadOnlyList<CleanupItemResult> Items { get; init; } = Array.Empty<CleanupItemResult>();
        public long BytesFreed => Items.Sum(item => item.BytesFreed);
        public int SucceededCount => Items.Count(item => item.Succeeded);
        public int FailedCount => Items.Count(item =>
            (!item.Succeeded && !item.WasSkipped) || item.HadPartialFailure);
        public int SkippedCount => Items.Count(item => item.WasSkipped);
        public bool WasCancelled { get; init; }
    }

    /// <summary>
    /// Central safety boundary for filesystem cleanup. Phase 1 intentionally permits
    /// recoverable deletion only; permanent deletion requires a future expert workflow.
    /// </summary>
    public sealed class SafeCleanupEngine
    {
        private const uint FoDelete = 0x0003;
        private const ushort FofSilent = 0x0004;
        private const ushort FofNoConfirmation = 0x0010;
        private const ushort FofAllowUndo = 0x0040;
        private const ushort FofNoConfirmMkdir = 0x0200;
        private const ushort FofNoErrorUi = 0x0400;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShFileOpStruct
        {
            public IntPtr Hwnd;
            public uint Function;
            [MarshalAs(UnmanagedType.LPWStr)] public string From;
            [MarshalAs(UnmanagedType.LPWStr)] public string? To;
            public ushort Flags;
            [MarshalAs(UnmanagedType.Bool)] public bool AnyOperationsAborted;
            public IntPtr NameMappings;
            [MarshalAs(UnmanagedType.LPWStr)] public string? ProgressTitle;
        }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
        private static extern int SHFileOperation(ref ShFileOpStruct operation);
        private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
        private readonly IReadOnlyList<string> _protectedRoots;
        internal static volatile CleanupFilter Filter = new("", 0);
        private readonly string _approvedTemporaryRoot;
        private readonly Func<string, bool> _isReparsePoint;
        private readonly Func<string, long> _deleteFile;
        private readonly Func<string, CancellationToken, long> _deleteDirectoryContents;
        private readonly Func<bool> _isAdministrator;

        public SafeCleanupEngine()
            : this(
                GetProtectedRoots(),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                IsActualReparsePoint,
                DeleteFileRecoverably,
                null,
                IsRunningAsAdministrator)
        {
        }

        internal SafeCleanupEngine(
            IEnumerable<string> protectedRoots,
            string approvedTemporaryRoot,
            Func<string, bool>? isReparsePoint = null,
            Func<string, long>? deleteFile = null,
            Func<string, CancellationToken, long>? deleteDirectoryContents = null,
            Func<bool>? isAdministrator = null)
        {
            ArgumentNullException.ThrowIfNull(protectedRoots);
            ArgumentException.ThrowIfNullOrWhiteSpace(approvedTemporaryRoot);

            _protectedRoots = protectedRoots
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
                .Distinct(PathComparer)
                .ToArray();
            _approvedTemporaryRoot = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(approvedTemporaryRoot));
            _isReparsePoint = isReparsePoint ?? IsActualReparsePoint;
            _deleteFile = deleteFile ?? DeleteFileRecoverably;
            _deleteDirectoryContents = deleteDirectoryContents ?? DeleteDirectoryContentsRecoverably;
            _isAdministrator = isAdministrator ?? IsRunningAsAdministrator;
        }

        public CleanupPreviewItem Preview(CleanupTarget target)
        {
            var validation = Validate(target);
            long estimatedBytes = validation.IsAllowed
                ? EstimateBytes(validation.CanonicalPath, target.Type)
                : 0;

            return new CleanupPreviewItem(
                target,
                validation.CanonicalPath,
                validation.IsAllowed,
                validation.Message,
                estimatedBytes);
        }

        public IReadOnlyList<CleanupPreviewItem> Preview(IEnumerable<CleanupTarget> targets) =>
            targets.Select(Preview).ToArray();

        public IReadOnlyList<CleanupPreviewItem> Preview(CleanupPlan plan) =>
            Preview(plan.Targets);

        public Task<CleanupExecutionResult> ExecuteAsync(
            IEnumerable<CleanupTarget> targets,
            CancellationToken cancellationToken = default)
        {
            return ExecuteAsync(CleanupPlan.Create("ad-hoc", targets), cancellationToken);
        }

        public Task<CleanupExecutionResult> ExecuteAsync(
            CleanupPlan plan,
            CancellationToken cancellationToken = default) =>
            Task.Run(() => Execute(plan.Targets, cancellationToken));

        private CleanupExecutionResult Execute(
            IReadOnlyList<CleanupTarget> targets,
            CancellationToken cancellationToken)
        {
            var results = new List<CleanupItemResult>(targets.Count);
            bool cancelled = false;

            foreach (var target in targets)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                var validation = Validate(target);
                if (!validation.IsAllowed)
                {
                    results.Add(new CleanupItemResult(
                        target, validation.CanonicalPath, false, true, 0,
                        validation.Message));
                    continue;
                }

                try
                {
                    long bytesFreed = target.Type switch
                    {
                        CleanupTargetType.File => _deleteFile(validation.CanonicalPath),
                        CleanupTargetType.DirectoryContents => _deleteDirectoryContents(
                            validation.CanonicalPath, cancellationToken),
                        _ => throw new InvalidOperationException("Unsupported cleanup target type.")
                    };

                    results.Add(new CleanupItemResult(
                        target, validation.CanonicalPath, true, false, bytesFreed,
                        "Moved to the Recycle Bin."));
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
                catch (PartialCleanupException ex)
                {
                    results.Add(new CleanupItemResult(
                        target, validation.CanonicalPath, true, false, ex.BytesFreed,
                        ex.Message, HadPartialFailure: true));
                }
                catch (BusyCleanupFileException ex)
                {
                    results.Add(new CleanupItemResult(target, validation.CanonicalPath, false, true, 0, ex.Message));
                }
                catch (Exception ex)
                {
                    results.Add(new CleanupItemResult(
                        target, validation.CanonicalPath, false, false, 0,
                        ex.Message));
                }
            }

            return new CleanupExecutionResult { Items = results, WasCancelled = cancelled };
        }

        private (bool IsAllowed, string CanonicalPath, string Message) Validate(CleanupTarget target)
        {
            if (target == null || string.IsNullOrWhiteSpace(target.Path))
                return (false, string.Empty, "The cleanup target is empty.");

            if (target.DeletionMode != CleanupDeletionMode.RecycleBin)
                return (false, string.Empty, "Permanent deletion is not available during Phase 1.");

            if (target.RequiredPrivilege == CleanupPrivilege.Administrator && !_isAdministrator())
                return (false, string.Empty,
                    "This cleanup target requires an elevated application process.");

            string canonicalPath;
            try
            {
                string expanded = Path.IsPathFullyQualified(target.Path)
                    ? target.Path : Environment.ExpandEnvironmentVariables(target.Path.Trim());
                canonicalPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return (false, string.Empty, $"The cleanup path is invalid: {ex.Message}");
            }

            if (!Filter.Allows(canonicalPath, target.Type == CleanupTargetType.File))
                return (false, canonicalPath, "Excluded by cleanup settings or minimum file age.");
            if (canonicalPath.Split(Path.DirectorySeparatorChar).Any(IsRecycleStagingName))
                return (false, canonicalPath, "This path contains files awaiting recycle recovery.");

            string? root = Path.GetPathRoot(canonicalPath);
            if (string.IsNullOrWhiteSpace(root) || PathComparer.Equals(
                    Path.TrimEndingDirectorySeparator(root), canonicalPath))
            {
                return (false, canonicalPath, "Drive and volume roots cannot be cleanup targets.");
            }

            foreach (string protectedRoot in _protectedRoots)
            {
                if (PathComparer.Equals(canonicalPath, protectedRoot) ||
                    IsDescendant(protectedRoot, canonicalPath))
                {
                    return (false, canonicalPath,
                        $"The target would contain protected location '{protectedRoot}'.");
                }

                if (target.Origin == CleanupTargetOrigin.UserSelected &&
                    target.Type == CleanupTargetType.DirectoryContents &&
                    IsDescendant(canonicalPath, protectedRoot) &&
                    !IsUnderApprovedTemporaryRoot(canonicalPath))
                {
                    return (false, canonicalPath,
                        $"User-selected cleanup is not allowed inside protected location '{protectedRoot}'.");
                }
            }

            if (ContainsReparsePoint(canonicalPath))
            {
                return (false, canonicalPath,
                    "The target or one of its parents is a link, junction, or mount point.");
            }

            bool exists = target.Type == CleanupTargetType.File
                ? File.Exists(canonicalPath)
                : Directory.Exists(canonicalPath);

            if (!exists)
                return (false, canonicalPath, "The cleanup target no longer exists.");

            if (target.Type == CleanupTargetType.DirectoryContents &&
                !(target.Origin == CleanupTargetOrigin.BuiltIn && target.Id == "temp:user" &&
                  PathComparer.Equals(canonicalPath, _approvedTemporaryRoot)) &&
                ContainsDescendantReparsePoint(canonicalPath))
            {
                return (false, canonicalPath,
                    "The target contains a link, junction, or mount point.");
            }

            return (true, canonicalPath, "Allowed; deletion will use the Recycle Bin.");
        }

        internal const string BusyFileMessage = "The file is in use.";
        private sealed class BusyCleanupFileException() : IOException(BusyFileMessage);
        private static long DeleteFileRecoverably(string path)
        {
            long size = 0;
            RecycleFile(path, file => size = RandomAccess.GetLength(file));
            return size;
        }

        internal void RecycleVerifiedFile(CleanupTarget target, Action<SafeFileHandle> verify)
        {
            var validation = Validate(target);
            if (!validation.IsAllowed) throw new IOException(validation.Message);
            RecycleFile(validation.CanonicalPath, verify);
        }

        private static void RecycleFile(string path, Action<SafeFileHandle>? verify = null)
        {
            const int SharingViolation = 0x20;
            const int LockViolation = 0x21;
            if (!IsPlainPath(path, false)) throw new IOException("File path changed or became inaccessible.");
            int result = MovePathsToRecycleBinWithoutUi(new[] { path }, out bool aborted, verify: verify);
            if (result == 0 && !aborted) return;

            if (result is SharingViolation or LockViolation)
                throw new BusyCleanupFileException();
            if (result == 0x7C)
                throw new IOException("The item changed or became unavailable while cleanup was running.");
            if (aborted)
                throw new IOException("Windows cancelled the Recycle Bin operation.");
            throw new IOException($"Windows could not move the item to the Recycle Bin (shell result 0x{result:X}).");
        }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenForDeleteCheck(
            string path, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

        internal static bool IsLockedAgainstDeletion(string path)
        {
            const uint deleteAccess = 0x10000;
            const uint openReparsePoint = 0x00200000;
            using var handle = OpenForDeleteCheck(path, deleteAccess, FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero, FileMode.Open, openReparsePoint, IntPtr.Zero);
            return handle.IsInvalid && Marshal.GetLastWin32Error() is 32 or 33;
        }

        internal static bool IsPlainPath(string path, bool directory)
        {
            try
            {
                var current = Path.GetFullPath(path);
                if (File.GetAttributes(current).HasFlag(FileAttributes.Directory) != directory) return false;
                while (current != null)
                {
                    if (IsActualReparsePoint(current)) return false;
                    current = Path.GetDirectoryName(current);
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }

        private static int MovePathsToRecycleBinWithoutUi(
            IReadOnlyList<string> paths,
            out bool aborted, List<string>? skipped = null, List<string>? submitted = null,
            Action<SafeFileHandle>? verify = null)
        {
            var accepted = new Dictionary<string, string>(PathComparer);
            using var parents = new PinnedDirectories();
            try
            {
                foreach (string path in paths)
                {
                    try
                    {
                        using var file = parents.PinFile(path);
                        if (!IsPlainPath(path, false) || !Filter.Allows(path, true))
                            throw new IOException("Cleanup path changed before recycling.");
                        verify?.Invoke(file);
                        accepted.Add(path, parents.StageFile(file, path));
                    }
                    catch (Exception ex) when (skipped != null && ex is (IOException or UnauthorizedAccessException))
                    {
                        skipped.Add($"{Path.GetFileName(path)}: {ex.Message}");
                    }
                }
                aborted = false;
                if (accepted.Count == 0) return 0;
                // Shell receives only private staging paths. A new file at a source path is never submitted.
                var operation = new ShFileOpStruct
                {
                    Function = FoDelete,
                    From = BuildShellPathList(accepted.Values),
                    To = null,
                    Flags = FofSilent | FofNoConfirmation | FofAllowUndo |
                            FofNoConfirmMkdir | FofNoErrorUi,
                    ProgressTitle = null
                };
                submitted?.AddRange(accepted.Keys);
                int result = SHFileOperation(ref operation);
                aborted = operation.AnyOperationsAborted;
                return result;
            }
            finally
            {
                var recoveryPaths = new List<string>();
                foreach (var entry in accepted)
                {
                    if (File.Exists(entry.Value))
                    {
                        try { parents.RestoreStagedFile(entry.Value, entry.Key); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            recoveryPaths.Add(entry.Value);
                        }
                    }
                }
                if (recoveryPaths.Count != 0)
                    throw new IOException("Restore the staged files from: " + string.Join(", ", recoveryPaths));
            }
        }

        // Pin from the volume root down. Deny delete/write sharing so an ancestor
        // cannot be renamed or retargeted while Shell resolves a queued filename.
        internal sealed class PinnedDirectories : IDisposable
        {
            private readonly Dictionary<string, Microsoft.Win32.SafeHandles.SafeFileHandle> handles = new(PathComparer);

            internal void Pin(string directory, FileShare share = FileShare.Read)
            {
                if (handles.ContainsKey(directory)) return;
                string? parent = Path.GetDirectoryName(directory);
                if (parent != null) Pin(parent);
                var handle = OpenForDeleteCheck(directory, 0x81, share, IntPtr.Zero,
                    FileMode.Open, 0x02000000 | 0x00200000, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    throw new IOException("Directory is busy or cannot be pinned for cleanup.");
                }
                handles.Add(directory, handle);
                EnsureNotReparsePoint(directory);
            }

            internal SafeFileHandle PinFile(string path)
            {
                Pin(Path.GetDirectoryName(path) ?? throw new IOException("Missing parent directory."), FileShare.ReadWrite);
                // Hold DELETE access and deny competing rename or write handles.
                var handle = OpenForDeleteCheck(path, 0x10081, FileShare.Read,
                    IntPtr.Zero, FileMode.Open, 0x00200000, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    if (error is 32 or 33) throw new BusyCleanupFileException();
                    throw new IOException("File changed or is inaccessible.", new System.ComponentModel.Win32Exception(error));
                }
                return handle;
            }

            private readonly List<DirectoryInfo> stagingDirectories = new();

            internal void RestoreStagedFile(string staged, string original)
            {
                using var file = PinFile(staged);
                EnsureNotReparsePoint(staged);
                RenameOpenFile(file, original);
            }
            internal string StageFile(SafeFileHandle file, string original)
            {
                var stage = CreateStagingDirectory(original);
                string destination = Path.Combine(stage.FullName, Path.GetFileName(original));
                RenameOpenFile(file, destination);
                return destination;
            }

            internal DirectoryInfo CreateStagingDirectory(string original)
            {
                using var identity = WindowsIdentity.GetCurrent();
                var security = new DirectorySecurity();
                security.SetAccessRuleProtection(true, false);
                foreach (var sid in new[] { identity.User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                    security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None, AccessControlType.Allow));

                var stage = new DirectoryInfo(Path.Combine(Path.GetDirectoryName(original)!,
                    ".softcurse-recycle-" + Guid.NewGuid().ToString("N")));
                stage.Create(security);
                stagingDirectories.Add(stage);
                Pin(stage.FullName, FileShare.ReadWrite);
                return stage;
            }

            public void Dispose()
            {
                foreach (var handle in handles.Values) handle.Dispose();
                foreach (var directory in stagingDirectories)
                {
                    try { directory.Delete(false); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass,
            IntPtr information, uint size);

        internal static void RestoreRecycledCopy(string recycledPath, string originalPath)
        {
            string original = Path.GetFullPath(originalPath);
            string parent = Path.GetDirectoryName(original) ?? throw new IOException("Missing original folder.");
            string root = Path.GetPathRoot(original) ?? throw new IOException("Missing original volume.");
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(profile) || !IsDescendant(original, profile))
                throw new IOException("In-app restore is available for files inside your Windows user profile.");
            using var identity = WindowsIdentity.GetCurrent();
            string bin = Path.Combine(root, "$Recycle.Bin", identity.User!.Value);
            string source = Path.GetFullPath(recycledPath);
            if (!PathComparer.Equals(Path.GetDirectoryName(source), bin) ||
                !Path.GetFileName(source).StartsWith("$R", StringComparison.OrdinalIgnoreCase))
                throw new IOException("The Recycle Bin entry is unavailable.");
            if (!IsPlainPath(source, false))
                throw new IOException("The Recycle Bin entry changed or is unavailable.");

            using var pins = new PinnedDirectories();
            pins.Pin(bin);
            pins.Pin(parent, FileShare.ReadWrite);
            using var input = OpenForDeleteCheck(source, 0x81, FileShare.Read, IntPtr.Zero,
                FileMode.Open, 0x00200000, IntPtr.Zero);
            if (input.IsInvalid) throw new IOException("The Recycle Bin item is busy.");
            if (!IsPlainPath(source, false)) throw new IOException("The Recycle Bin entry changed.");
            if (File.Exists(original) || Directory.Exists(original))
                throw new IOException("The original location is occupied. The existing item was preserved.");
            var staging = pins.CreateStagingDirectory(original);
            string temporary = Path.Combine(staging.FullName, "restore.tmp");
            try
            {
                File.Copy(source, temporary);
                using var restored = pins.PinFile(temporary);
                // Publish the complete file atomically with ReplaceIfExists disabled.
                RenameOpenFile(restored, original);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        private static void RenameOpenFile(SafeFileHandle file, string destination)
        {
            // FILE_RENAME_INFO: zero ReplaceIfExists and RootDirectory, followed by
            // the byte length and the absolute UTF-16 destination.
            byte[] name = System.Text.Encoding.Unicode.GetBytes(destination);
            int lengthOffset = 2 * IntPtr.Size;
            int nameOffset = lengthOffset + sizeof(int);
            int size = nameOffset + name.Length + sizeof(char);
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.Copy(new byte[size], 0, buffer, size);
                Marshal.WriteInt32(buffer, lengthOffset, name.Length);
                Marshal.Copy(name, 0, buffer + nameOffset, name.Length);
                if (!SetFileInformationByHandle(file, 3, buffer, (uint)size))
                    throw new IOException($"Could not move the validated file ({Marshal.GetLastWin32Error()}).",
                        new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        internal static string BuildShellPathList(IEnumerable<string> paths)
        {
            string[] materialized = paths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .ToArray();
            if (materialized.Length == 0)
                throw new ArgumentException("At least one cleanup path is required.", nameof(paths));
            if (materialized.Any(path => path.IndexOf('\0') >= 0))
                throw new ArgumentException("Cleanup paths cannot contain null characters.", nameof(paths));
            return string.Join('\0', materialized) + '\0' + '\0';
        }

        private static bool IsRecycleStagingName(string name) =>
            name.StartsWith(".softcurse-recycle-", StringComparison.OrdinalIgnoreCase);

        internal static void CollectPlainEntries(string directory, List<string> files,
            List<string> directories, List<string> skipped, CancellationToken token)
        {
            var pending = new Stack<string>();
            pending.Push(directory);
            while (pending.TryPop(out var current))
            {
                token.ThrowIfCancellationRequested();
                if (!IsPlainPath(current, true))
                {
                    skipped.Add($"{Path.GetFileName(current)}: linked or inaccessible");
                    continue;
                }
                try
                {
                    foreach (string entry in Directory.EnumerateFileSystemEntries(current))
                    {
                        token.ThrowIfCancellationRequested();
                        EnsureDirectChild(current, entry);
                        string name = Path.GetFileName(entry);
                        if (IsRecycleStagingName(name)) continue;
                        if (PathComparer.Equals(current, Path.TrimEndingDirectorySeparator(Path.GetTempPath())) &&
                            (name.Equals("VBCSCompiler", StringComparison.OrdinalIgnoreCase) ||
                             (name.StartsWith("is-", StringComparison.OrdinalIgnoreCase) &&
                              name.EndsWith("-uninstall.tmp", StringComparison.OrdinalIgnoreCase))))
                            continue;
                        try
                        {
                            var attributes = File.GetAttributes(entry);
                            if (!Filter.Allows(entry, (attributes & FileAttributes.Directory) == 0)) continue;
                            if ((attributes & FileAttributes.ReparsePoint) != 0)
                                skipped.Add($"{Path.GetFileName(entry)}: link skipped");
                            else if ((attributes & FileAttributes.Directory) != 0)
                            {
                                directories.Add(entry);
                                pending.Push(entry);
                            }
                            else files.Add(entry);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            skipped.Add($"{Path.GetFileName(entry)}: unavailable");
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skipped.Add($"{Path.GetFileName(current)}: unavailable");
                }
            }
        }

        internal Action<int, int>? BatchProgress { get; set; }

        private long DeleteDirectoryContentsRecoverably(
            string directory,
            CancellationToken cancellationToken)
        {
            EnsureNotReparsePoint(directory);
            long bytesFreed = 0;
            var skipped = new List<string>();

            var files = new List<string>();
            var directories = new List<string>();
            CollectPlainEntries(directory, files, directories, skipped, cancellationToken);

            const int BatchSize = 64;
            for (int offset = 0; offset < files.Count; offset += BatchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                BatchProgress?.Invoke(offset, files.Count);
                List<string> batch = files.Skip(offset).Take(BatchSize)
                    .Where(File.Exists)
                    .ToList();
                if (batch.Count == 0) continue;

                var sizes = new Dictionary<string, long>(PathComparer);
                foreach (string file in batch)
                {
                    try { sizes[file] = new FileInfo(file).Length; }
                    catch (IOException) { sizes[file] = 0; }
                    catch (UnauthorizedAccessException) { sizes[file] = 0; }
                }

                batch.RemoveAll(file =>
                {
                    if (!Filter.Allows(file, true)) return true;
                    if (IsPlainPath(file, false))
                    {
                        if (!IsLockedAgainstDeletion(file)) return false;
                        skipped.Add($"{Path.GetFileName(file)}: file is in use");
                        return true;
                    }
                    skipped.Add($"{Path.GetFileName(file)}: path changed or unavailable");
                    return true;
                });
                if (batch.Count == 0) continue;
                var submitted = new List<string>(batch.Count);
                int result = MovePathsToRecycleBinWithoutUi(batch, out bool aborted, skipped, submitted);
                foreach (string file in submitted)
                {
                    if (result == 0 && !aborted)
                        bytesFreed += sizes[file];
                    else
                        skipped.Add($"{Path.GetFileName(file)}: recycle outcome could not be confirmed");
                }

            }

            if (files.Count > BatchSize) BatchProgress?.Invoke(files.Count, files.Count);
            // Keep directory containers. Only validated files belong in a recycle operation.

            if (skipped.Count > 0)
                throw new PartialCleanupException(bytesFreed, skipped.Count,
                    $"Moved accessible contents; {skipped.Count} in-use or unavailable item(s) were left untouched. " +
                    string.Join(" ", skipped.Take(3)));

            return bytesFreed;
        }

        internal sealed class PartialCleanupException : IOException
        {
            public PartialCleanupException(long bytesFreed, int skippedCount, string message)
                : base(message)
            {
                BytesFreed = bytesFreed;
                SkippedCount = skippedCount;
            }

            public long BytesFreed { get; }
            public int SkippedCount { get; }
        }

        private static bool IsRunningAsAdministrator()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        private static void EnsureDirectChild(string parent, string child)
        {
            string canonicalParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
            string canonicalChild = Path.TrimEndingDirectorySeparator(Path.GetFullPath(child));
            string? actualParent = Path.GetDirectoryName(canonicalChild);
            if (actualParent == null || !PathComparer.Equals(actualParent, canonicalParent))
                throw new IOException("The cleanup target changed outside its approved parent.");
        }

        private static void EnsureNotReparsePoint(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Cleanup refuses links, junctions, and mount points.");
        }

        private bool ContainsReparsePoint(string path)
        {
            string? current = path;
            while (!string.IsNullOrWhiteSpace(current))
            {
                if ((File.Exists(current) || Directory.Exists(current)) &&
                    _isReparsePoint(current))
                {
                    return true;
                }

                string? parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || PathComparer.Equals(parent, current))
                    break;
                current = parent;
            }

            return false;
        }

        private bool ContainsDescendantReparsePoint(string root)
        {
            try
            {
                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.Count > 0)
                {
                    string directory = pending.Pop();
                    foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                    {
                        if (_isReparsePoint(entry))
                            return true;
                        if (Directory.Exists(entry)) pending.Push(entry);
                    }
                }
                return false;
            }
            catch
            {
                // If the tree cannot be inspected completely, it cannot be approved.
                return true;
            }
        }

        private static bool IsDescendant(string candidate, string parent)
        {
            string relative = Path.GetRelativePath(parent, candidate);
            return relative != "." &&
                   !relative.Equals("..", StringComparison.Ordinal) &&
                   !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                   !Path.IsPathRooted(relative);
        }

        internal static bool IsPathDescendant(string candidate, string parent) =>
            IsDescendant(candidate, parent);

        private bool IsUnderApprovedTemporaryRoot(string path)
        {
            return PathComparer.Equals(path, _approvedTemporaryRoot) ||
                   IsDescendant(path, _approvedTemporaryRoot);
        }

        private static HashSet<string> GetProtectedRoots()
        {
            var roots = new HashSet<string>(PathComparer);

            void Add(string? path)
            {
                if (!string.IsNullOrWhiteSpace(path))
                    roots.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
            }

            Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            Add(Environment.SystemDirectory);
            Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));

            return roots;
        }

        private long EstimateBytes(string path, CleanupTargetType type)
        {
            try
            {
                if (type == CleanupTargetType.File)
                    return File.Exists(path) ? new FileInfo(path).Length : 0;

                long total = 0;
                var pending = new Stack<string>();
                pending.Push(path);
                while (pending.Count > 0)
                {
                    string directory = pending.Pop();
                    if (_isReparsePoint(directory))
                        continue;
                    foreach (string file in Directory.EnumerateFiles(directory))
                    {
                        if (_isReparsePoint(file) || !Filter.Allows(file, true))
                            continue;
                        total += new FileInfo(file).Length;
                    }
                    foreach (string child in Directory.EnumerateDirectories(directory))
                    {
                        if (_isReparsePoint(child) || !Filter.Allows(child, false))
                            continue;
                        pending.Push(child);
                    }
                }
                return total;
            }
            catch
            {
                return 0;
            }
        }

        private static bool IsActualReparsePoint(string path) =>
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }
}
