using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using DlssgSwapper.App.Configuration;
using DlssgSwapper.App.Mvvm;
using DlssgSwapper.App.Views;
using DlssgSwapper.Core.Configuration;
using DlssgSwapper.Core.Diagnostics;
using DlssgSwapper.Core.Games;
using DlssgSwapper.Core.Hardware;
using DlssgSwapper.Core.Payloads;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace DlssgSwapper.App.ViewModels;

public enum VerificationSeverity
{
    Neutral,
    Success,
    Caution,
}

public sealed record VerificationReport(string Headline, IReadOnlyList<string> Lines, VerificationSeverity Severity = VerificationSeverity.Neutral);

public enum AppSection
{
    Games,
    Install,
    Settings,
    About,
}

public sealed class GameProfileViewModel : ObservableObject
{
    public GameProfileViewModel(
        GameProfile profile,
        InstallInspection inspection,
        Action<GameProfileViewModel> configure,
        Func<GameProfileViewModel, Task> remove)
    {
        Profile = profile;
        Inspection = inspection;
        ConfigureCommand = new RelayCommand(() => configure(this));
        RemoveCommand = new AsyncRelayCommand(() => remove(this));
    }

    public GameProfile Profile { get; set; }
    public InstallInspection Inspection { get; set; }

    public RelayCommand ConfigureCommand { get; }
    public AsyncRelayCommand RemoveCommand { get; }

    public void Update(GameProfile profile, InstallInspection inspection)
    {
        Profile = profile;
        Inspection = inspection;
        OnPropertyChanged(string.Empty);
    }

    public string Name => Profile.Name;
    public string ExecutablePath => Profile.ExecutablePath;
    public string ExecutableDirectory => Path.GetDirectoryName(Profile.ExecutablePath) ?? "";
    public string SourceName => Profile.Source == GameSource.Steam ? "Steam" : "Manual";
    public InstallKind InstallKind => Inspection.Kind;

    public string InstallState => Inspection.Kind switch
    {
        InstallKind.Installed => "Installed",
        InstallKind.Partial => "Partial",
        _ => "Not installed",
    };

    public string InstallSummary => Inspection.Kind switch
    {
        InstallKind.Installed when Inspection.OutdatedLayout =>
            $"0.3.x install detected ({Inspection.InstalledEntryPoint?.FileName ?? ""}) - a reinstall is needed",
        InstallKind.Installed when Inspection.OutdatedProxy =>
            $"Outdated proxy {Inspection.InstalledEntryPoint?.FileName ?? ""} from a previous release - reinstall to update",
        InstallKind.Installed =>
            $"Installed {Inspection.InstalledVersion?.Version ?? "?"} via {Inspection.InstalledEntryPoint?.FileName ?? "?"}",
        InstallKind.Partial => "Partial install (proxy, INI or dlssg_sm86 missing)",
        _ => "Not installed",
    };
}

public sealed record EntryPointOption(PayloadEntryPoint EntryPoint, bool IsPresent)
{
    public string DisplayName => EntryPoint.FileName;

    public string Note => IsPresent
        ? "A file with this name already exists in the game folder"
        : EntryPoint.Note ?? "";
}

// ComboBox entries for the settings that come from enums: the INI value must keep the exact
// spelling the mod expects, so the label and the value are kept apart.
public sealed record EngineOption(FrameGenEngine Value, string Label, string Note);

public sealed record PresetOption(FrameGenPreset Value, string Label, string Note);

public sealed record DlssModeOption(DlssAccelerationMode Value, string Label, string Note);

public sealed record XeSSModeOption(XeSSAccelerationMode Value, string Label, string Note);

public sealed record SuperResolutionOption(SuperResolutionMode Value, string Label, string Note);

public sealed record RayReconstructionOption(RayReconstructionMode Value, string Label, string Note);

public sealed class MainViewModel : ObservableObject
{
    private readonly ProfileStore _store = ProfileStore.OpenDefault();
    private readonly PayloadCatalog _catalog;
    private readonly InstallationService _service;
    private readonly AppSettings _settings = AppSettings.Load();

