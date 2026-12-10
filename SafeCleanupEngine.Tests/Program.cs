#nullable enable

using SoftcurseVaultCleaner;
using System.Security.Cryptography;
using System.Text.Json;

// Opt-in only. Never empty the user's Recycle Bin.
if (args.Length > 0 && args[0] == "--benchmark-recycle")
{
    int count = 128;
    if (args.Length > 2 || (args.Length == 2 &&
        (!int.TryParse(args[1], out count) || count < 1 || count > 4096)))
        throw new ArgumentException("Use --benchmark-recycle [file count from 1 to 4096].");
    int fileSize = args.Length == 2 ? 256 * 1024 : 1024;
    byte[] payload = new byte[fileSize];
    RandomNumberGenerator.Fill(payload);
    var fixture = Directory.CreateTempSubdirectory("svc-benchmark-");
    for (int i = 0; i < count; i++)
        File.WriteAllBytes(Path.Combine(fixture.FullName, $"svc-benchmark-{i}.tmp"), payload);
    var probe = new SafeCleanupEngine();
    var batches = new List<int>();
    probe.BatchProgress = (done, total) => batches.Add(done);
    var target = new CleanupTarget("benchmark", "Benchmark", fixture.FullName, "Test files only",
        CleanupTargetType.DirectoryContents, CleanupTargetOrigin.UserSelected);
    var clock = System.Diagnostics.Stopwatch.StartNew();
    var run = await probe.ExecuteAsync(new[] { target });
    clock.Stop();
    Console.WriteLine($"{run.BytesFreed} bytes recycled in {clock.Elapsed.TotalSeconds:F3}s. {run.Items.Single().Message}");
    var expectedBatches = Enumerable.Range(0, (count + 63) / 64).Select(batch => batch * 64);
    if (count > 64) expectedBatches = expectedBatches.Append(count);
    if (run.BytesFreed != (long)count * fileSize || run.FailedCount != 0 ||
        !batches.SequenceEqual(expectedBatches) || fixture.EnumerateFileSystemInfos().Any())
        throw new InvalidOperationException($"Benchmark incomplete. Inspect {fixture.FullName}");
    if (OperatingSystem.IsWindows())
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
        dynamic bin = shell.NameSpace(10);
        string restorePath = Path.Combine(fixture.FullName, "svc-benchmark-0.tmp");
        string? recycled = null;
        foreach (dynamic item in bin.Items())
        {
            string? folder = item.ExtendedProperty("System.Recycle.DeletedFrom") as string;
            if (folder != null && Path.GetDirectoryName(folder) == fixture.FullName &&
                (string?)item.ExtendedProperty("System.FileName") == Path.GetFileName(restorePath))
            {
                recycled = (string)item.Path;
                break;
            }
        }
        if (recycled == null) throw new IOException("Benchmark file missing from the Recycle Bin.");
        File.WriteAllText(restorePath, "existing file");
        try
        {
            SafeCleanupEngine.RestoreRecycledCopy(recycled, restorePath);
            throw new InvalidOperationException("Restore accepted an occupied destination.");
        }
        catch (IOException) when (File.ReadAllText(restorePath) == "existing file") { }
        File.Delete(restorePath);
        SafeCleanupEngine.RestoreRecycledCopy(recycled, restorePath);
        if (!File.ReadAllBytes(restorePath).SequenceEqual(payload))
            throw new IOException("Restored content did not match.");
        File.Delete(restorePath);
        Console.WriteLine("Restore preserved an occupied destination and recovered the original bytes.");
    }
    fixture.Delete(false);
    return 0;
}

var engine = new SafeCleanupEngine();
var failures = new List<string>();

void Assert(bool condition, string testName, string? detail = null)
{
    if (condition)
    {
        Console.WriteLine($"PASS {testName}");
        return;
    }

    failures.Add(detail == null ? testName : $"{testName}: {detail}");
    Console.Error.WriteLine($"FAIL {testName}{(detail == null ? string.Empty : $": {detail}")}");
}

Assert(CleanerService.GetCompletionStatus(true, true, false) ==
    "CLEANUP FINISHED WITH SKIPPED AND DEFERRED ITEMS", "banner reports skips and deferrals together");
Assert(CleanerService.GetCompletionStatus(true, true, true) ==
    "CLEANUP FINISHED WITH ERRORS", "banner reports a failure alongside skips and deferrals");
var pendingServicing = PrivilegedMaintenanceService.DescribeExitCode(-2146498554);
Assert(pendingServicing.Deferred && !pendingServicing.Succeeded && pendingServicing.Message.Contains("pending servicing operations"),
    "explains the pending DISM operation reported by Windows");
