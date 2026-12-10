using Microsoft.Win32;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;

namespace SoftcurseVaultCleaner
{
    public class StartupProgItem : INotifyPropertyChanged
    {
        private bool _isChecked;
        public bool IsChecked
        {
            get => _isChecked;
            set { if (_isChecked != value) { _isChecked = value; OnPropertyChanged(nameof(IsChecked)); } }
        }

        public string Name { get; set; }
        public string Path { get; set; }
        public bool Disabled { get; set; }
        public string State => Disabled ? "Disabled" : "Registered";
        public string Company { get; set; } = "Unknown";
        public string Location { get; set; } // "HKCU", "HKLM", "Startup Folder"

        // For deletion
        public string RegistryKey { get; set; }
        public string RegistryValueName { get; set; }
        public string ShortcutPath { get; set; }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public class RegistryIssueItem : INotifyPropertyChanged
    {
        private bool _isChecked;
        public bool IsChecked
        {
            get => _isChecked;
            set { if (_isChecked != value) { _isChecked = value; OnPropertyChanged(nameof(IsChecked)); } }
        }

        public string Type { get; set; }        // e.g. "MUICache", "Run Key"
        public string ProblemData { get; set; } // The missing file path
        
        // For deletion
        public string RegistryKey { get; set; }
        public string RegistryValueName { get; set; }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public class AutoTuneViewModel : INotifyPropertyChanged
    {
        public ObservableCollection<StartupProgItem> StartupItems { get; set; } = new ObservableCollection<StartupProgItem>();
        public ObservableCollection<RegistryIssueItem> RegistryIssues { get; set; } = new ObservableCollection<RegistryIssueItem>();

        private string _status = "Standby";
        public string Status
        {
            get => _status;
            set { if (_status != value) { _status = value; OnPropertyChanged(nameof(Status)); } }
        }

        private bool _isScanning = false;
        public bool IsScanning
        {
            get => _isScanning;
            set { if (_isScanning != value) { _isScanning = value; OnPropertyChanged(nameof(IsScanning)); } }
        }

        // Commands
        public ICommand ScanStartupCommand { get; }
        public ICommand ToggleCommand { get; }
        public ICommand ScanRegistryCommand { get; }
        public StartupProgItem SelectedStartup { get; set; }
        private string _query = "";
        public string Query
        {
            get => _query;
            set { _query = value ?? ""; StartupView.Refresh(); }
        }
        public ICollectionView StartupView { get; }
        public AutoTuneViewModel()
        {
            ScanStartupCommand = new RelayCommand(async () => await ScanStartupAsync(), () => !IsScanning);
            StartupView = System.Windows.Data.CollectionViewSource.GetDefaultView(StartupItems);
            StartupView.Filter = item => item is StartupProgItem row &&
                $"{row.Name} {row.Path} {row.Company} {row.Location}".Contains(_query, StringComparison.OrdinalIgnoreCase);
            ToggleCommand = new RelayCommand(async () => await ToggleAsync(), () => !IsScanning &&
                SelectedStartup?.Location is "Current user · Run" or "Current user · Backup");
            ScanRegistryCommand = new RelayCommand(async () => await ScanRegistryAsync(), () => !IsScanning);
        }

        // ═══════════════════════════════════════════════════════════════
        //  STARTUP MANAGER
        // ═══════════════════════════════════════════════════════════════
        private async Task ScanStartupAsync()
        {
            IsScanning = true;
            Status = "Scanning startup locations...";
            StartupItems.Clear();

            await Task.Run(() =>
            {
                // 1. HKCU Run
                ScanRegistryRunKey(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", "Current user · Run");
                ScanRegistryRunKey(Registry.CurrentUser, StartupRegistration.Backup, "Current user · Backup");
                ScanRegistryRunKey(Registry.LocalMachine, StartupRegistration.Run, "All users · Run");
                ScanStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "All users · Startup folder");
                
                // 2. User Startup Folder
                ScanStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Current user · Startup folder");
            });

            Status = $"Scanned {StartupItems.Count} startup programs.";
            IsScanning = false;
            CommandManager.InvalidateRequerySuggested();
        }

        private void ScanRegistryRunKey(RegistryKey root, string subKeyPath, string locationName)
        {
            try
            {
                using (RegistryKey key = root.OpenSubKey(subKeyPath, false))
                {
                    if (key != null)
                    {
                        foreach (string valueName in key.GetValueNames())
                        {
                            if (key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string rawPath) continue;
                            string executable = StartupRegistration.LocalExecutable(rawPath);
                            string company = "Unknown";
                            try { if (File.Exists(executable)) company = FileVersionInfo.GetVersionInfo(executable).CompanyName ?? "Unknown"; }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }

                            App.Current.Dispatcher.Invoke(() =>
                            {
                                StartupItems.Add(new StartupProgItem
                                {
                                    Name = valueName,
                                    Company = company, Disabled = subKeyPath == StartupRegistration.Backup,
                                    Path = rawPath,
                                    Location = locationName,
                                    RegistryKey = $@"{root.Name}\{subKeyPath}",
                                    RegistryValueName = valueName
                                });
                            });
                        }
                    }
                }
            }
            catch (Exception ex) { Debug.WriteLine($"Error scanning {root.Name}: {ex.Message}"); }
        }

        private void ScanStartupFolder(string folderPath, string locationName)
        {
            try
            {
                if (Directory.Exists(folderPath))
                {
                    foreach (string file in Directory.GetFiles(folderPath, "*.*"))
                    {
                        if (file.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)) continue;

                        App.Current.Dispatcher.Invoke(() =>
                        {
                            StartupItems.Add(new StartupProgItem
                            {
                                Name = Path.GetFileNameWithoutExtension(file),
                                Path = file,
                                Location = locationName,
                                ShortcutPath = file
                            });
                        });
                    }
                }
            }
            catch { }
        }

