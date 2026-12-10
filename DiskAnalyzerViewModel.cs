using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace SoftcurseVaultCleaner
{
    public class DiskAnalyzerViewModel : INotifyPropertyChanged
    {
        private readonly DiskAnalyzerService _svc = new DiskAnalyzerService();
        private CancellationTokenSource _cts;

        // ── Collections ────────────────────────────────────────────────────
        public ObservableCollection<FolderSizeResult> TopFolders   { get; } = new ObservableCollection<FolderSizeResult>();
        public ObservableCollection<JunkTarget>       JunkItems    { get; } = new ObservableCollection<JunkTarget>();
        public ObservableCollection<JunkTarget>       JunkFiltered { get; } = new ObservableCollection<JunkTarget>();
        public ObservableCollection<LargeFileResult>  LargeFiles   { get; } = new ObservableCollection<LargeFileResult>();
        public ObservableCollection<ProgramEntry>     Programs     { get; } = new ObservableCollection<ProgramEntry>();
        public ObservableCollection<DupeRow>          DupeRows     { get; } = new ObservableCollection<DupeRow>();
        // Suggestions tab — mirrors top safe JunkItems after scan
        public ObservableCollection<JunkTarget> SuggestionItems { get; } = new ObservableCollection<JunkTarget>();

        // ── State ──────────────────────────────────────────────────────────
        private bool   _isScanning;
        private int    _progress;
        private string _status      = "Click DEEP SCAN to begin comprehensive analysis";
        private string _driveInfo   = "";
        private string _suggestions = "Run a deep scan first to generate personalised recommendations.";
        private string _junkFilter  = "All";
        private string _dupRoot;
        private string _minFileSizeLabel = "100 MB";
        private string _selectedDrive    = Path.GetPathRoot(Environment.SystemDirectory);

        // Selected size counters (live, updates as user checks boxes)
        private string _junkSelectedStr  = "0 B selected";
        private string _largeSelectedStr = "0 B selected";
        private string _dupeSelectedStr  = "0 B selected";
        private string _suggSelectedStr  = "0 B selected";

        // Summary badges
        private string _safeTotalStr   = "–";
        private string _reviewTotalStr = "–";
        private string _largeCountStr  = "–";
        private string _progCountStr   = "–";

        // ── Public properties ──────────────────────────────────────────────
        private readonly Stopwatch _elapsed = new();
        private readonly System.Windows.Threading.DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
        public string ElapsedText => $"Elapsed {(int)_elapsed.Elapsed.TotalMinutes:00}:{_elapsed.Elapsed.Seconds:00}";

        public bool   IsScanning
        {
            get => _isScanning;
            set
            {
                if (_isScanning == value) return;
                if (value)
                {
                    _elapsed.Restart();
                    _tick.Start();
                }
                else
                {
                    _elapsed.Stop();
                    _tick.Stop();
                }
                RaisePC(nameof(ElapsedText));
                _isScanning = value; RaisePC(nameof(IsScanning)); RaisePC(nameof(IsNotScanning));
                Raise(ScanCommand); Raise(CancelScanCommand); Raise(DupScanCommand);
                Raise(RefreshDrivesCommand);
                Raise(DeleteJunkCommand); Raise(DeleteLargeCommand); Raise(DeleteDupesCommand); Raise(DeleteSuggestionsCommand);
            }
        }
        public bool   IsNotScanning  => !_isScanning;
        public int    Progress       { get => _progress;  set { _progress  = value; RaisePC(nameof(Progress));  } }
        public string Status         { get => _status;    set { _status    = value; RaisePC(nameof(Status));    } }
        public string DriveInfo      { get => _driveInfo; set { _driveInfo = value; RaisePC(nameof(DriveInfo)); } }
        
        private double _driveUsedPct;
        public double DriveUsedPct { get => _driveUsedPct; set { _driveUsedPct = value; RaisePC(nameof(DriveUsedPct)); } }
        
        public string Suggestions    { get => _suggestions; set { _suggestions = value; RaisePC(nameof(Suggestions)); } }

        public string JunkFilter
        {
            get => _junkFilter;
            set { _junkFilter = value; RaisePC(nameof(JunkFilter)); ApplyJunkFilter(); }
        }

        public string DupRoot
        {
            get => _dupRoot;
            set { _dupRoot = value; RaisePC(nameof(DupRoot)); }
        }

        public string MinFileSizeLabel
        {
            get => _minFileSizeLabel;
            set { _minFileSizeLabel = value; RaisePC(nameof(MinFileSizeLabel)); }
        }

        public ObservableCollection<string> AvailableDrives { get; } = new ObservableCollection<string>();

        public string SelectedDrive
        {
            get => _selectedDrive;
            set
            {
                if (IsScanning || string.IsNullOrWhiteSpace(value)) return;
                if (!string.Equals(_selectedDrive, value, StringComparison.OrdinalIgnoreCase))
                {
                    ClearAll();
                    Progress = 0;
                    Status = $"Ready to scan {value}";
                    _elapsed.Reset();
                    RaisePC(nameof(ElapsedText));
                    _selectedDrive = value;
                }
                RaisePC(nameof(SelectedDrive));
                RaisePC(nameof(OverviewTitle));
                RefreshDriveInfo();
            }
        }
        private string _folder;
        private string _extension = "";
        public string OverviewTitle => _folder ?? SelectedDrive;
        public IEnumerable<FolderSizeResult> Tiles => TopFolders.Where(x => x.Size > 0).OrderByDescending(x => x.Size).Take(20);
        public string DriveOverview { get; private set; }
        public ICommand BrowseCommand { get; }
        public ICommand ParentCommand { get; }
        public string ExtensionFilter
        {
            get => _extension;
            set
            {
                if (IsScanning) return;
                _extension = (value ?? "").Trim().TrimStart('.');
                foreach (var file in LargeFiles) file.IsChecked = false;
                RaisePC(nameof(ExtensionFilter));
                RaisePC(nameof(VisibleFiles));
                UpdateLargeSelectedSize();
            }
        }
        public IEnumerable<LargeFileResult> VisibleFiles => LargeFiles.Where(f => _extension.Length == 0 ||
            Path.GetExtension(f.Path).TrimStart('.').Equals(_extension, StringComparison.OrdinalIgnoreCase));

        private async void BrowseFolder(string path)
        {
            if (IsScanning || string.IsNullOrEmpty(path) ||
                !string.Equals(Path.GetPathRoot(path), SelectedDrive, StringComparison.OrdinalIgnoreCase) ||
                !SafeCleanupEngine.IsPlainPath(path, true)) return;
            IsScanning = true;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            try
            {
                var rows = await Task.Run(() => _svc.ScanTopFolders(path, msg => Dispatch(() => Status = msg), token), token);
                token.ThrowIfCancellationRequested();
                TopFolders.Clear();
                foreach (var row in rows) TopFolders.Add(row);
                _folder = path;
                RaisePC(nameof(OverviewTitle));
                RaisePC(nameof(Tiles));
                Status = rows.Count == 0 ? "Empty or inaccessible folder" : $"Showing {rows.Count} entries";
            }
            catch (OperationCanceledException) { Status = "Folder scan cancelled"; }
            catch (Exception ex) { Status = ex.Message; }
            finally { IsScanning = false; }
        }

        public string JunkSelectedStr  { get => _junkSelectedStr;  set { _junkSelectedStr  = value; RaisePC(nameof(JunkSelectedStr));  } }
        public string LargeSelectedStr { get => _largeSelectedStr; set { _largeSelectedStr = value; RaisePC(nameof(LargeSelectedStr)); } }
        public string DupeSelectedStr  { get => _dupeSelectedStr;  set { _dupeSelectedStr  = value; RaisePC(nameof(DupeSelectedStr));  } }
        public string SuggSelectedStr  { get => _suggSelectedStr;  set { _suggSelectedStr  = value; RaisePC(nameof(SuggSelectedStr));  } }

        public string SafeTotalStr   { get => _safeTotalStr;   set { _safeTotalStr   = value; RaisePC(nameof(SafeTotalStr));   } }
        public string ReviewTotalStr { get => _reviewTotalStr; set { _reviewTotalStr = value; RaisePC(nameof(ReviewTotalStr)); } }
        public string LargeCountStr  { get => _largeCountStr;  set { _largeCountStr  = value; RaisePC(nameof(LargeCountStr));  } }
        public string ProgCountStr   { get => _progCountStr;   set { _progCountStr   = value; RaisePC(nameof(ProgCountStr));   } }

        public string[] JunkCategories { get; } =
            { "All", "Temporary", "System", "Browsers", "Developer", "Applications", "Drivers", "Diagnostics" };

        // ── Commands ───────────────────────────────────────────────────────
        public ICommand ScanCommand          { get; }
        public ICommand CancelScanCommand    { get; }
        public ICommand DupScanCommand       { get; }
        public ICommand RefreshDrivesCommand { get; }

        // Junk selection
        public ICommand SelectAllJunkCommand   { get; }
        public ICommand SelectSafeJunkCommand  { get; }
        public ICommand DeselectAllJunkCommand { get; }
        public ICommand DeleteJunkCommand      { get; }

        // Large files selection
        public ICommand SelectAllLargeCommand   { get; }
        public ICommand DeselectAllLargeCommand { get; }
        public ICommand DeleteLargeCommand      { get; }
        public ICommand OpenFileLocationCommand { get; }

        // Duplicates
        public ICommand SelectAllDupesCommand   { get; }
        public ICommand DeselectAllDupesCommand { get; }
        public ICommand DeleteDupesCommand      { get; }

        // Suggestions tab
        public ICommand SelectAllSuggestionsCommand   { get; }
        public ICommand DeselectAllSuggestionsCommand { get; }
        public ICommand DeleteSuggestionsCommand      { get; }

        // Send to Vault Cleaner
        public ICommand SendJunkToVaultCommand  { get; }
        public ICommand SendLargeToVaultCommand { get; }

        // Per-tab rescan (I3)
        public ICommand RescanJunkCommand  { get; }
        public ICommand RescanLargeCommand { get; }
        public ICommand RescanDupesCommand { get; }

        // Export
        public ICommand ExportReportCommand { get; }

        // Callback set by MainWindowViewModel to bridge into Vault Cleaner
        public Action<System.Collections.Generic.IEnumerable<string>> SendPathsToVaultCallback { get; set; }

        // ── Constructor ────────────────────────────────────────────────────
        public DiskAnalyzerViewModel()
        {
            _tick.Tick += (_, _) => RaisePC(nameof(ElapsedText));
            DupRoot = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            BrowseCommand = new RelayCommand<string>(BrowseFolder);
            ParentCommand = new RelayCommand(() => BrowseFolder(Directory.GetParent(OverviewTitle)?.FullName));

            ScanCommand       = new RelayCommand(StartDeepScan,   () => !IsScanning);
            CancelScanCommand = new RelayCommand(CancelScan,       () =>  IsScanning);
            DupScanCommand    = new RelayCommand(StartDupScan,    () => !IsScanning);
            RefreshDrivesCommand = new RelayCommand(PopulateAvailableDrives, () => !IsScanning);

            SelectAllJunkCommand   = new RelayCommand(() => SetJunkChecked(JunkFiltered, true));
            SelectSafeJunkCommand  = new RelayCommand(() => SetJunkChecked(JunkFiltered.Where(j => j.Safe), true));
            DeselectAllJunkCommand = new RelayCommand(() => SetJunkChecked(JunkFiltered, false));
            DeleteJunkCommand      = new RelayCommand(ExecuteDeleteJunk, () => !IsScanning);

            SelectAllLargeCommand   = new RelayCommand(() => SetChecked(VisibleFiles, true));
            DeselectAllLargeCommand = new RelayCommand(() => SetChecked(LargeFiles, false));
            DeleteLargeCommand      = new RelayCommand(ExecuteDeleteLarge, () => !IsScanning);
            OpenFileLocationCommand = new RelayCommand<string>(OpenFileLocation);

            SelectAllDupesCommand   = new RelayCommand(() => SetDupeChecked(true));
            DeselectAllDupesCommand = new RelayCommand(() => SetDupeChecked(false));
            DeleteDupesCommand      = new RelayCommand(ExecuteDeleteDupes, () => !IsScanning);


            SelectAllSuggestionsCommand   = new RelayCommand(() => SetSuggChecked(true));
            DeselectAllSuggestionsCommand = new RelayCommand(() => SetSuggChecked(false));
            DeleteSuggestionsCommand      = new RelayCommand(ExecuteDeleteSuggestions, () => !IsScanning);

            SendJunkToVaultCommand  = new RelayCommand(ExecuteSendJunkToVault,  () => !IsScanning);
            SendLargeToVaultCommand = new RelayCommand(ExecuteSendLargeToVault, () => !IsScanning);

            // Per-tab rescan (I3)
            RescanJunkCommand  = new RelayCommand(RescanJunk,  () => !IsScanning);
            RescanLargeCommand = new RelayCommand(RescanLarge, () => !IsScanning);
            RescanDupesCommand = new RelayCommand(RescanDupes, () => !IsScanning && !string.IsNullOrEmpty(DupRoot));

            // Export
            ExportReportCommand = new RelayCommand(ExportReport, () => !IsScanning);

            PopulateAvailableDrives();
            RefreshDriveInfo();
        }

        // ── Deep scan ─────────────────────────────────────────────────────

        private async void StartDeepScan() => await RefreshScanAsync();

        private async Task RefreshScanAsync(string summary = null)
        {
            if (!AvailableDrives.Contains(SelectedDrive)) { Status = "Refresh disks to select an available drive."; return; }
            IsScanning = true; Progress = 0;
            ClearAll();
            _cts = new CancellationTokenSource();
            long minBytes = ParseMinSize(MinFileSizeLabel);

            try
            {
                var result = await _svc.RunFullScanAsync(
                    minBytes,
                    SelectedDrive,
                    msg => Dispatch(() => Status = msg),
                    pct => Dispatch(() => Progress = pct),
                    _cts.Token, row => Dispatch(() =>
                    {
                        TopFolders.Add(row);
                        RaisePC(nameof(Tiles));
                    }));

                _cts.Token.ThrowIfCancellationRequested();
                Dispatch(() =>
                {
                    TopFolders.Clear();
                    foreach (var r in result.TopFolders) TopFolders.Add(r);
                    RaisePC(nameof(Tiles));
                    foreach (var r in result.JunkTargets)
                    {
                        JunkItems.Add(r);
                        r.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(JunkTarget.IsChecked)) UpdateJunkSelectedSize(); };
                    }
                    foreach (var r in result.LargeFiles)
                    {
                        LargeFiles.Add(r);
                        r.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(LargeFileResult.IsChecked)) UpdateLargeSelectedSize(); };
                    }
                    foreach (var r in result.Programs) Programs.Add(r);

                    // Suggestions tab: clone items to avoid shared-object mutation with JunkItems
                    SuggestionItems.Clear();
                    foreach (var r in result.JunkTargets)
                    {
                        var clone = new JunkTarget
                        {
                            CatalogId = r.CatalogId, RequiredPrivilege = r.RequiredPrivilege, Label = r.Label, FullPath = r.FullPath, Size = r.Size,
                            Safe = r.Safe, Category = r.Category, Note = r.Note,
                            IsFile = r.IsFile, IsChecked = false
                        };
                        clone.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(JunkTarget.IsChecked)) UpdateSuggSelectedSize(); };
                        SuggestionItems.Add(clone);
                    }
                    UpdateSuggSelectedSize();

                    ApplyJunkFilter();

                    SafeTotalStr   = SizeFormatter.Format(result.TotalJunkSafe);
                    ReviewTotalStr = SizeFormatter.Format(result.TotalJunkReview);
                    RaisePC(nameof(VisibleFiles));
                    LargeCountStr  = $"{result.LargeFiles.Count} files";
                    ProgCountStr   = $"{result.Programs.Count} apps";

                    Suggestions = DiskAnalyzerService.BuildSuggestions(result, SelectedDrive);
                    RefreshDriveInfo();
                    Status = summary ?? $"Scan complete ✓ — {result.JunkTargets.Count} junk locations | {result.LargeFiles.Count} large files | {result.Programs.Count} programs";
                });
            }
            catch (OperationCanceledException) { Dispatch(() => Status = "Scan cancelled."); }
            catch (Exception ex) { Status = $"Scan failed: {ex.Message}"; }
            finally { Dispatch(() => IsScanning = false); }
        }

        private void CancelScan() { _cts?.Cancel(); Status = "Cancelling…"; }

        // ── Duplicate scan ─────────────────────────────────────────────────

        private async void StartDupScan()
        {
            if (!Directory.Exists(DupRoot)) { Status = $"Path not found: {DupRoot}"; return; }
            IsScanning = true; DupeRows.Clear(); Progress = 0;
            _cts = new CancellationTokenSource();
            try
            {
                var groups = await _svc.FindDuplicatesAsync(
                    DupRoot, msg => Dispatch(() => Status = msg),
                    pct => Dispatch(() => Progress = pct),
                    _cts.Token);

                long totalWaste = 0;
                Dispatch(() =>
                {
                    int toggle = 0;
                    foreach (var g in groups)
                    {
                        totalWaste += g.WastedSize;
                        bool alt = (toggle++ % 2 == 0);
                        // First file — keep (uncheck by default, IsHeader=true)
                        var header = new DupeRow { GroupId=g.GroupId, IsHeader=true, IsDupe=false,
                            FilePath=g.Files[0], FileSize=g.FileSize, Hash=g.Hash,
                            WastedInfo=$"Wasted: {g.WastedStr}", IsChecked=false };
                        DupeRows.Add(header);
                        // Phase 1: destructive selections always require an explicit user choice.
                        foreach (var f in g.Files.Skip(1))
                        {
                            var row = new DupeRow { GroupId=g.GroupId, IsHeader=false, IsDupe=true,
                                FilePath=f, FileSize=g.FileSize, Hash="(duplicate)",
                                WastedInfo="", IsChecked=false };
                            row.PropertyChanged += (s,e) => { if (e.PropertyName==nameof(DupeRow.IsChecked)) UpdateDupeSelectedSize(); };
                            DupeRows.Add(row);
                        }
                    }
                    UpdateDupeSelectedSize();
                    Status = groups.Count > 0
                        ? $"Found {groups.Count} duplicate groups — {SizeFormatter.Format(totalWaste)} potentially duplicated. Review and select files manually."
                        : "No duplicates found.";
                    Progress = 100;
                });
            }
            catch (OperationCanceledException) { Dispatch(() => Status = "Duplicate scan cancelled."); }
            finally { Dispatch(() => IsScanning = false); }
        }

        // ── DELETE: Junk ───────────────────────────────────────────────────

        private async void ExecuteDeleteJunk()
        {
            var selected = JunkFiltered.Where(j => j.IsChecked).ToList();
            if (selected.Count == 0) { Status = "No items checked — tick checkboxes first."; return; }

            var preview = _svc.PreviewJunk(selected);
            if (!EnsurePreviewCanProceed(preview)) return;

            IsScanning = true;
            _cts = new CancellationTokenSource();
            try
            {
                var cleanup = await _svc.DeleteJunkAsync(selected, m => Dispatch(() => Status = m), _cts.Token);
                if (_cts.IsCancellationRequested) { InvalidateResults(); Status = "Cleanup cancelled"; return; }
                string outcome = $"Moved {cleanup.DeletedCount} items ({cleanup.BytesFreedStr}). Failed or partial: {cleanup.FailedCount}.";
                await RefreshScanAsync(outcome);
            }
            catch (OperationCanceledException) { Dispatch(() => Status = "Deletion cancelled."); }
            finally { Dispatch(() => IsScanning = false); }
        }

        // ── DELETE: Large files ────────────────────────────────────────────

        private async void ExecuteDeleteLarge()
        {
            var selected = LargeFiles.Where(f => f.IsChecked).ToList();
            if (selected.Count == 0) { Status = "No files checked — tick checkboxes first."; return; }

            var preview = _svc.PreviewFiles(selected.Select(file => file.Path), "User-selected large file");
            if (!EnsurePreviewCanProceed(preview)) return;
            string msg = BuildPreviewMessage(preview, "Move selected files to the Recycle Bin?");

            if (MessageBox.Show(msg, "Confirm File Deletion", MessageBoxButton.YesNo,
                    MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

            IsScanning = true;
            _cts = new CancellationTokenSource();
            try
            {
                var cleanup = await _svc.DeleteLargeFilesAsync(selected, m => Dispatch(() => Status = m), _cts.Token);
                if (_cts.IsCancellationRequested) { InvalidateResults(); Status = "Cleanup cancelled"; return; }
                string outcome = $"Moved {cleanup.DeletedCount} items ({cleanup.BytesFreedStr}). Failed or partial: {cleanup.FailedCount}.";
                await RefreshScanAsync(outcome);
            }
            catch (OperationCanceledException) { Dispatch(() => Status = "Deletion cancelled."); }
            finally { Dispatch(() => IsScanning = false); }
        }

        // ── DELETE: Duplicates ─────────────────────────────────────────────

        private async void ExecuteDeleteDupes()
        {
            var selected = DupeRows.Where(r => r.IsDupe && r.IsChecked).ToList();
            if (selected.Count == 0) { Status = "No duplicate files checked."; return; }

            var preview = _svc.PreviewFiles(selected.Select(row => row.FilePath), "User-confirmed duplicate");
            if (!EnsurePreviewCanProceed(preview)) return;
            string msg = BuildPreviewMessage(preview,
                "Move selected duplicate files to the Recycle Bin? The first file in each group is kept.");

            if (MessageBox.Show(msg, "Confirm Duplicate Deletion", MessageBoxButton.YesNo,
                    MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

            IsScanning = true;
            _cts = new CancellationTokenSource();
            try
            {
                var cleanup = await _svc.DeleteDupesAsync(DupeRows, m => Dispatch(() => Status = m), _cts.Token);
                if (_cts.IsCancellationRequested) { InvalidateResults(); Status = "Cleanup cancelled"; return; }
                string outcome = $"Moved {cleanup.DeletedCount} items ({cleanup.BytesFreedStr}). Failed or partial: {cleanup.FailedCount}.";
                await RefreshScanAsync(outcome);
            }
            catch (OperationCanceledException) { Dispatch(() => Status = "Deletion cancelled."); }
            finally { Dispatch(() => IsScanning = false); }
        }

        // ── Selection helpers ──────────────────────────────────────────────

        private void SetJunkChecked(System.Collections.Generic.IEnumerable<JunkTarget> items, bool value)
        {
            foreach (var j in items) j.IsChecked = value;
            UpdateJunkSelectedSize();
        }

        private void SetChecked<T>(IEnumerable<T> col, bool value) where T : SelectableItem
        {
            foreach (var item in col) item.IsChecked = value;
        }

        private void SetDupeChecked(bool value)
        {
            foreach (var row in DupeRows.Where(r => r.IsDupe)) row.IsChecked = value;
            UpdateDupeSelectedSize();
        }

        private void UpdateJunkSelectedSize()
        {
            long total = JunkFiltered.Where(j => j.IsChecked).Sum(j => j.Size);
            int  count = JunkFiltered.Count(j => j.IsChecked);
            JunkSelectedStr = count > 0
                ? $"{count} item(s) checked — {SizeFormatter.Format(total)} selected for recycling"
                : "0 items selected";
        }

        private void UpdateLargeSelectedSize()
        {
            long total = LargeFiles.Where(f => f.IsChecked).Sum(f => f.Size);
            int  count = LargeFiles.Count(f => f.IsChecked);
            LargeSelectedStr = count > 0
                ? $"{count} file(s) checked — {SizeFormatter.Format(total)} selected for recycling"
                : "0 files selected";
        }

        private void UpdateDupeSelectedSize()
        {
            long total = DupeRows.Where(r => r.IsDupe && r.IsChecked).Sum(r => r.FileSize);
            int  count = DupeRows.Count(r => r.IsDupe && r.IsChecked);
            DupeSelectedStr = count > 0
                ? $"{count} duplicate(s) checked — {SizeFormatter.Format(total)} selected for recycling"
                : "0 duplicates selected";
        }

        // ── Filter ────────────────────────────────────────────────────────

        private void ApplyJunkFilter()
        {
            JunkFiltered.Clear();
            foreach (var j in JunkItems)
                if (_junkFilter == "All" || j.Category == _junkFilter)
                    JunkFiltered.Add(j);
            UpdateJunkSelectedSize();
        }

        // ── Misc ──────────────────────────────────────────────────────────

        private void PopulateAvailableDrives()
        {
            string previousSelection = SelectedDrive;
            InvalidateResults();
            AvailableDrives.Clear();
            foreach (var drive in System.IO.DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.IsReady &&
                        (drive.DriveType == DriveType.Fixed || drive.DriveType == DriveType.Removable))
                        AvailableDrives.Add(drive.RootDirectory.FullName);
                }
                catch { }
            }
            if (AvailableDrives.Count > 0)
            {
                string systemDrive = Path.GetPathRoot(Environment.SystemDirectory);
                SelectedDrive = AvailableDrives.Contains(previousSelection)
                    ? previousSelection
                    : AvailableDrives.Contains(systemDrive) ? systemDrive : AvailableDrives[0];
            }
        }

        private void ExecuteSendJunkToVault()
        {
            var paths = JunkFiltered.Where(j => j.IsChecked).Select(j => j.FullPath).ToList();
            if (paths.Count == 0) { Status = "No items checked — tick checkboxes first."; return; }
            SendPathsToVaultCallback?.Invoke(paths);
            Status = $"{paths.Count} path(s) sent to Vault Cleaner custom folders.";
            MessageBox.Show(
                $"Sent {paths.Count} folder path(s) to the Vault Cleaner tab.\n\nSwitch to 🧹 VAULT CLEANER and run \"INITIATE CLEANUP PROTOCOL\" to delete them.",
                "Sent to Vault Cleaner", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        public Func<string, bool> QueueFile { get; set; }

        private void ExecuteSendLargeToVault()
        {
            var paths = LargeFiles.Where(f => f.IsChecked).Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (paths.Count == 0) { Status = "No files checked — tick checkboxes first."; return; }
            int added = paths.Count(path => QueueFile?.Invoke(path) == true);
            Status = $"Queued {added} of {paths.Count} files. See Vault Cleaner log for blocked paths.";
        }

        // ── Suggestions tab helpers ──────────────────────────────────────

        private void SetSuggChecked(bool value)
        {
            // Only allow checking safe items
            foreach (var j in SuggestionItems)
                if (j.Safe || !value)  // can always uncheck; only safe items get checked
                    j.IsChecked = value;
            UpdateSuggSelectedSize();
        }

        private void UpdateSuggSelectedSize()
        {
            long total = SuggestionItems.Where(j => j.IsChecked && j.Safe).Sum(j => j.Size);
            int  count = SuggestionItems.Count(j => j.IsChecked && j.Safe);
            SuggSelectedStr = count > 0
                ? $"{count} item(s) checked — {SizeFormatter.Format(total)} selected for recycling"
                : "0 items selected";
        }

        private async void ExecuteDeleteSuggestions()
        {
            // Only delete safe items that are checked
            var selected = SuggestionItems.Where(j => j.IsChecked && j.Safe).ToList();
            if (selected.Count == 0) { Status = "No recommended items selected. Review and select targets explicitly."; return; }

            var preview = _svc.PreviewJunk(selected);
            if (!EnsurePreviewCanProceed(preview)) return;

            IsScanning = true;
            _cts = new CancellationTokenSource();
            try
            {
                var cleanup = await _svc.DeleteJunkAsync(selected, m => Dispatch(() => Status = m), _cts.Token);
                if (_cts.IsCancellationRequested) { InvalidateResults(); Status = "Cleanup cancelled"; return; }
                string outcome = $"Moved {cleanup.DeletedCount} items ({cleanup.BytesFreedStr}). Failed or partial: {cleanup.FailedCount}.";
                await RefreshScanAsync(outcome);
            }
            catch (OperationCanceledException) { Dispatch(() => Status = "Deletion cancelled."); }
            finally { Dispatch(() => IsScanning = false); }
        }

        private static string BuildPreviewMessage(
            IReadOnlyList<CleanupPreviewItem> preview,
            string question)
        {
            var allowed = preview.Where(item => item.IsAllowed).ToList();
            var blocked = preview.Where(item => !item.IsAllowed).ToList();
            long estimatedBytes = allowed.Sum(item => item.EstimatedBytes);

            string message = $"{question}\n\nAllowed: {allowed.Count} item(s), approximately {SizeFormatter.Format(estimatedBytes)}\n"
                           + string.Join("\n", allowed.Take(8).Select(item => $"  • {item.Target.DisplayName}\n    {item.CanonicalPath}"))
                           + (allowed.Count > 8 ? $"\n  … and {allowed.Count - 8} more" : "");

            if (blocked.Count > 0)
            {
                message += $"\n\nBlocked by safety policy: {blocked.Count}\n"
                         + string.Join("\n", blocked.Take(5).Select(item =>
                             $"  • {item.Target.DisplayName}: {item.ValidationMessage}"));
            }

            return message + "\n\nDeletion is recoverable from the Recycle Bin.";
        }

        private static bool EnsurePreviewCanProceed(IReadOnlyList<CleanupPreviewItem> preview)
        {
            if (preview.Any(item => item.IsAllowed)) return true;

            MessageBox.Show(
                BuildPreviewMessage(preview, "No selected target passed the cleanup safety policy."),
                "Cleanup Blocked",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }

        public void InvalidateResults()
        {
            ClearAll();
            RefreshDriveInfo();
            Progress = 0;
            Status = "Scan to refresh results.";
        }

        private void ClearAll()
        {
            SafeTotalStr = ReviewTotalStr = LargeCountStr = ProgCountStr = "-";
            Suggestions = string.Empty;
            _folder = null;
            RaisePC(nameof(OverviewTitle));
            TopFolders.Clear();
            RaisePC(nameof(Tiles));
            JunkItems.Clear(); JunkFiltered.Clear();
            LargeFiles.Clear(); RaisePC(nameof(VisibleFiles)); Programs.Clear(); DupeRows.Clear(); SuggestionItems.Clear();
            JunkSelectedStr  = "0 B selected";
            LargeSelectedStr = "0 B selected";
            DupeSelectedStr  = "0 B selected";
            SuggSelectedStr  = "0 B selected";
        }

        public void RefreshDriveInfo()
        {
            try
            {
                var summaries = new List<string>();
                foreach (var root in AvailableDrives)
                {
                    try
                    {
                        var volume = new System.IO.DriveInfo(root);
                        summaries.Add($"{root} {SizeFormatter.Format(volume.TotalFreeSpace)} free of {SizeFormatter.Format(volume.TotalSize)}");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { summaries.Add($"{root} unavailable"); }
                }
                DriveOverview = string.Join("     |     ", summaries);
                RaisePC(nameof(DriveOverview));
                string drive = _selectedDrive;
                var d = new System.IO.DriveInfo(drive);
                double free  = d.TotalFreeSpace / 1073741824.0;
                double total = d.TotalSize          / 1073741824.0;
                double pct   = (total - free) / total * 100;
                DriveInfo = $"{drive.TrimEnd('\\')}   {free:F1} GB FREE  /  {total:F1} GB TOTAL   ({pct:F1}% USED)";
                DriveUsedPct = pct;
            }
            catch
            {
                DriveInfo = $"{_selectedDrive} — unable to read drive info";
                DriveUsedPct = 0;
            }
        }

        private long ParseMinSize(string label)
        {
            if (label == "10 MB")  return 10L  * 1024 * 1024;
            if (label == "50 MB")  return 50L  * 1024 * 1024;
            if (label == "500 MB") return 500L * 1024 * 1024;
            if (label == "1 GB")   return 1L   * 1024 * 1024 * 1024;
            if (label == "2 GB")   return 2L   * 1024 * 1024 * 1024;
            if (label == "5 GB")   return 5L   * 1024 * 1024 * 1024;
            if (label == "10 GB")  return 10L  * 1024 * 1024 * 1024;
            if (label == "20 GB")  return 20L  * 1024 * 1024 * 1024;
            if (label == "50 GB")  return 50L  * 1024 * 1024 * 1024;
            return 100L * 1024 * 1024;
        }

        private void OpenFileLocation(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { Process.Start("explorer.exe", $"/select,\"{path}\""); } catch { }
        }

        // ── Per-tab rescan (I3) ────────────────────────────────────────────

        private async void RescanJunk()
        {
            IsScanning = true; Progress = 0;
            JunkItems.Clear(); JunkFiltered.Clear(); SuggestionItems.Clear();
            _cts = new CancellationTokenSource();
            long minBytes = ParseMinSize(MinFileSizeLabel);
            try
            {
                var result = await _svc.RunFullScanAsync(
                    minBytes, SelectedDrive,
                    msg => Dispatch(() => Status = msg),
                    pct => Dispatch(() => Progress = pct),
                    _cts.Token);

                Dispatch(() =>
                {
                    foreach (var r in result.JunkTargets)
                    {
                        JunkItems.Add(r);
                        r.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(JunkTarget.IsChecked)) UpdateJunkSelectedSize(); };
                    }
                    foreach (var r in result.JunkTargets)
                    {
                        var clone = new JunkTarget
                        {
                            CatalogId = r.CatalogId, RequiredPrivilege = r.RequiredPrivilege, Label = r.Label, FullPath = r.FullPath, Size = r.Size,
                            Safe = r.Safe, Category = r.Category, Note = r.Note,
                            IsFile = r.IsFile, IsChecked = false
                        };
                        clone.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(JunkTarget.IsChecked)) UpdateSuggSelectedSize(); };
                        SuggestionItems.Add(clone);
                    }
                    ApplyJunkFilter();
                    UpdateSuggSelectedSize();
                    SafeTotalStr = SizeFormatter.Format(result.TotalJunkSafe);
                    ReviewTotalStr = SizeFormatter.Format(result.TotalJunkReview);
                    Status = $"Junk rescan complete ✓ — {result.JunkTargets.Count} locations found";
                });
            }
            catch (OperationCanceledException) { Dispatch(() => Status = "Rescan cancelled."); }
            catch (Exception ex) { Status = ex.Message; }
            finally { Dispatch(() => IsScanning = false); }
        }

        private async void RescanLarge()
        {
            IsScanning = true; Progress = 0;
            LargeFiles.Clear(); RaisePC(nameof(VisibleFiles));
            _cts = new CancellationTokenSource();
            long minBytes = ParseMinSize(MinFileSizeLabel);
            try
            {
                var result = await _svc.RunFullScanAsync(
                    minBytes, SelectedDrive,
                    msg => Dispatch(() => Status = msg),
                    pct => Dispatch(() => Progress = pct),
                    _cts.Token);

                Dispatch(() =>
                {
                    foreach (var r in result.LargeFiles)
                    {
                        LargeFiles.Add(r);
                        r.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(LargeFileResult.IsChecked)) UpdateLargeSelectedSize(); };
                    }
                    RaisePC(nameof(VisibleFiles));
                    LargeCountStr = $"{result.LargeFiles.Count} files";
                    Status = $"Large files rescan complete ✓ — {result.LargeFiles.Count} files found";
                });
            }
            catch (OperationCanceledException) { Dispatch(() => Status = "Rescan cancelled."); }
            catch (Exception ex) { Status = ex.Message; }
            finally { Dispatch(() => IsScanning = false); }
        }

        private void RescanDupes()
        {
            StartDupScan();
        }

        // ── Export report ──────────────────────────────────────────────────

        private void ExportReport()
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"VaultCleaner_Report_{DateTime.Now:yyyyMMdd_HHmmss}",
                DefaultExt = ".txt",
                Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*"
            };

            if (dlg.ShowDialog() != true) return;

            var sb = new StringBuilder();
            sb.AppendLine("════════════════════════════════════════════════");
            sb.AppendLine("   SOFTCURSE VAULT CLEANER — SCAN REPORT");
            sb.AppendLine($"   Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine("════════════════════════════════════════════════");
            sb.AppendLine();

            // Drive info
            sb.AppendLine($"Drive: {DriveInfo}");
            sb.AppendLine(DriveOverview);
            sb.AppendLine(ElapsedText);
            sb.AppendLine($"Folder: {OverviewTitle} (allocated sizes, hard links counted once per view)");
            foreach (var row in TopFolders) sb.AppendLine($"{row.FullPath}  {row.SizeStr}  {row.Note}");
            sb.AppendLine();

            // Junk
            sb.AppendLine($"── JUNK ITEMS ({JunkItems.Count}) ──");
            foreach (var j in JunkItems)
                sb.AppendLine($"  [{(j.Safe ? "SAFE" : "REVIEW")}] {j.Label,-40} {j.SizeStr,12}  {j.FullPath}");
            sb.AppendLine();

            // Large files
            sb.AppendLine($"── LARGE FILES ({LargeFiles.Count}) ──");
            foreach (var f in LargeFiles)
                sb.AppendLine($"  {f.SizeStr,12}  {f.Path}");
            sb.AppendLine();

            // Duplicates
            if (DupeRows.Count > 0)
            {
                sb.AppendLine($"── DUPLICATES ({DupeRows.Count(r => r.IsDupe)} duplicate files) ──");
                foreach (var r in DupeRows)
                {
                    string prefix = r.IsHeader ? "[KEEP]" : "[DUPE]";
                    sb.AppendLine($"  {prefix} {SizeFormatter.Format(r.FileSize),12}  {r.FilePath}");
                }
                sb.AppendLine();
            }

            // Summary
            sb.AppendLine("── SUMMARY ──");
            sb.AppendLine($"  Safe junk total:   {SafeTotalStr}");
            sb.AppendLine($"  Review junk total: {ReviewTotalStr}");
            sb.AppendLine($"  Large files:       {LargeCountStr}");
            sb.AppendLine($"  Programs:          {ProgCountStr}");

            try
            {
                File.WriteAllText(dlg.FileName, sb.ToString());
                Status = $"Report exported to {dlg.FileName}";
                MessageBox.Show($"Report saved to:\n{dlg.FileName}", "Export Complete",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Status = $"Export failed: {ex.Message}";
                MessageBox.Show($"Export failed:\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void Dispatch(Action a) =>
            System.Windows.Application.Current?.Dispatcher?.Invoke(a);

        private static void Raise(ICommand cmd)
        {
            if (cmd is RelayCommand rc) rc.RaiseCanExecuteChanged();
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void RaisePC(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }
}
