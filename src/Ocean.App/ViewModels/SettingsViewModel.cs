using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Ocean.App.Services;
using Ocean.Core;
using Ocean.Core.Crypto;
using Ocean.Core.Protocol;

namespace Ocean.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "Ocean";
    private readonly MainViewModel _main;

    [ObservableProperty] private string _nodeName = "";
    [ObservableProperty] private string _userName = "";
    [ObservableProperty] private string _secret = "";
    [ObservableProperty] private bool _showSecret;
    [ObservableProperty] private string _downloadDir = "";
    [ObservableProperty] private int _uploadLimitKBps;
    [ObservableProperty] private int _newDays = 3;
    [ObservableProperty] private int _maxConcurrentDownloads = 2;
    [ObservableProperty] private int _offlineKeepHours = 24;
    [ObservableProperty] private bool _notifyNewVideos = true;
    /// <summary>Chat: tell the other PC when I've read its messages ("Seen").</summary>
    [ObservableProperty] private bool _chatReadReceipts = true;
    [ObservableProperty] private bool _allowPublicNetworks = true;
    [ObservableProperty] private string _networkMode = "auto";
    [ObservableProperty] private string _networkInfo = "";
    [ObservableProperty] private bool _firewallManaged = true;
    [ObservableProperty] private bool _allowBridging = true;
    [ObservableProperty] private bool _lightCopies = true;
    [ObservableProperty] private int _lightKeepDays = 7;
    [ObservableProperty] private int _lightCacheGB = 20;
    [ObservableProperty] private int _cpuLimitPercent = 25;
    [ObservableProperty] private bool _lightAvailable = true;
    [ObservableProperty] private string _lightStatusText = "";
    [ObservableProperty] private int _streamCacheGB = 5;
    [ObservableProperty] private string _streamCacheUsedText = "";
    [ObservableProperty] private bool _runAtStartup;

    // ---- my picture (applied at once, not with Save): others see it next to my name
    [ObservableProperty] private bool _hasPicture;
    public string MyId => _main.Status?.NodeId ?? "me";
    public string MyInitials => PeerVm.InitialsOf(UserName, NodeName);

    [RelayCommand]
    private async Task ChoosePicture()
    {
        var jpeg = _main.Dialogs.PickAvatar();
        if (jpeg is null) return;
        try
        {
            await _main.Api.PutBytesAsync<System.Text.Json.JsonElement>("/api/me/avatar", jpeg, "image/jpeg");
            var hash = AvatarLimits.Hash(jpeg);
            if (_main.Status is { } st) st.Avatar = hash;
            Services.Avatars.PutMine(hash, jpeg);
            HasPicture = true;
            _main.Toast("Picture set", "Others on the network see it next to your name.", "success");
        }
        catch (Exception ex) { _main.Error("Could not set your picture", ex); }
    }

    [RelayCommand]
    private async Task RemovePicture()
    {
        try
        {
            await _main.Api.DeleteAsync("/api/me/avatar");
            if (_main.Status is { } st) { st.Avatar = null; Services.Avatars.SetMe(st.NodeId, null); }
            HasPicture = false;
        }
        catch (Exception ex) { _main.Error("Could not remove your picture", ex); }
    }
    [ObservableProperty] private bool _dirty;
    [ObservableProperty] private string? _savedMessage;
    [ObservableProperty] private string _nodeIdShort = "";
    [ObservableProperty] private string _modeText = "";
    [ObservableProperty] private string _dataDir = "";
    [ObservableProperty] private string _hostName = "";
    [ObservableProperty] private int _peerPort;
    [ObservableProperty] private string _versionText = "Ocean " + Core.OceanDefaults.AppVersion;
    /// <summary>Look for newer versions on GitHub by itself (the service downloads; the user installs).</summary>
    /// <summary>auto-update | auto-check | manual (UpdateModes).</summary>
    [ObservableProperty] private string _updateMode = UpdateModes.AutoCheck;
    partial void OnUpdateModeChanged(string value) => MarkDirty();
    /// <summary>A newer version is out but not downloaded yet ("Update now").</summary>
    [ObservableProperty] private bool _updateAvailable;
    [ObservableProperty] private string _updateText = "";
    [ObservableProperty] private bool _updateReady;
    [ObservableProperty] private bool _updateBusy;
    /// <summary>The banner at the top of the page while a newer Ocean is out (or downloaded) and not installed.</summary>
    [ObservableProperty] private bool _updateBanner;
    [ObservableProperty] private string _bannerTitle = "";
    [ObservableProperty] private string _bannerHint = "";
    /// <summary>"Update now" (download, then install) or "Install now"; null while it downloads (no button).</summary>
    [ObservableProperty] private string? _bannerAction;

    /// <summary>One line under the version, from the service's update status.</summary>
    public void RefreshUpdateText()
    {
        var u = _main.Update;
        UpdateReady = u is { Ready: true, Available: true, InstallerPath.Length: > 0 };
        UpdateAvailable = u is { Available: true, Ready: false, Downloading: false };
        UpdateBusy = u is { Checking: true } or { Downloading: true };
        UpdateText = u is null ? "" :
            u.Checking ? "Checking…" :
            u.Downloading ? $"Downloading Ocean {u.Latest}…  {u.Progress:P0}" :
            UpdateReady ? $"Ocean {u.Latest} is ready to install." :
            u.Available ? $"Ocean {u.Latest} is available." + (u.Error.Length > 0 ? "  " + u.Error : "") :
            u.Error.Length > 0 ? u.Error :
            u.CheckedAt is null ? (u.Mode == UpdateModes.Manual ? "Ocean doesn't check by itself (Manual)." : "Not checked yet.") :
            $"You have the latest version  ·  checked {Format.Ago(u.CheckedAt.Value)}";

        UpdateBanner = u is { Available: true };
        if (!UpdateBanner) return;
        var size = u!.InstallerSize > 0 ? $" ({Format.Bytes(u.InstallerSize)})" : "";
        BannerTitle = UpdateReady ? $"Ocean {u.Latest} is ready, install it now!"
            : u.Downloading ? $"Downloading Ocean {u.Latest}…  {u.Progress:P0}"
            : "A new version of Ocean is available, install it now!";
        BannerHint = u.Downloading ? $"Ocean {u.Latest}{size}. You can keep using Ocean meanwhile."
            : $"Ocean {u.Latest} is out; you have {u.Current}. "
              + (UpdateReady ? "Installing takes about a minute" : $"Update now downloads it{size} and installs it")
              + "; Ocean closes and opens again by itself." + (u.Error.Length > 0 ? "  " + u.Error : "");
        BannerAction = UpdateReady ? "Install now" : u.Downloading ? null : "Update now";
    }

    [RelayCommand] private Task CheckForUpdates() => _main.CheckUpdatesAsync();
    [RelayCommand] private Task InstallUpdate() => _main.InstallUpdate();
    [RelayCommand] private Task UpdateNow() => _main.UpdateNowCommand.ExecuteAsync(null);
    private bool _loading;

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        MessagesShortcut.Changed += () =>
        {
            OnPropertyChanged(nameof(ShortcutOn));
            OnPropertyChanged(nameof(ShortcutLabel));
            ShortcutProblem = MessagesShortcut.Taken ? $"Another app uses {MessagesShortcut.Text}: choose other keys." : null;
        };
    }

    // ------------------------------------------------------------------ the Messages window's shortcut (this Windows user's, saved at once)

    /// <summary>The shortcut that opens the Messages window from anywhere is on.</summary>
    public bool ShortcutOn
    {
        get => MessagesShortcut.On;
        set { MessagesShortcut.SetOn(value); OnPropertyChanged(); }
    }
    /// <summary>Waiting for the new keys.</summary>
    [ObservableProperty] private bool _shortcutCapturing;
    /// <summary>Why the keys pressed didn't become the shortcut (null: they did, or nothing was tried).</summary>
    [ObservableProperty] private string? _shortcutProblem;
    public string ShortcutLabel => ShortcutCapturing ? "Press the keys…" : MessagesShortcut.Text;
    partial void OnShortcutCapturingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShortcutLabel));
        if (value) { ShortcutProblem = null; MessagesShortcut.Pause(); } else MessagesShortcut.Resume();
    }

    /// <summary>Keys pressed while waiting: they become the shortcut, or say why not (and the old one stays).</summary>
    public void TryShortcut(System.Windows.Input.ModifierKeys modifiers, System.Windows.Input.Key key)
    {
        var text = GlobalHotkey.Describe(modifiers, key);
        ShortcutCapturing = false;
        if (!GlobalHotkey.IsUsable(modifiers, key)) { ShortcutProblem = "Use Ctrl or Alt (or both) with a key, as in Ctrl + Alt + M."; return; }
        if (!MessagesShortcut.TrySet(modifiers, key)) { ShortcutProblem = $"Another app uses {text}: try other keys."; return; }
        ShortcutProblem = null;
    }

    public string UploadLimitText => UploadLimitKBps <= 0 ? "Unlimited" : UploadLimitKBps >= 1024 ? $"{UploadLimitKBps / 1024.0:0.#} MB/s" : $"{UploadLimitKBps} KB/s";
    partial void OnUploadLimitKBpsChanged(int value) { OnPropertyChanged(nameof(UploadLimitText)); MarkDirty(); }
    partial void OnNodeNameChanged(string value) { MarkDirty(); OnPropertyChanged(nameof(MyInitials)); }
    partial void OnUserNameChanged(string value) { MarkDirty(); OnPropertyChanged(nameof(MyInitials)); }
    partial void OnSecretChanged(string value) => MarkDirty();
    partial void OnDownloadDirChanged(string value) { MarkDirty(); OnPropertyChanged(nameof(IsDefaultDownloadDir)); }
    partial void OnNewDaysChanged(int value) => MarkDirty();
    partial void OnMaxConcurrentDownloadsChanged(int value) => MarkDirty();
    partial void OnOfflineKeepHoursChanged(int value) => MarkDirty();
    partial void OnNotifyNewVideosChanged(bool value) => MarkDirty();
    partial void OnChatReadReceiptsChanged(bool value) => MarkDirty();
    partial void OnAllowPublicNetworksChanged(bool value) => MarkDirty();
    partial void OnAllowBridgingChanged(bool value) => MarkDirty();
    partial void OnLightCopiesChanged(bool value) => MarkDirty();
    partial void OnLightKeepDaysChanged(int value) => MarkDirty();
    partial void OnLightCacheGBChanged(int value) => MarkDirty();
    partial void OnCpuLimitPercentChanged(int value) => MarkDirty();
    partial void OnNetworkModeChanged(string value) => MarkDirty();

    [RelayCommand]
    private async Task RestartService()
    {
        try
        {
            if (Dirty) await Save();
            await _main.Api.PostAsync("/api/service/restart");
            _main.Toast("Restarting the Ocean service", "It comes back within a few seconds.", "info");
        }
        catch (Exception ex) { _main.Error("Could not restart the service", ex); }
    }
    partial void OnStreamCacheGBChanged(int value) => MarkDirty();

    private static string CacheUsed(long bytes) => bytes <= 0 ? "Empty right now." : $"Using {Core.Format.Bytes(bytes)} right now.";

    [RelayCommand]
    private async Task ClearStreamCache()
    {
        try
        {
            await _main.Api.PostAsync("/api/cache/clear");
            StreamCacheUsedText = CacheUsed(0);
            _main.Toast("Video cache cleared", "Videos you watch next are fetched again.", "success");
        }
        catch (Exception ex) { _main.Error("Could not clear the cache", ex); }
    }
    partial void OnRunAtStartupChanged(bool value) { if (!_loading) ApplyRunAtStartup(value); }
    private void MarkDirty() { if (!_loading) { Dirty = true; SavedMessage = null; } }

    public async Task LoadAsync()
    {
        _loading = true;
        try
        {
            var s = await _main.Api.GetAsync<SettingsDto>("/api/settings");
            if (s is not null)
            {
                NodeName = s.NodeName; UserName = s.UserName; Secret = s.Secret ?? ""; DownloadDir = s.DownloadDir;
                HasPicture = _main.Status?.Avatar is not null; OnPropertyChanged(nameof(MyId));
                UploadLimitKBps = s.UploadLimitKBps; NewDays = s.NewDays; MaxConcurrentDownloads = s.MaxConcurrentDownloads; NotifyNewVideos = s.NotifyNewVideos; ChatReadReceipts = s.ChatReadReceipts; OfflineKeepHours = s.OfflineKeepHours;
                AllowPublicNetworks = s.AllowPublicNetworks; FirewallManaged = s.FirewallManaged; AllowBridging = s.AllowBridging;
                UpdateMode = UpdateModes.Normalize(s.UpdateMode) ?? (s.CheckUpdates ? UpdateModes.AutoCheck : UpdateModes.Manual);
                LightCopies = s.LightCopies; LightKeepDays = s.LightKeepDays; LightCacheGB = s.LightCacheGB; LightAvailable = s.LightAvailable;
                CpuLimitPercent = s.CpuLimitPercent;
                LightStatusText = !s.LightAvailable ? "ffmpeg.exe isn't next to Ocean's service on this PC, so no copies are made here."
                    : s.LightReadyCount == 0 ? "No lighter copies yet." : $"{s.LightReadyCount} lighter {(s.LightReadyCount == 1 ? "copy" : "copies")} ready, {Format.Bytes(s.LightUsedBytes)} on disk.";
                NetworkMode = string.IsNullOrEmpty(s.NetworkMode) ? "auto" : s.NetworkMode.ToLowerInvariant();
                StreamCacheGB = s.StreamCacheGB; StreamCacheUsedText = CacheUsed(s.StreamCacheUsedBytes);
                _main.DownloadsVm.DownloadDir = s.DownloadDir;
            }
            var st = _main.Status;
            if (st is not null)
            {
                NodeIdShort = NodeIdentity.ShortId(st.NodeId);
                ModeText = st.RunningAsService ? "Windows service: starts with Windows and shares even when nobody is signed in" : "Background process started by this app (portable mode)";
                DataDir = st.DataDir; HostName = st.Host; PeerPort = st.PeerPort;
                NetworkInfo = st.NetworkInfo;
                // the service's version too when it differs (an update that didn't restart the service)
                var app = Core.OceanDefaults.AppVersion;
                VersionText = string.IsNullOrEmpty(st.Version) || st.Version == app ? $"Ocean {app}" : $"Ocean {app}  ·  service {st.Version}";
            }
            RunAtStartup = ReadRunAtStartup();
            RefreshUpdateText();
            Dirty = false;
        }
        catch (Exception ex) { _main.Error("Could not load settings", ex); }
        finally { _loading = false; }
    }

    [RelayCommand]
    private async Task Save()
    {
        try
        {
            await _main.Api.PutAsync("/api/settings", new SettingsDto
            {
                NodeName = NodeName.Trim(), UserName = UserName.Trim(), Secret = Secret, DownloadDir = DownloadDir.Trim(),
                UploadLimitKBps = UploadLimitKBps, NewDays = NewDays, MaxConcurrentDownloads = MaxConcurrentDownloads, OfflineKeepHours = OfflineKeepHours, AllowPublicNetworks = AllowPublicNetworks, AllowBridging = AllowBridging, UpdateMode = UpdateMode, CheckUpdates = UpdateMode != UpdateModes.Manual, StreamCacheGB = StreamCacheGB, NetworkMode = NetworkMode,
                LightCopies = LightCopies, LightKeepDays = LightKeepDays, LightCacheGB = LightCacheGB, CpuLimitPercent = CpuLimitPercent,
                NotifyNewVideos = NotifyNewVideos, ChatReadReceipts = ChatReadReceipts, SharingPaused = _main.SharingPaused,
            });
            Dirty = false;
            _main.Toast("Settings saved", "Other PCs see the changes within a few seconds.", "success");
            _main.DownloadsVm.DownloadDir = DownloadDir.Trim();
            await _main.ReloadStatusAsync();
        }
        catch (Exception ex) { _main.Dialogs.ShowError("Could not save settings", ex.Message); }
    }

    [RelayCommand]
    private Task Discard() => LoadAsync();

    /// <summary>Screen recordings: saved at once, per Windows user (not part of Save / Discard).</summary>
    public RecordViewModel Record => _main.Record;

    [RelayCommand] private void DefaultDownloadDir() => DownloadDir = MainViewModel.MyDownloadDir;
    public bool IsDefaultDownloadDir => string.Equals(DownloadDir.Trim().TrimEnd('\\'), MainViewModel.MyDownloadDir, StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void BrowseDownloadDir()
    {
        var dir = _main.Dialogs.PickFolder("Where should downloads go?");
        if (dir is not null) DownloadDir = dir;
    }

    [RelayCommand] private void OpenDataDir() { try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DataDir}\"") { UseShellExecute = true }); } catch { } }
    [RelayCommand] private void OpenLogs() { try { var p = Path.Combine(DataDir, "logs"); Directory.CreateDirectory(p); Process.Start(new ProcessStartInfo("explorer.exe", $"\"{p}\"") { UseShellExecute = true }); } catch { } }
    [RelayCommand] private void ClearSecret() => Secret = "";
    [RelayCommand] private void GenerateSecret() => Secret = Passwords.RandomToken(9);
    [RelayCommand] private void CopyNodeId() { try { System.Windows.Clipboard.SetText(_main.Status?.NodeId ?? ""); _main.Toast("Copied", "Node id copied to clipboard.", "success"); } catch { } }

    private static bool ReadRunAtStartup()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(RunName) is string;
        }
        catch { return false; }
    }

    private void ApplyRunAtStartup(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (k is null) return;
            if (on) k.SetValue(RunName, $"\"{Environment.ProcessPath}\" --minimized");
            else k.DeleteValue(RunName, false);
        }
        catch (Exception ex) { _main.Error("Startup setting failed", ex); }
    }
}