        private async Task ToggleAsync()
        {
            var item = SelectedStartup;
            if (item == null || item.Location is not ("Current user · Run" or "Current user · Backup")) return;
            string action = item.Disabled ? "Restore" : "Disable";
            if (System.Windows.MessageBox.Show($"{action} {item.Name} for the current account?\n\n{item.Path}",
                "Startup Manager", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question,
                System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes) return;
            try
            {
                using var source = Registry.CurrentUser.OpenSubKey(item.Disabled ? StartupRegistration.Backup : StartupRegistration.Run, true);
                if (source == null) throw new IOException("The startup source is unavailable.");
                using var destination = Registry.CurrentUser.CreateSubKey(item.Disabled ? StartupRegistration.Run : StartupRegistration.Backup);
                StartupRegistration.Move(source, destination, item.Name, item.Path);
                await ScanStartupAsync();
                Status = $"{item.Name} {(item.Disabled ? "restored" : "disabled")} for the current account.";
            }
            catch (Exception ex) { Status = ex.Message; }
        }

        private async Task ScanRegistryAsync()
        {
            IsScanning = true;
            Status = "Scanning registry for missing files...";
            RegistryIssues.Clear();

            await Task.Run(() =>
            {
                // Only the current user's Run key is writable in standard-user mode.
                ScanMissingPathsInKey(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", "HKCU Run Key");
            });

            Status = $"Found {RegistryIssues.Count} invalid registry items.";
            IsScanning = false;
            CommandManager.InvalidateRequerySuggested();
        }

        private static bool IsMissing(string path)
        {
            try { _ = File.GetAttributes(path); return false; }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }

        private void ScanMissingPathsInKey(RegistryKey root, string subKeyPath, string typeName)
        {
            try
            {
                using (RegistryKey key = root.OpenSubKey(subKeyPath, false))
                {
                    if (key != null)
                    {
                        foreach (string valName in key.GetValueNames())
                        {
                            if (valName == "LanguageChoice" || valName.Contains("@")) continue; // Skip non-paths

                            string possiblePath = StartupRegistration.LocalExecutable(key.GetValue(valName) as string);
                            if (possiblePath.Length > 0)
                            {
                                if (IsMissing(possiblePath))
                                {
                                    App.Current.Dispatcher.Invoke(() =>
                                    {
                                        RegistryIssues.Add(new RegistryIssueItem
                                        {
                                            Type = typeName,
                                            ProblemData = possiblePath,
                                            RegistryKey = $@"{root.Name}\{subKeyPath}",
                                            RegistryValueName = valName
                                        });
                                    });
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { Debug.WriteLine($"Error scanning Registry {typeName}: {ex.Message}"); }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }
}