    private GameProfileViewModel? _selectedProfile;
    private PayloadVersion? _selectedVersion;
    private EntryPointOption? _selectedEntryPoint;
    private bool _enabled = true;
    private int _selectedOptimized = 1;
    private FrameGenPreset _selectedPreset = FrameGenPreset.A;
    private FrameGenEngine _selectedEngine = FrameGenEngine.Dlss;
    private int _selectedMaxFrames = 3;
    private DlssAccelerationMode _selectedDlssMode = DlssAccelerationMode.Quality;
    private XeSSAccelerationMode _selectedXeSSMode = XeSSAccelerationMode.Quality;
    private SuperResolutionMode _selectedSuperResolutionMode = SuperResolutionMode.Off;
    private RayReconstructionMode _selectedRayReconstructionMode = RayReconstructionMode.Off;
    private int _selectedLoggingLevel = 1;
    private bool _overwriteForeign;
    private string _gpuSummary = "Detecting GPU…";
    private string _gpuWarning = "";
    private bool _gpuSupported = true;
    private string _statusText = "Add or select a game to begin.";
    private string _entryPointHint = "";
    private VerificationReport? _verification;

    public MainViewModel()
    {
        _catalog = PayloadCatalog.Load(Path.Combine(AppContext.BaseDirectory, "payloads"));
        _service = new InstallationService(_catalog);
        _overwriteForeign = _settings.DefaultOverwriteForeign;

        Versions = new ObservableCollection<PayloadVersion>(_catalog.InstallableVersions);
        MaxFrames = new ObservableCollection<int>();
        OptimizedTiers = new ObservableCollection<int> { 0, 1, 2, 3 };
        Presets = new ObservableCollection<PresetOption>
        {
            new(FrameGenPreset.A, "A", "UI recomposition off, FG Lite off (factory default)"),
            new(FrameGenPreset.B, "B", "UI recomposition on; needs a HUD-less image and a UI plane from the game"),
            new(FrameGenPreset.C, "C — FG Lite", "About a third less GPU time per generated frame, slightly lower image quality"),
        };
        Engines = new ObservableCollection<EngineOption>
        {
            new(FrameGenEngine.Dlss, "DLSS", "NVIDIA's DLSS-G model on this project's SM86/SM75 kernels"),
            new(FrameGenEngine.XeSS, "XeSS", "Intel's XeSS-FG (2X–4X; 1 = model 18, 2/3/0 = model 15); slower than DLSS at 4K on RTX 30"),
        };
        DlssModeOptions = new ObservableCollection<DlssModeOption>
        {
            new(DlssAccelerationMode.Quality, "Quality", "Bit-exact kernels (factory default)"),
            new(DlssAccelerationMode.Performance, "Performance", "INT8 2:4 sparse + zero-candidate fast path; lower VRAM, not bit-identical"),
        };
        XeSSModeOptions = new ObservableCollection<XeSSModeOption>
        {
            new(XeSSAccelerationMode.Quality, "Quality", "Bit-exact kernels (factory default)"),
            new(XeSSAccelerationMode.Performance, "Performance", "INT8 sparse + half-resolution fast path; lower VRAM, not bit-identical"),
        };
        SuperResolutionModeOptions = new ObservableCollection<SuperResolutionOption>
        {
            new(SuperResolutionMode.Off, "Off", "Not touched (factory default)"),
            new(SuperResolutionMode.AutoPerf, "Auto-PERF", "Accelerate Performance / Ultra Performance only, Performance kernels"),
            new(SuperResolutionMode.AutoInt8, "Auto-INT8", "Accelerate Performance / Ultra Performance only, Precision kernels"),
            new(SuperResolutionMode.MPerf, "M-PERF", "Pin preset M on every mode, Performance kernels"),
            new(SuperResolutionMode.LPerf, "L-PERF", "Pin preset L on every mode, Performance kernels"),
            new(SuperResolutionMode.MInt8, "M-INT8", "Pin preset M on every mode, Precision INT8 kernels"),
            new(SuperResolutionMode.LInt8, "L-INT8", "Pin preset L on every mode, Precision INT8 kernels"),
            new(SuperResolutionMode.MFp16, "M-FP16", "Preset M on NVIDIA's own kernels (A/B control)"),
            new(SuperResolutionMode.LFp16, "L-FP16", "Preset L on NVIDIA's own kernels (A/B control)"),
        };
        RayReconstructionModeOptions = new ObservableCollection<RayReconstructionOption>
        {
            new(RayReconstructionMode.Off, "Off", "Not touched (factory default)"),
            new(RayReconstructionMode.Mixed, "Mixed", "Precision tier: strict-equivalence INT8 kernels"),
            new(RayReconstructionMode.Performance, "Performance", "Distilled INT8 kernels; fastest, rare artifacts possible"),
        };
        LoggingLevels = new ObservableCollection<int> { 0, 1, 2, 3 };

        AddGameCommand = new AsyncRelayCommand(AddGame);
        ScanSteamCommand = new AsyncRelayCommand(ScanSteam);
        ShowGamesCommand = new RelayCommand(() => NavigationRequested?.Invoke(AppSection.Games));
        BackCommand = new RelayCommand(() => BackRequested?.Invoke());
        CopyStatusCommand = new RelayCommand(CopyStatus);
        OpenGameFolderCommand = new RelayCommand(OpenGameFolder, () => SelectedProfile != null);
        OpenBackupFolderCommand = new RelayCommand(() => OpenFolder(BackupRoot));
        RefreshVerificationCommand = new RelayCommand(() => RefreshVerification(reInspect: true));

        ReloadProfiles();
        _ = LoadGpuAsync();
    }