string runFixture = @"Software\SoftcurseStartupTest-" + Guid.NewGuid().ToString("N");
try
{
    using var fixture = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(runFixture);
    using var source = fixture.CreateSubKey("Source");
    using var backup = fixture.CreateSubKey("Backup");
    const string command = @"""%LOCALAPPDATA%\My App\app.exe"" --quiet";
    source.SetValue("test", command, Microsoft.Win32.RegistryValueKind.ExpandString);
    StartupRegistration.Move(source, backup, "test", command);
    Assert(source.GetValue("test") == null, "disable removes only the backed-up fixture value");
    source.SetValue("test", "another command");
    try { StartupRegistration.Move(backup, source, "test", command); Assert(false, "restore refuses conflict"); }
    catch (IOException) { Assert(Equals(source.GetValue("test"), "another command"), "restore preserves conflicting startup entry"); }
    source.DeleteValue("test");
    StartupRegistration.Move(backup, source, "test", command);
    Assert(source.GetValueKind("test") == Microsoft.Win32.RegistryValueKind.ExpandString &&
        Equals(source.GetValue("test", null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames), command),
        "restore retains exact command and expandable value type");
    Assert(StartupRegistration.LocalExecutable(@"D:\My App\app.exe --quiet") == @"D:\My App\app.exe",
        "parses an unquoted executable path containing spaces");
}
finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(runFixture, false); }

var legacyBin = new CleanerService();
var binLog = new List<string>();
await legacyBin.ExecuteCleanupAsync(_ => { }, _ => { }, binLog.Add,
    new CleanupConfig { CleanRecycleBin = true }, CleanupPlan.Create("test", Array.Empty<CleanupTarget>()));
Assert(binLog.Any(line => line.Contains("Bulk empty skipped")) &&
    !binLog.Any(line => line.Contains("EXECUTING: Empty Recycle Bin")),
    "legacy empty-bin setting preserves restorable files");
var busyFixture = Directory.CreateTempSubdirectory("vault-thumbnail-test-");
try
{
    var paths = new[] { Path.Combine(busyFixture.FullName, "one.db"), Path.Combine(busyFixture.FullName, "two.db") };
    File.WriteAllText(paths[0], "first");
    File.WriteAllText(paths[1], "second");
    using var first = File.Open(paths[0], FileMode.Open, FileAccess.Read, FileShare.Read);
    using var second = File.Open(paths[1], FileMode.Open, FileAccess.Read, FileShare.Read);
    var thumbnailLog = new List<string>();
    await new CleanerService().ExecuteCleanupAsync(_ => { }, _ => { }, thumbnailLog.Add, new CleanupConfig(),
        CleanupPlan.Create("busy-thumbnails", paths.Select(path => new CleanupTarget("cache:thumbnail:" + path,
            "Thumbnail cache", path, "test", CleanupTargetType.File, CleanupTargetOrigin.BuiltIn))));
    Assert(thumbnailLog.Count(line => line.Contains("SKIPPED: 2 thumbnail cache file(s) in use.")) == 1 &&
        !thumbnailLog.Any(line => line.Contains("FAILED: Thumbnail cache")),
        "groups busy thumbnail files into a single skipped message");
}
finally
{
    foreach (var file in busyFixture.EnumerateFiles()) file.Delete();
    busyFixture.Delete();
}
CleanupTarget DirectoryTarget(string id, string path, CleanupTargetOrigin origin) =>
    new(id, id, path, "Safety policy test", CleanupTargetType.DirectoryContents, origin);

foreach (DriveInfo drive in DriveInfo.GetDrives().Where(drive => drive.IsReady))
{
    var preview = engine.Preview(DirectoryTarget("volume-root", drive.RootDirectory.FullName,
        CleanupTargetOrigin.UserSelected));
    Assert(!preview.IsAllowed, $"blocks volume root {drive.Name}", preview.ValidationMessage);
}

string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
var profilePreview = engine.Preview(DirectoryTarget("user-profile", userProfile,
    CleanupTargetOrigin.UserSelected));
Assert(!profilePreview.IsAllowed, "blocks exact user profile", profilePreview.ValidationMessage);

string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
var windowsPreview = engine.Preview(DirectoryTarget("windows", windows,
    CleanupTargetOrigin.UserSelected));
Assert(!windowsPreview.IsAllowed, "blocks exact Windows directory", windowsPreview.ValidationMessage);

string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
var documentsPreview = engine.Preview(DirectoryTarget("documents", documents,
    CleanupTargetOrigin.UserSelected));
Assert(!documentsPreview.IsAllowed, "blocks user Documents directory", documentsPreview.ValidationMessage);

string temp = Path.GetTempPath();
using var cleanTemp = new TemporaryFixture();
var tempPreview = engine.Preview(DirectoryTarget("temp", cleanTemp.Path,
    CleanupTargetOrigin.UserSelected));
Assert(tempPreview.IsAllowed, "allows approved user temporary root", tempPreview.ValidationMessage);

var standardUserEngine = new SafeCleanupEngine(
    Array.Empty<string>(), temp, isAdministrator: () => false);
var privilegedPreview = standardUserEngine.Preview(new CleanupTarget(
    "privileged-temp", "privileged-temp", temp, "Safety policy test",
    CleanupTargetType.DirectoryContents, CleanupTargetOrigin.BuiltIn,
    RequiredPrivilege: CleanupPrivilege.Administrator));
Assert(!privilegedPreview.IsAllowed, "blocks administrator targets in standard-user engine",
    privilegedPreview.ValidationMessage);

var invalidPreview = engine.Preview(DirectoryTarget("invalid", "\0invalid",
    CleanupTargetOrigin.UserSelected));
Assert(!invalidPreview.IsAllowed, "blocks invalid path", invalidPreview.ValidationMessage);

var missingFile = engine.Preview(new CleanupTarget(
    "missing", "missing", Path.Combine(temp, Guid.NewGuid().ToString("N")),
    "Safety policy test", CleanupTargetType.File, CleanupTargetOrigin.UserSelected));
Assert(!missingFile.IsAllowed, "blocks target that no longer exists", missingFile.ValidationMessage);

Assert(!engine.Preview((CleanupTarget)null!).IsAllowed, "blocks null cleanup target");
Assert(!engine.Preview(DirectoryTarget("empty", "  ", CleanupTargetOrigin.UserSelected)).IsAllowed,
    "blocks empty cleanup path");

string fixtureRoot = Path.Combine(temp, "softcurse-safety-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixtureRoot);
string stagingSource = Path.Combine(fixtureRoot, "stage-source.tmp");
File.WriteAllText(stagingSource, "validated data");
using (var pins = new SafeCleanupEngine.PinnedDirectories())
{
    using var pinnedFile = pins.PinFile(stagingSource);
    try
    {
        File.Move(stagingSource, stagingSource + ".moved");
        Assert(false, "opened cleanup file rejects competing rename");
    }
    catch (IOException) { Assert(true, "opened cleanup file rejects competing rename"); }

    string staged = pins.StageFile(pinnedFile, stagingSource);
    pinnedFile.Dispose();
    File.WriteAllText(stagingSource, "replacement data");
    Assert(File.ReadAllText(staged) == "validated data" &&
        File.ReadAllText(stagingSource) == "replacement data",
        "staging keeps the validated file separate from a replacement at the original path");
    try
    {
        pins.RestoreStagedFile(staged, stagingSource);
        Assert(false, "rollback refuses to overwrite a replacement");
    }
    catch (IOException) { Assert(File.ReadAllText(stagingSource) == "replacement data",
        "rollback refuses to overwrite a replacement"); }
    File.Delete(stagingSource);
    pins.RestoreStagedFile(staged, stagingSource);
    Assert(File.ReadAllText(stagingSource) == "validated data", "rollback restores with directory pins held");
}
File.Delete(stagingSource);
var pinPath = Directory.CreateDirectory(Path.Combine(fixtureRoot, "pin-parent")).FullName;
using (var pins = new SafeCleanupEngine.PinnedDirectories())
{
    pins.Pin(pinPath);
    try { Directory.Move(pinPath, pinPath + "-moved"); Assert(false, "pinned cleanup parent cannot move"); }
    catch (IOException) { Assert(Directory.Exists(pinPath), "pinned cleanup parent retains identity"); }
}
Directory.Move(pinPath, pinPath + "-released");
Assert(Directory.Exists(pinPath + "-released"), "cleanup releases parent pins");

string catalogLocal = Path.Combine(fixtureRoot, "catalog-local");
string catalogRoaming = Path.Combine(fixtureRoot, "catalog-roaming");
string catalogProfile = Path.Combine(fixtureRoot, "catalog-profile");
var cachePaths = new List<string> { Path.Combine(catalogLocal, "npm-cache", "_cacache"),
    Path.Combine(catalogLocal, "Electronic Arts", "EA Desktop", "CEF", "Cache") };
foreach (string profileName in new[] { "Default", "Profile 1" })
    foreach (string cacheName in new[] { "Cache", "Code Cache", "GPUCache", "GrShaderCache", "ShaderCache" })
        cachePaths.Add(Path.Combine(catalogLocal, "Vivaldi", "User Data", profileName, cacheName));
foreach (var path in cachePaths) Directory.CreateDirectory(path);
var protectedPaths = new[] { Path.Combine(catalogLocal, "Vivaldi", "User Data", "Default", "Login Data"),
    Path.Combine(catalogLocal, "npm-cache", "projects", "package.json"),
    Path.Combine(catalogLocal, "Electronic Arts", "EA Desktop", "Saved Games", "slot.dat"),
    Path.Combine(catalogProfile, "models", "model.bin") };
foreach (var path in protectedPaths) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "keep"); }
var fixturePlan = new CleanerService().CreateCleanupPlan(new CleanupConfig { CleanCache = true, CleanDevTools = true, CleanGaming = true },
    catalogLocal, catalogRoaming, catalogProfile);
Assert(cachePaths.All(path => fixturePlan.Targets.Any(t => t.Path == path)), "discovers every added Vivaldi, npm and EA cache");
Assert(protectedPaths.All(path => fixturePlan.Targets.All(t => t.Path != path &&
    !SafeCleanupEngine.IsPathDescendant(path, t.Path))), "catalog preserves credentials, projects, saves and models");
Assert(binLog.Any(line => line.StartsWith("DISK ") && line.Contains("observed change")), "failed cleanup still reports observed volume change");
string lockedFixture = Path.Combine(fixtureRoot, "locked.tmp");
using (File.Open(lockedFixture, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
    Assert(SafeCleanupEngine.IsLockedAgainstDeletion(lockedFixture), "recognizes a file that denies delete sharing");
Assert(!SafeCleanupEngine.IsLockedAgainstDeletion(lockedFixture), "released file remains eligible for recycling");
string canonicalDirectory = Path.Combine(fixtureRoot, "canonical");
string nestedDirectory = Path.Combine(canonicalDirectory, "nested");
Directory.CreateDirectory(nestedDirectory);
File.WriteAllBytes(Path.Combine(canonicalDirectory, "one.bin"), new byte[17]);
File.WriteAllBytes(Path.Combine(nestedDirectory, "two.bin"), new byte[31]);

var rules = new CleanupFilter(nestedDirectory, 7);
string recentFixture = Path.Combine(canonicalDirectory, "one.bin");
Assert(!rules.Allows(recentFixture, true), "protects files newer than the cutoff");
File.SetLastWriteTimeUtc(recentFixture, DateTime.UtcNow.AddDays(-10));
Assert(rules.Allows(recentFixture, true), "allows eligible old files");
Assert(!rules.Allows(Path.Combine(nestedDirectory, "two.bin"), false), "protects descendants of excluded folders");
Assert(rules.Allows(nestedDirectory + "-sibling", false), "exclusions respect folder boundaries");
SafeCleanupEngine.Filter = rules;
try
{
    var planPreview = new SafeCleanupEngine().Preview(DirectoryTarget("filtered", canonicalDirectory, CleanupTargetOrigin.BuiltIn));
    Assert(planPreview.EstimatedBytes == 17, "preview excludes protected descendants");
    var eligible = new List<string>();
    SafeCleanupEngine.CollectPlainEntries(canonicalDirectory, eligible, new(), new(), CancellationToken.None);
    Assert(eligible.SequenceEqual(new[] { recentFixture }), "execution and preview agree on eligible files");
}
finally { SafeCleanupEngine.Filter = new CleanupFilter("", 0); }

var allocation = new DiskAnalyzerService.AllocationTally(new HashSet<long>());
allocation.Add(new("first", 55, 4096, FileAttributes.Normal), "first");
allocation.Add(new("second", 55, 4096, FileAttributes.Normal), "second");
allocation.Add(new("link", 56, 4096, FileAttributes.ReparsePoint), "link");
Assert(allocation.Bytes == 4096 && allocation.Repeated == 1 && allocation.Links == 1,
    "counts allocated bytes once per file identity and skips links");
string linkFixture = Directory.CreateDirectory(Path.Combine(fixtureRoot, "allocation-links")).FullName;
string allocatedFile = Path.Combine(linkFixture, "original.bin");
File.WriteAllBytes(allocatedFile, RandomNumberGenerator.GetBytes(8192));
var linkSetup = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "fsutil.exe"))
{
    UseShellExecute = false, CreateNoWindow = true,
    ArgumentList = { "hardlink", "create", Path.Combine(linkFixture, "alias.bin"), allocatedFile }
};
using (var linkProcess = System.Diagnostics.Process.Start(linkSetup) ?? throw new IOException("Could not start hard-link fixture setup."))
{
    linkProcess.WaitForExit();
    if (linkProcess.ExitCode != 0) throw new IOException("Could not create hard link fixture.");
}
var linkEntries = DiskAnalyzerService.ReadAllocation(linkFixture, CancellationToken.None).ToArray();
var actualTally = new DiskAnalyzerService.AllocationTally(new HashSet<long>());
foreach (var entry in linkEntries) actualTally.Add(entry, Path.Combine(linkFixture, entry.Name));
Assert(linkEntries.Length == 2 && actualTally.Repeated == 1 && actualTally.Bytes > 0 &&
    actualTally.Bytes == linkEntries[0].Allocated, "real Windows hard links count once in allocated storage");
var entries = DiskAnalyzerService.ReadAllocation(canonicalDirectory, CancellationToken.None).ToList();
Assert(entries.Any(e => e.Name == "one.bin") && entries.Any(e => e.Name == "nested"),
    "reads actual Windows directory metadata");
try
{
    _ = DiskAnalyzerService.ReadAllocation(canonicalDirectory, new CancellationToken(true)).ToList();
    Assert(false, "overview observes cancellation");
}
catch (OperationCanceledException) { Assert(true, "overview observes cancellation"); }
var isolatedEngine = new SafeCleanupEngine(
    Array.Empty<string>(), fixtureRoot, _ => false,
    path => new FileInfo(path).Length,
    (path, _) => Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
        .Sum(file => new FileInfo(file).Length));
var normalizedPreview = isolatedEngine.Preview(DirectoryTarget(
    "normalized", Path.Combine(fixtureRoot, "canonical", "..", "canonical"),
    CleanupTargetOrigin.UserSelected));
Assert(normalizedPreview.IsAllowed, "allows normalized approved temporary path",
    normalizedPreview.ValidationMessage);
Assert(string.Equals(normalizedPreview.CanonicalPath, canonicalDirectory,
        StringComparison.OrdinalIgnoreCase),
    "canonicalizes dot segments");
Assert(normalizedPreview.EstimatedBytes == 48, "estimates nested directory bytes exactly",
    normalizedPreview.EstimatedBytes.ToString());

Assert(SafeCleanupEngine.IsPathDescendant(@"D:\Windows\Temp", @"D:\Windows"),
    "recognizes descendant on non-C system layout");
Assert(!SafeCleanupEngine.IsPathDescendant(@"D:\Windows.old", @"D:\Windows"),
    "rejects non-C protected-path lookalike");
Assert(!SafeCleanupEngine.IsPathDescendant(@"E:\Windows\Temp", @"D:\Windows"),
    "does not cross volume boundaries");

var syntheticLayoutEngine = new SafeCleanupEngine(
    new[] { @"D:\Windows", @"D:\Program Files", @"E:\Profiles\Alice" },
    fixtureRoot, _ => false);
Assert(!syntheticLayoutEngine.Preview(DirectoryTarget(
        "contains-protected", @"D:\", CleanupTargetOrigin.UserSelected)).IsAllowed,
    "blocks a non-C volume root before existence checks");

string linkedTarget = Path.Combine(fixtureRoot, "linked-target");
Directory.CreateDirectory(linkedTarget);
var linkedEngine = new SafeCleanupEngine(
    Array.Empty<string>(), fixtureRoot,
    path => string.Equals(path, linkedTarget, StringComparison.OrdinalIgnoreCase));
Assert(!linkedEngine.Preview(DirectoryTarget(
        "synthetic-link", linkedTarget, CleanupTargetOrigin.BuiltIn)).IsAllowed,
    "blocks target reported as a junction or symbolic link");

string descendantLink = Path.Combine(canonicalDirectory, "synthetic-link-child");
Directory.CreateDirectory(descendantLink);
var descendantLinkEngine = new SafeCleanupEngine(
    Array.Empty<string>(), fixtureRoot,
    path => string.Equals(path, descendantLink, StringComparison.OrdinalIgnoreCase));
Assert(!descendantLinkEngine.Preview(DirectoryTarget(
        "descendant-link", canonicalDirectory, CleanupTargetOrigin.BuiltIn)).IsAllowed,
    "blocks directory containing a junction or symbolic link");

var tempEngine = new SafeCleanupEngine(Array.Empty<string>(), canonicalDirectory,
    path => string.Equals(path, descendantLink, StringComparison.OrdinalIgnoreCase));
Assert(tempEngine.Preview(DirectoryTarget("temp:user", canonicalDirectory, CleanupTargetOrigin.BuiltIn)).IsAllowed,
    "allows partial inspection of built-in TEMP");
Assert(!tempEngine.Preview(DirectoryTarget("temp:user", canonicalDirectory, CleanupTargetOrigin.UserSelected)).IsAllowed,
    "custom folders cannot opt into partial TEMP handling");
var collected = new List<string>();
var sibling = Path.Combine(canonicalDirectory, "ordinary.tmp");
File.WriteAllText(sibling, "fixture");
SafeCleanupEngine.CollectPlainEntries(canonicalDirectory, collected, new(), new(), CancellationToken.None);
Assert(collected.Contains(sibling), "collects ordinary TEMP files");
File.WriteAllText(Path.Combine(descendantLink, "excluded.tmp"), "excluded");
Assert(tempEngine.Preview(DirectoryTarget("temp:user", canonicalDirectory, CleanupTargetOrigin.BuiltIn))
    .EstimatedBytes == normalizedPreview.EstimatedBytes + new FileInfo(sibling).Length, "TEMP estimate excludes linked subtrees and counts ordinary siblings");
File.Delete(sibling);

var allCategoriesConfig = new CleanupConfig
{
    CleanTempFiles = true,
    CleanCache = true,
    CleanLogs = true,
    CleanRecycleBin = true,
    CleanPrefetch = true,
    DeepScanMode = true,
    UseRecycleBin = false,
    CleanDevTools = true,
    CleanGaming = true,
    CleanSystemDumps = true,
    CleanDNS = true,
    CleanExtreme = true,
    CustomPaths = new List<string> { canonicalDirectory }
};
CleanupPlan completePlan = new CleanerService().CreateCleanupPlan(allCategoriesConfig);
Assert(completePlan.Targets.Count > 0, "builds a plan when every cleanup category is selected");
Assert(completePlan.Targets.Select(target => target.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() ==
       completePlan.Targets.Count, "assigns a unique identity to every discovered cleanup target");
Assert(completePlan.Targets.All(target => target.DeletionMode == CleanupDeletionMode.RecycleBin),
    "forces every filesystem cleanup target to recoverable deletion mode");
Assert(completePlan.Targets.All(target => !string.IsNullOrWhiteSpace(target.Reason) &&
                                          !string.IsNullOrWhiteSpace(target.Category)),
    "gives every cleanup target a reason and category");
Assert(completePlan.Targets.All(target => !target.Path.EndsWith(
        Path.Combine("Android", "Sdk", "system-images"), StringComparison.OrdinalIgnoreCase)),
    "never treats installed Android emulator images as cache");
Assert(completePlan.Targets.All(target => !target.Path.EndsWith(
        Path.Combine("AppData", "Local", "UnrealEngine"), StringComparison.OrdinalIgnoreCase)),
    "never targets the broad Unreal Engine data root");
Assert(completePlan.Targets.All(target => !target.Path.EndsWith(
        Path.Combine("Spotify", "Data"), StringComparison.OrdinalIgnoreCase)),
    "never removes Spotify offline/application data as cache");
Assert(completePlan.Targets.Any(target =>
        target.Origin == CleanupTargetOrigin.UserSelected &&
        string.Equals(Path.GetFullPath(target.Path), canonicalDirectory,
            StringComparison.OrdinalIgnoreCase)),
    "includes an existing custom path as an explicitly user-selected target");

CleanupPlan emptyPlan = new CleanerService().CreateCleanupPlan(new CleanupConfig());
Assert(emptyPlan.Targets.Count == 0,
    "creates no filesystem targets when every cleanup category is disabled");

CleanupPlan duplicateCustomPlan = new CleanerService().CreateCleanupPlan(new CleanupConfig
{
    CustomPaths = new List<string>
    {
        canonicalDirectory,
        canonicalDirectory + Path.DirectorySeparatorChar,
        Path.Combine(canonicalDirectory, ".")
    }
});
Assert(duplicateCustomPlan.Targets.Count == 1,
    "deduplicates equivalent custom paths after canonicalization",
    $"Found {duplicateCustomPlan.Targets.Count} targets.");

bool nullConfigRejected = false;
try
{
    _ = new CleanerService().CreateCleanupPlan(null!);
}
catch (ArgumentNullException)
{
    nullConfigRejected = true;
}
Assert(nullConfigRejected, "rejects a null cleanup configuration");

using var preCancelled = new CancellationTokenSource();
preCancelled.Cancel();
CleanupExecutionResult preCancelledResult = await isolatedEngine.ExecuteAsync(
    new[] { DirectoryTarget("cancelled", canonicalDirectory, CleanupTargetOrigin.BuiltIn) },
    preCancelled.Token);
Assert(preCancelledResult.WasCancelled && preCancelledResult.Items.Count == 0,
    "returns explicit cancellation before execution");

string failureFile = Path.Combine(fixtureRoot, "failure.bin");
string successFile = Path.Combine(fixtureRoot, "success.bin");
File.WriteAllBytes(failureFile, new byte[13]);
File.WriteAllBytes(successFile, new byte[19]);
var filePlan = new CleanerService().CreateCleanupPlan(new CleanupConfig { SelectedFiles = new() { successFile } });
Assert(filePlan.Targets.Single().Type == CleanupTargetType.File &&
       filePlan.Targets.Single().Path == successFile && (await isolatedEngine.ExecuteAsync(filePlan)).BytesFreed == 19,
    "queues only the selected file and excludes its sibling");
var failureEngine = new SafeCleanupEngine(
    Array.Empty<string>(), fixtureRoot, _ => false,
    path => string.Equals(path, failureFile, StringComparison.OrdinalIgnoreCase)
        ? throw new IOException("Synthetic deletion failure.")
        : new FileInfo(path).Length);
CleanupExecutionResult partialResult = await failureEngine.ExecuteAsync(new[]
{
    new CleanupTarget("failure", "failure", failureFile, "test", CleanupTargetType.File,
        CleanupTargetOrigin.BuiltIn),
    new CleanupTarget("success", "success", successFile, "test", CleanupTargetType.File,
        CleanupTargetOrigin.BuiltIn)
});
Assert(partialResult.FailedCount == 1 && partialResult.SucceededCount == 1,
    "propagates one failure and continues independent targets");
Assert(partialResult.Items[0].Message.Contains("Synthetic deletion failure", StringComparison.Ordinal),
    "preserves actionable deletion failure message");

var partialDirectoryEngine = new SafeCleanupEngine(
    Array.Empty<string>(), fixtureRoot, _ => false,
    deleteDirectoryContents: (_, _) => throw new SafeCleanupEngine.PartialCleanupException(
        23, 2, "Moved accessible contents; 2 in-use items were left untouched."));
CleanupExecutionResult partialDirectoryResult = await partialDirectoryEngine.ExecuteAsync(new[]
{
    DirectoryTarget("partial-directory", canonicalDirectory, CleanupTargetOrigin.BuiltIn)
});
Assert(partialDirectoryResult.SucceededCount == 1 &&
       partialDirectoryResult.FailedCount == 1 &&
       partialDirectoryResult.BytesFreed == 23 &&
       partialDirectoryResult.Items[0].HadPartialFailure,
    "preserves reclaimed bytes and reports a partially cleaned directory");

string shellPathList = SafeCleanupEngine.BuildShellPathList(new[]
{
    @"C:\Temp\one.tmp",
    @"C:\Temp\two.tmp"
});
Assert(shellPathList == "C:\\Temp\\one.tmp\0C:\\Temp\\two.tmp\0\0",
    "builds a correctly double-null-terminated shell batch path list");

using var midCancellation = new CancellationTokenSource();
int deletionCalls = 0;
var cancellationEngine = new SafeCleanupEngine(
    Array.Empty<string>(), fixtureRoot, _ => false,
    path =>
    {
        deletionCalls++;
        midCancellation.Cancel();
        return new FileInfo(path).Length;
    });
CleanupExecutionResult midCancelledResult = await cancellationEngine.ExecuteAsync(new[]
{
    new CleanupTarget("first", "first", failureFile, "test", CleanupTargetType.File,
        CleanupTargetOrigin.BuiltIn),
    new CleanupTarget("second", "second", successFile, "test", CleanupTargetType.File,
        CleanupTargetOrigin.BuiltIn)
}, midCancellation.Token);
Assert(midCancelledResult.WasCancelled && deletionCalls == 1 && midCancelledResult.Items.Count == 1,
    "stops between targets when cancellation is requested");

int deniedDeletionCalls = 0;
var denyBackendEngine = new SafeCleanupEngine(
    new[] { canonicalDirectory }, fixtureRoot, _ => false,
    path => { deniedDeletionCalls++; return 0; },
    (path, token) => { deniedDeletionCalls++; return 0; });
CleanupExecutionResult deniedResult = await denyBackendEngine.ExecuteAsync(new[]
{
    DirectoryTarget("denied", canonicalDirectory, CleanupTargetOrigin.BuiltIn)
});
Assert(deniedResult.SkippedCount == 1 && deniedDeletionCalls == 0,
    "never invokes deletion backend for denied target");

string duplicateRoot = Path.Combine(fixtureRoot, "duplicates");
Directory.CreateDirectory(duplicateRoot);
byte[] duplicateBytes = Enumerable.Repeat((byte)0x5A, 16 * 1024).ToArray();
File.WriteAllBytes(Path.Combine(duplicateRoot, "a.bin"), duplicateBytes);
File.WriteAllBytes(Path.Combine(duplicateRoot, "b.bin"), duplicateBytes);
File.WriteAllBytes(Path.Combine(duplicateRoot, "same-size-different.bin"),
    Enumerable.Repeat((byte)0xA5, duplicateBytes.Length).ToArray());
IReadOnlyList<VerifiedDuplicateSet> duplicateSets = DuplicateFileVerifier.Find(
    duplicateRoot, 10 * 1024);
Assert(duplicateSets.Count == 1 && duplicateSets[0].Files.Count == 2,
    "verifies duplicates by SHA-256 content instead of size alone");
Assert(duplicateSets[0].Sha256.Length == 64,
    "records full SHA-256 duplicate fingerprint");
using var duplicateCancellation = new CancellationTokenSource();
var original = duplicateSets.Single().Files[0];
var copy = duplicateSets.Single().Files[1];
var rows = new[] {
    new DupeRow { IsHeader = true, FilePath = original, Hash = duplicateSets.Single().Sha256 },
    new DupeRow { IsDupe = true, IsChecked = true, FilePath = copy }
};
File.WriteAllBytes(original, new byte[duplicateBytes.Length]);
var analyzer = new DiskAnalyzerService();
Assert((await analyzer.DeleteDupesAsync(rows, null)).FailedCount == 1 && File.Exists(copy),
    "keeps the selected copy when the original changes");
File.Move(original, original + ".moved");
Assert((await analyzer.DeleteDupesAsync(rows, null)).FailedCount == 1 && File.Exists(copy),
    "keeps the selected copy when the original moves");
duplicateCancellation.Cancel();
bool duplicateCancelled = false;
try
{
    DuplicateFileVerifier.Find(duplicateRoot, 0, cancellationToken: duplicateCancellation.Token);
}
catch (OperationCanceledException)
{
    duplicateCancelled = true;
}
Assert(duplicateCancelled, "propagates duplicate-scan cancellation");

using RSA updateSigningKey = RSA.Create(3072);
string updatePublicKey = Convert.ToBase64String(updateSigningKey.ExportSubjectPublicKeyInfo());
byte[] SignManifest(UpdateManifest manifest)
{
    byte[] payload = JsonSerializer.SerializeToUtf8Bytes(manifest);
    byte[] signature = updateSigningKey.SignData(
        payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    return JsonSerializer.SerializeToUtf8Bytes(new
    {
        Payload = Convert.ToBase64String(payload),
        Signature = Convert.ToBase64String(signature)
    });
}

var validManifest = new UpdateManifest(
    1,
    "Softcurse Vault Cleaner",
    "3.1.0",
    "https://github.com/Beardicuss/SOFTCURSE-VAULT-ENGINE/releases/download/v3.1.0/SoftcurseVaultCleaner_Setup_v3.1.0.exe",
    "SoftcurseVaultCleaner_Setup_v3.1.0.exe",
    new string('A', 64),
    1024,
    DateTimeOffset.UtcNow,
    "Security update");
byte[] validEnvelope = SignManifest(validManifest);

UpdateManifestResult validUpdate = UpdateManifestVerifier.Verify(
    validEnvelope, updatePublicKey, new Version(3, 0, 0));
Assert(validUpdate.Succeeded, "accepts valid signed update metadata", validUpdate.Error);

var currentManifest = validManifest with { Version = "1.0.0" };
byte[] currentEnvelope = SignManifest(currentManifest);
UpdateManifestResult currentUpdate = UpdateManifestVerifier.Verify(
    currentEnvelope, updatePublicKey, new Version(1, 0, 0));
Assert(currentUpdate.Succeeded, "accepts signed metadata for the current version", currentUpdate.Error);

var rollbackManifest = validManifest with { Version = "2.9.0" };
byte[] rollbackEnvelope = SignManifest(rollbackManifest);
UpdateManifestResult rollbackUpdate = UpdateManifestVerifier.Verify(
    rollbackEnvelope, updatePublicKey, new Version(3, 0, 0));
Assert(!rollbackUpdate.Succeeded, "rejects a signed rollback manifest", rollbackUpdate.Error);

validEnvelope[^2] ^= 1;
UpdateManifestResult tamperedUpdate = UpdateManifestVerifier.Verify(
    validEnvelope, updatePublicKey, new Version(3, 0, 0));
Assert(!tamperedUpdate.Succeeded, "rejects tampered update envelope", tamperedUpdate.Error);

UpdateManifestResult disabledUpdate = UpdateManifestVerifier.Verify(
    Array.Empty<byte>(), string.Empty, new Version(3, 0, 0));
Assert(!disabledUpdate.Succeeded, "fails closed without production update key", disabledUpdate.Error);

foreach ((string name, UpdateManifest invalidManifest) in new[]
{
    ("wrong schema", validManifest with { SchemaVersion = 2 }),
    ("wrong product", validManifest with { Product = "Lookalike Cleaner" }),
    ("non-executable filename", validManifest with { FileName = "update.zip" }),
    ("traversal filename", validManifest with { FileName = "..\\update.exe" }),
    ("invalid hash", validManifest with { Sha256 = "XYZ" }),
    ("zero package size", validManifest with { SizeBytes = 0 }),
    ("oversized package", validManifest with { SizeBytes = UpdateManifestVerifier.MaximumInstallerBytes + 1 }),
    ("future timestamp", validManifest with { PublishedAt = DateTimeOffset.UtcNow.AddHours(1) }),
    ("untrusted package host", validManifest with { DownloadUrl = "https://example.com/update.exe" })
})
{
    UpdateManifestResult invalidResult = UpdateManifestVerifier.Verify(
        SignManifest(invalidManifest), updatePublicKey, new Version(3, 0, 0));
    Assert(!invalidResult.Succeeded, $"rejects signed manifest with {name}", invalidResult.Error);
}

Assert(!UpdateManifestVerifier.IsAllowedPackageUri(new Uri("http://github.com/Beardicuss/SOFTCURSE-VAULT-ENGINE/releases/download/v3.1.0/a.exe")),
    "rejects non-HTTPS update URL");
Assert(!UpdateManifestVerifier.IsAllowedPackageUri(new Uri("https://example.com/update.exe")),
    "rejects non-allowlisted update host");
Assert(UpdateManifestVerifier.IsAllowedPackageUri(new Uri(validManifest.DownloadUrl)),
    "allows fixed GitHub release path");
Assert(UpdateManifestVerifier.IsAllowedManifestUri(new Uri(
    "https://github.com/Beardicuss/SOFTCURSE-VAULT-ENGINE/releases/latest/download/update-envelope.json")),
    "allows fixed update manifest endpoint");
Assert(!UpdateManifestVerifier.IsAllowedManifestUri(new Uri(
    "https://github.com/other/repository/releases/latest/download/update-envelope.json")),
    "rejects lookalike update manifest endpoint");

bool unsignedAccepted = AuthenticodeVerifier.IsTrustedSignedFile(
    Environment.ProcessPath!, new string('A', 64), out string authenticodeError);
Assert(!unsignedAccepted, "rejects unsigned update package", authenticodeError);

string fixtureFullPath = Path.GetFullPath(fixtureRoot);
string tempFullPath = Path.GetFullPath(temp).TrimEnd(Path.DirectorySeparatorChar) +
    Path.DirectorySeparatorChar;
if (!fixtureFullPath.StartsWith(tempFullPath, StringComparison.OrdinalIgnoreCase) ||
    !Path.GetFileName(fixtureFullPath).StartsWith("softcurse-safety-tests-", StringComparison.Ordinal))
    throw new InvalidOperationException("Refusing to remove an unexpected test fixture path.");
Directory.Delete(fixtureFullPath, recursive: true);

if (failures.Count > 0)
{
    Console.Error.WriteLine($"{failures.Count} safety policy test(s) failed.");
    return 1;
}

Console.WriteLine("All cleanup safety policy tests passed.");
return 0;

sealed class TemporaryFixture : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("vault-test-").FullName;
    public void Dispose() => Directory.Delete(Path, recursive: false);
}