    public event Action<AppSection>? NavigationRequested;
    public event Action? BackRequested;

    public ObservableCollection<GameProfileViewModel> Profiles { get; } = new();
    public ObservableCollection<PayloadVersion> Versions { get; }
    public ObservableCollection<int> MaxFrames { get; }
    public ObservableCollection<int> OptimizedTiers { get; }
    public ObservableCollection<PresetOption> Presets { get; }
    public ObservableCollection<EngineOption> Engines { get; }
    public ObservableCollection<DlssModeOption> DlssModeOptions { get; }
    public ObservableCollection<XeSSModeOption> XeSSModeOptions { get; }
    public ObservableCollection<SuperResolutionOption> SuperResolutionModeOptions { get; }
    public ObservableCollection<RayReconstructionOption> RayReconstructionModeOptions { get; }
    public ObservableCollection<int> LoggingLevels { get; }
    public ObservableCollection<EntryPointOption> EntryPointOptions { get; } = new();

    public AsyncRelayCommand AddGameCommand { get; }
    public AsyncRelayCommand ScanSteamCommand { get; }
    public RelayCommand ShowGamesCommand { get; }
    public RelayCommand BackCommand { get; }
    public RelayCommand CopyStatusCommand { get; }
    public RelayCommand OpenGameFolderCommand { get; }
    public RelayCommand OpenBackupFolderCommand { get; }
    public RelayCommand RefreshVerificationCommand { get; }

    public string BackupRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DlssgSwapper", "backups");

    public string AppVersion { get; } =
        typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public string AboutSubtitle =>
        $"Version {AppVersion} · a manager for the dlssg_for_sm86 DLSS Frame Generation mod";

    public IReadOnlyList<AppTheme> ThemeOptions { get; } = Enum.GetValues<AppTheme>();

    public bool HasProfiles => Profiles.Count > 0;

    public GameProfileViewModel? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (!Set(ref _selectedProfile, value)) return;
            OnPropertyChanged(nameof(HasSelectedProfile));
            OnSelectionChanged();
            OnPropertyChanged(nameof(IsInstalled));
            RefreshVerification(reInspect: false);
            RaiseCommandStates();
        }
    }

    public bool HasSelectedProfile => _selectedProfile != null;

    public bool IsInstalled
    {
        get => _selectedProfile?.Inspection.Kind == InstallKind.Installed;
        set
        {
            if (value == IsInstalled) return;
            if (value) Install();
            else if (_selectedProfile != null) Uninstall(_selectedProfile);
            OnPropertyChanged();
        }
    }

    public PayloadVersion? SelectedVersion
    {
        get => _selectedVersion;
        set
        {
            if (!Set(ref _selectedVersion, value)) return;
            if (value != null)
            {
                RebuildMaxFrames(value.MaxGeneratedFrames);
                RebuildEntryPoints(preferredFileName: null);
            }
            RaiseCommandStates();
        }
    }

    public EntryPointOption? SelectedEntryPoint
    {
        get => _selectedEntryPoint;
        set
        {
            if (!Set(ref _selectedEntryPoint, value)) return;
            RaiseCommandStates();
        }
    }

    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public int SelectedOptimized { get => _selectedOptimized; set => Set(ref _selectedOptimized, value); }

    public FrameGenEngine SelectedEngine
    {
        get => _selectedEngine;
        set
        {
            if (!Set(ref _selectedEngine, value)) return;
            OnPropertyChanged(nameof(SelectedEngineOption));
            RebuildMaxFrames(_selectedVersion?.MaxGeneratedFrames ?? 5);
        }
    }

    public FrameGenPreset SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (!Set(ref _selectedPreset, value)) return;
            OnPropertyChanged(nameof(SelectedPresetOption));
        }
    }

    public EngineOption? SelectedEngineOption
    {
        get => Engines.FirstOrDefault(o => o.Value == _selectedEngine);
        set
        {
            if (value != null) SelectedEngine = value.Value;
        }
    }

    public PresetOption? SelectedPresetOption
    {
        get => Presets.FirstOrDefault(o => o.Value == _selectedPreset);
        set
        {
            if (value != null) SelectedPreset = value.Value;
        }
    }

    public DlssAccelerationMode SelectedDlssMode
    {
        get => _selectedDlssMode;
        set
        {
            if (!Set(ref _selectedDlssMode, value)) return;
            OnPropertyChanged(nameof(SelectedDlssModeOption));
        }
    }

    public DlssModeOption? SelectedDlssModeOption
    {
        get => DlssModeOptions.FirstOrDefault(o => o.Value == _selectedDlssMode);
        set
        {
            if (value != null) SelectedDlssMode = value.Value;
        }
    }

    public XeSSAccelerationMode SelectedXeSSMode
    {
        get => _selectedXeSSMode;
        set
        {
            if (!Set(ref _selectedXeSSMode, value)) return;
            OnPropertyChanged(nameof(SelectedXeSSModeOption));
        }
    }

    public XeSSModeOption? SelectedXeSSModeOption
    {
        get => XeSSModeOptions.FirstOrDefault(o => o.Value == _selectedXeSSMode);
        set
        {
            if (value != null) SelectedXeSSMode = value.Value;
        }
    }

    public SuperResolutionMode SelectedSuperResolutionMode
    {
        get => _selectedSuperResolutionMode;
        set
        {
            if (!Set(ref _selectedSuperResolutionMode, value)) return;
            OnPropertyChanged(nameof(SelectedSuperResolutionOption));
            OnPropertyChanged(nameof(ShowSrRrWarning));
        }
    }

    public SuperResolutionOption? SelectedSuperResolutionOption
    {
        get => SuperResolutionModeOptions.FirstOrDefault(o => o.Value == _selectedSuperResolutionMode);
        set
        {
            if (value != null) SelectedSuperResolutionMode = value.Value;
        }
    }

    public RayReconstructionMode SelectedRayReconstructionMode
    {
        get => _selectedRayReconstructionMode;
        set
        {
            if (!Set(ref _selectedRayReconstructionMode, value)) return;
            OnPropertyChanged(nameof(SelectedRayReconstructionOption));
            OnPropertyChanged(nameof(ShowSrRrWarning));
        }
    }

    public RayReconstructionOption? SelectedRayReconstructionOption
    {
        get => RayReconstructionModeOptions.FirstOrDefault(o => o.Value == _selectedRayReconstructionMode);
        set
        {
            if (value != null) SelectedRayReconstructionMode = value.Value;
        }
    }

    // The SR and RR runtime files ship only in the full upstream release, so these modes can be
    // written while the files are absent; the install page warns instead of hiding the choice.
    public bool ShowSrRrWarning =>
        _selectedSuperResolutionMode != SuperResolutionMode.Off
        || _selectedRayReconstructionMode != RayReconstructionMode.Off;

    public int SelectedMaxFrames { get => _selectedMaxFrames; set => Set(ref _selectedMaxFrames, value); }
    public int SelectedLoggingLevel { get => _selectedLoggingLevel; set => Set(ref _selectedLoggingLevel, value); }
    public bool OverwriteForeign { get => _overwriteForeign; set => Set(ref _overwriteForeign, value); }

    public string GpuSummary { get => _gpuSummary; set => Set(ref _gpuSummary, value); }

    public string GpuWarning
    {
        get => _gpuWarning;
        private set
        {
            if (Set(ref _gpuWarning, value)) OnPropertyChanged(nameof(HasGpuWarning));
        }
    }

    public bool GpuSupported { get => _gpuSupported; private set => Set(ref _gpuSupported, value); }

    public bool HasGpuWarning => _gpuWarning.Length > 0;

    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }

    public string EntryPointHint { get => _entryPointHint; private set => Set(ref _entryPointHint, value); }

    public VerificationReport? Verification
    {
        get => _verification;
        private set => Set(ref _verification, value);
    }

    public AppTheme SelectedTheme
    {
        get => _settings.Theme;
        set
        {
            if (_settings.Theme == value) return;
            _settings.Theme = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    public bool DefaultOverwriteForeign
    {
        get => _settings.DefaultOverwriteForeign;
        set
        {
            if (_settings.DefaultOverwriteForeign == value) return;
            _settings.DefaultOverwriteForeign = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    private FrameGenSettings CurrentSettings => new()
    {
        Enabled = _enabled ? 1 : 0,
        Optimized = _selectedOptimized,
        Preset = _selectedPreset,
        Engine = _selectedEngine,
        MaxGeneratedFrames = _selectedMaxFrames,
        DlssMode = _selectedDlssMode,
        XeSSMode = _selectedXeSSMode,
        SuperResolutionMode = _selectedSuperResolutionMode,
        RayReconstructionMode = _selectedRayReconstructionMode,
        LoggingLevel = _selectedLoggingLevel,
    };

    private void ReloadProfiles()
    {
        Profiles.Clear();
        foreach (var profile in _store.Profiles)
            Profiles.Add(new GameProfileViewModel(profile, SafeInspect(profile), ConfigureGame, RemoveGame));
        OnPropertyChanged(nameof(HasProfiles));
        SelectedProfile = Profiles.FirstOrDefault();
    }

    private InstallInspection SafeInspect(GameProfile profile)
    {
        try
        {
            return _service.Inspect(profile);
        }
        catch (Exception e)
        {
            return new InstallInspection { Kind = InstallKind.NotInstalled, Warnings = new[] { e.Message } };
        }
    }

    private void OnSelectionChanged()
    {
        var profile = _selectedProfile?.Profile;
        if (profile == null)
        {
            SelectedVersion = Versions.FirstOrDefault();
            RebuildEntryPoints(preferredFileName: null);
            return;
        }

        var version = profile.PayloadVersion != null ? _catalog.GetVersion(profile.PayloadVersion) : null;
        SelectedVersion = version ?? Versions.FirstOrDefault();

        var settings = profile.Settings;
        if (settings != null)
        {
            if (settings.Enabled != null) Enabled = settings.Enabled == 1;
            if (settings.Optimized != null) SelectedOptimized = Math.Clamp(settings.Optimized.Value, 0, 3);
            if (settings.Preset != null) SelectedPreset = settings.Preset.Value;
            if (settings.Engine != null) SelectedEngine = settings.Engine.Value;
            if (settings.MaxGeneratedFrames != null) SelectedMaxFrames = settings.MaxGeneratedFrames.Value;
            if (settings.DlssMode != null) SelectedDlssMode = settings.DlssMode.Value;
            if (settings.XeSSMode != null) SelectedXeSSMode = settings.XeSSMode.Value;
            if (settings.SuperResolutionMode != null) SelectedSuperResolutionMode = settings.SuperResolutionMode.Value;
            if (settings.RayReconstructionMode != null) SelectedRayReconstructionMode = settings.RayReconstructionMode.Value;
            if (settings.LoggingLevel != null) SelectedLoggingLevel = settings.LoggingLevel.Value;
        }

        if (SelectedVersion != null)
            RebuildEntryPoints(profile.PayloadEntryPoint);
    }

    private void RebuildMaxFrames(int ceiling)
    {
        // The XeSS-FG engine has its own ceiling (2X-4X since 0.4.1) and the payload line
        // carries it, so ask the line instead of hard-coding a multiplier here. Writing a value above
        // it would make the mod refuse frame generation outright (max_generated_frames_unsupported).
        if (_selectedEngine == FrameGenEngine.XeSS) ceiling = Math.Min(ceiling, XeSSMaxFrames);

        MaxFrames.Clear();
        for (int frames = 0; frames <= ceiling; frames++)
            MaxFrames.Add(frames);
        if (!MaxFrames.Contains(_selectedMaxFrames))
            SelectedMaxFrames = ceiling;
    }

    // The XeSS-FG ceiling of the selected payload line, and 1 (2X) when nothing is selected.
    private int XeSSMaxFrames => _selectedVersion?.XeSSMaxGeneratedFrames ?? 1;

    private void RebuildEntryPoints(string? preferredFileName)
    {
        EntryPointOptions.Clear();
        var version = _selectedVersion;
        if (version == null)
        {
            SelectedEntryPoint = null;
            EntryPointHint = "";
            return;
        }

        string? gameDirectory = _selectedProfile == null
            ? null
            : Path.GetDirectoryName(_selectedProfile.Profile.ExecutablePath);
        var present = EntryPointDetector.FindPresent(
            gameDirectory, version.EntryPoints.Select(e => e.FileName));
        foreach (var entryPoint in version.EntryPoints)
            EntryPointOptions.Add(new EntryPointOption(entryPoint, present.Contains(entryPoint.FileName)));

        SelectedEntryPoint =
            EntryPointOptions.FirstOrDefault(o => NameEq(o, preferredFileName))
            ?? EntryPointOptions.FirstOrDefault(o => NameEq(o, _selectedEntryPoint?.EntryPoint.FileName))
            ?? EntryPointOptions.FirstOrDefault(o => o.EntryPoint.Recommended)
            ?? EntryPointOptions.FirstOrDefault();

        string recommended = version.EntryPoints.FirstOrDefault(e => e.Recommended)?.FileName ?? "version.dll";
        EntryPointHint = present.Count > 0
            ? $"Found in the game folder: {string.Join(", ", present)}. Marked entries already exist next to the executable."
            : $"No proxy DLL from the payload was found in the game folder; the recommended {recommended} is selected by default.";
    }

    private static bool NameEq(EntryPointOption option, string? fileName) =>
        fileName != null && string.Equals(option.EntryPoint.FileName, fileName, StringComparison.OrdinalIgnoreCase);

    private void ConfigureGame(GameProfileViewModel profile)
    {
        SelectedProfile = profile;
        if (_selectedProfile == null) return;
        NavigationRequested?.Invoke(AppSection.Install);
    }

    private void CopyStatus()
    {
        try
        {
            var package = new DataPackage();
            package.SetText(StatusText);
            Clipboard.SetContent(package);
        }
        catch (Exception)
        {
            // Clipboard can be locked by another process; copying is best-effort.
        }
    }

    private async Task AddGame()
    {
        if (App.MainWindow == null) return;

        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindow));
            picker.FileTypeFilter.Add(".exe");
            picker.FileTypeFilter.Add("*");

            var file = await picker.PickSingleFileAsync();
            if (file == null) return;

            var profile = GameProfile.Create(
                $"{Path.GetFileNameWithoutExtension(file.Path)} (manual)",
                file.Path,
                GameSource.Manual);
            _store.Add(profile);
            SetStatus($"Added {profile.Name}.");
            ReloadProfiles();
            SelectedProfile = Profiles.Last();
        }
        catch (Exception e)
        {
            SetStatus(e.Message);
            Dialogs.Error("Add game failed", e.Message);
        }
    }

    private async Task ScanSteam()
    {
        var xamlRoot = (App.MainWindow?.Content as FrameworkElement)?.XamlRoot;
        if (xamlRoot == null) return;

        try
        {
            var dialog = new SteamScanDialog { XamlRoot = xamlRoot };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || dialog.SelectedExe == null) return;
            if (dialog.SelectedGameName == null) return;

            var profile = GameProfile.Create(dialog.SelectedGameName, dialog.SelectedExe, GameSource.Steam);
            _store.Add(profile);
            SetStatus($"Added Steam game {profile.Name}.");
            ReloadProfiles();
            SelectedProfile = Profiles.Last();
        }
        catch (Exception e)
        {
            SetStatus(e.Message);
            Dialogs.Error("Add game from Steam failed", e.Message);
        }
    }

    private async Task RemoveGame(GameProfileViewModel item)
    {
        try
        {
            bool installed = item.Inspection.Kind != InstallKind.NotInstalled;
            var choice = await Dialogs.ConfirmDestructiveAsync(
                "Remove game",
                $"“{item.Name}” will be removed from the library, and its saved backups will be deleted.",
                "Remove",
                optionText: installed ? "Uninstall the installed files first (restores the originals)" : null,
                optionDefault: true);
            if (!choice.Confirmed) return;

            if (choice.OptionChecked && !Uninstall(item)) return;

            _store.Remove(item.Profile.Id);
            try
            {
                string backupRoot = BackupStore.RootFor(item.Profile.Id);
                if (Directory.Exists(backupRoot)) Directory.Delete(backupRoot, recursive: true);
            }
            catch (Exception e)
            {
                SetStatus($"Removed profile but could not delete its backups: {e.Message}");
                ReloadProfiles();
                return;
            }
            SetStatus(choice.OptionChecked
                ? $"Removed {item.Name} and uninstalled its files."
                : $"Removed {item.Name}.");
            ReloadProfiles();
        }
        catch (Exception e)
        {
            SetStatus(e.Message);
            Dialogs.Error("Remove game failed", e.Message);
        }
    }

    private void Install()
    {
        var item = _selectedProfile;
        if (item == null || _selectedVersion == null || _selectedEntryPoint == null) return;

        if (!GpuSupported)
        {
            SetStatus(GpuWarning);
            Dialogs.Error("Unsupported GPU", GpuWarning);
            return;
        }

        try
        {
            var entryPoint = _selectedEntryPoint.EntryPoint;
            var warnings = _service.Install(item.Profile, _selectedVersion, entryPoint, CurrentSettings, _overwriteForeign);
            _store.Update(item.Profile with
            {
                Settings = CurrentSettings,
                PayloadVersion = _selectedVersion.Version,
                PayloadEntryPoint = entryPoint.FileName,
            });
            string message = $"Installed {_selectedVersion.Version} via {entryPoint.FileName} into " +
                             $"{Path.GetDirectoryName(item.ExecutablePath)}.";
            if (warnings.Count > 0) message += Environment.NewLine + string.Join(Environment.NewLine, warnings);
            SetStatus(message);
            RefreshSelected();
        }
        catch (Exception e)
        {
            SetStatus(e.Message);
            Dialogs.Error("Install failed", e.Message);
        }
    }

    private bool Uninstall(GameProfileViewModel item)
    {
        try
        {
            var warnings = _service.Uninstall(item.Profile);
            string message = $"Uninstalled from {Path.GetDirectoryName(item.ExecutablePath)}.";
            if (warnings.Count > 0) message += Environment.NewLine + string.Join(Environment.NewLine, warnings);
            SetStatus(message);
            item.Update(item.Profile, SafeInspect(item.Profile));
            OnPropertyChanged(nameof(IsInstalled));
            RefreshVerification(reInspect: false);
            return true;
        }
        catch (Exception e)
        {
            SetStatus(e.Message);
            Dialogs.Error("Uninstall failed", e.Message);
            return false;
        }
    }

    private void RefreshVerification(bool reInspect)
    {
        var item = _selectedProfile;
        if (item == null)
        {
            Verification = null;
            return;
        }

        if (reInspect)
        {
            item.Update(item.Profile, SafeInspect(item.Profile));
            OnPropertyChanged(nameof(IsInstalled));
        }

        var inspection = item.Inspection;
        var log = LogInspector.Check(
            item.Profile.GameDirectory,
            Path.GetFileNameWithoutExtension(item.Profile.ExecutablePath));

        var lines = new List<string>
        {
            $"State: {inspection.Kind}",
            $"Proxy origin: {inspection.ProxyOrigin}",
            log.LogsFound
                ? $"Logs: {(log.Verified ? "route confirmed (install.active=true, backend status=0)" : "route markers not confirmed")}"
                : "Logs: none found yet (start the game once)",
        };
        if (log.Image != null) lines.Add($"Kernel image: {log.Image}");
        if (log.Proxy != null) lines.Add($"Active proxy: {log.Proxy}");
        lines.AddRange(inspection.Warnings);
        lines.AddRange(log.Messages);

        var severity = !log.LogsFound
            ? VerificationSeverity.Neutral
            : log.Verified ? VerificationSeverity.Success : VerificationSeverity.Caution;
        string headline = !log.LogsFound ? "No logs yet" : log.Verified ? "Route confirmed" : "Route not confirmed";
        Verification = new VerificationReport(headline, lines, severity);
    }

    private void RefreshSelected()
    {
        var item = _selectedProfile;
        if (item == null) return;
        var fresh = _store.Find(item.Profile.Id);
        if (fresh == null) return;

        item.Update(fresh, SafeInspect(fresh));
        OnPropertyChanged(nameof(IsInstalled));
        RefreshVerification(reInspect: false);
    }

    private void OpenGameFolder()
    {
        var item = _selectedProfile;
        if (item == null) return;
        OpenFolder(item.ExecutableDirectory);
    }

    private static void OpenFolder(string path)
    {
        try
        {
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception)
        {
            // Opening Explorer is a convenience; failure is not worth an error dialog.
        }
    }

    private void SetStatus(string text) => StatusText = text;

    private void RaiseCommandStates()
    {
        AddGameCommand.RaiseCanExecuteChanged();
        ScanSteamCommand.RaiseCanExecuteChanged();
        OpenGameFolderCommand.RaiseCanExecuteChanged();
    }

    private async Task LoadGpuAsync()
    {
        var info = await Task.Run(GpuDetector.Detect);
        GpuSummary = info.Name != null
            ? $"{info.Name}  ·  compute {info.ComputeCapability}  ·  driver {info.DriverVersion}"
            : "GPU not detected (nvidia-smi unavailable)";
        GpuSupported = info.IsSupported;
        GpuWarning = info.IsSupported
            ? ""
            : $"Only RTX 30 (SM86) and RTX 20 (SM75) series are supported. This machine reports {info.Describe()}.";
    }
}
