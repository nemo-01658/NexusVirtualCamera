using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using NexusVirtualCamera.App.Models;
using NexusVirtualCamera.App.Services;

namespace NexusVirtualCamera.App;

public partial class MainWindow : Window
{
    private const string CameraGlyph = "\uE722";
    private const string VideoGlyph = "\uE714";

    private readonly CameraDiscoveryService _discovery = new();
    private readonly MultiCameraCaptureManager _captureManager = new();
    private readonly BrowserCameraBridgeService _browserBridge = new();
    private readonly SceneStore _sceneStore = new();
    private readonly SharedFrameWriter _frameWriter = new();
    private readonly AutoUpdaterService _updater = new();

    private NativeVirtualCameraClient? _nativeCamera;
    private readonly DispatcherTimer _compositeTimer;
    private readonly DispatcherTimer _reconnectTimer;
    private CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _updateDownloadCts;

    private AppSettingsModel _settings;
    private readonly string _installedVersion;
    private GitHubReleaseInfo? _latestRelease;
    private VerifiedDownloadResult? _verifiedDownload;

    private bool _closePending;
    private bool _outputRequested;
    private bool _suppressSceneSelection;
    private bool _suppressLayerSelection;
    private bool _suppressCameraSelection;
    private bool _suppressSourceTypeChange;
    private bool _suppressSceneAudioChange;
    private bool _suppressOutputSettingChange;

    private NexusConnectionState _state = NexusConnectionState.Idle;
    private CameraSceneModel? _renamingScene;
    private string? _selectedSourceId;

    private readonly Dictionary<string, FrameworkElement> _sourceVisuals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MediaElement> _videoElements = new(StringComparer.Ordinal);

    // Selection overlay elements on SelectionOverlayCanvas
    private Border? _selectionBox;
    private Border? _selectionLabelChip;
    private TextBlock? _selectionLabelText;
    private Thumb? _moveThumb;
    private readonly List<Thumb> _resizeThumbs = new();

    // Reusable offscreen compositing buffers
    private RenderTargetBitmap? _renderTarget;
    private byte[]? _compositeBuffer;
    private int _compositeBufferW;
    private int _compositeBufferH;
    private readonly DrawingVisual _compositeVisual = new();

    // Fullscreen restore state
    private bool _isPreviewFullscreen;
    private IInputElement? _focusBeforeSettings;
    private WindowState _restoreWindowState;
    private WindowStyle _restoreWindowStyle;
    private ResizeMode _restoreResizeMode;
    private GridLength _restoreDockRowHeight;
    private double _restoreDockRowMinHeight;

    public ObservableCollection<CameraDeviceModel> Cameras { get; } = new();
    public ObservableCollection<CameraSceneModel> Scenes { get; } = new();
    public ObservableCollection<SceneSourceModel> LayerDisplayOrder { get; } = new();
    public ObservableCollection<ResolutionPresetItem> ResolutionPresets { get; } = new()
    {
        new ResolutionPresetItem("480p", "640 × 480 (SD)", 640, 480),
        new ResolutionPresetItem("720p", "1280 × 720 (HD)", 1280, 720),
        new ResolutionPresetItem("1080p", "1920 × 1080 (Full HD)", 1920, 1080),
        new ResolutionPresetItem("1440p", "2560 × 1440 (QHD)", 2560, 1440),
        new ResolutionPresetItem("custom", "Custom width × height", 0, 0)
    };
    public ObservableCollection<int> FrameRates { get; } = new() { 15, 24, 30, 60 };

    public MainWindow()
    {
        _settings = _sceneStore.LoadSettings();

        InitializeComponent();

        CameraList.ItemsSource = Cameras;
        SceneList.ItemsSource = Scenes;
        SourceLayerList.ItemsSource = LayerDisplayOrder;
        ResolutionCombo.ItemsSource = ResolutionPresets;
        FpsCombo.ItemsSource = FrameRates;

        Cameras.CollectionChanged += (_, _) => UpdateCameraEmptyState();
        Scenes.CollectionChanged += (_, _) => SceneCountText.Text = Scenes.Count.ToString();

        var rawVersion = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.2.0";
        _installedVersion = AutoUpdaterService.NormalizeVersion(rawVersion);
        AppVersionText.Text = $"Nexus Virtual Camera v{_installedVersion}";
        StatusVersionText.Text = $"v{_installedVersion}";

        foreach (var scene in _sceneStore.Load(_settings.OutputWidth, _settings.OutputHeight))
            Scenes.Add(scene);
        if (Scenes.Count == 0)
            Scenes.Add(new CameraSceneModel { Name = "Default scene" });

        SceneCountText.Text = Scenes.Count.ToString();
        ApplyOutputSettingsToUi();

        _suppressSceneSelection = true;
        try
        {
            SceneList.SelectedIndex = 0;
        }
        finally
        {
            _suppressSceneSelection = false;
        }

        _selectedSourceId = ActiveScene?.Sources.LastOrDefault()?.Id;

        _captureManager.FrameReady += CaptureManager_FrameReady;
        _captureManager.CameraFailed += CaptureManager_CameraFailed;
        _browserBridge.FrameReady += CaptureManager_FrameReady;
        _browserBridge.CamerasChanged += BrowserBridge_CamerasChanged;
        _browserBridge.DiagnosticMessage += msg => Dispatcher.BeginInvoke(() => AppendDiagnostic(msg));
        _browserBridge.Start();

        _compositeTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(1000.0 / Math.Clamp(_settings.OutputFps, 15, 60))
        };
        _compositeTimer.Tick += CompositeTimer_Tick;

        _reconnectTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _reconnectTimer.Tick += ReconnectTimer_Tick;

        Loaded += MainWindow_Loaded;
    }

    private CameraSceneModel? ActiveScene => SceneList.SelectedItem as CameraSceneModel;

    private SceneSourceModel? SelectedSource =>
        ActiveScene?.Sources.FirstOrDefault(s => string.Equals(s.Id, _selectedSourceId, StringComparison.Ordinal));

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        BuildSelectionOverlay();
        await RefreshCamerasAsync(assignIfSceneEmpty: true);
        await ActivateCurrentSceneAsync();

        if (_settings.AutoCheckUpdates)
        {
            await CheckUpdatesAsync(silentOnUpToDate: true);
        }
    }

    #region Camera Discovery & Multi-Camera Capture

    private async Task RefreshCamerasAsync(bool assignIfSceneEmpty = false)
    {
        SetState(NexusConnectionState.Discovering, "Discovering camera devices...");
        try
        {
            var previousSelected = (CameraList.SelectedItem as CameraDeviceModel)?.Id;
            var physicalDevices = await _discovery.FindCameraDevicesAsync(_lifetime.Token);
            var browserDevices = _browserBridge.GetActiveDevices();
            var devices = physicalDevices.Concat(browserDevices).ToArray();
            Cameras.Clear();
            foreach (var device in devices)
                Cameras.Add(device);

            if (Cameras.Count > 0)
            {
                var target = Cameras.FirstOrDefault(c => string.Equals(c.Id, previousSelected, StringComparison.OrdinalIgnoreCase))
                    ?? Cameras[0];
                _suppressCameraSelection = true;
                try { CameraList.SelectedItem = target; }
                finally { _suppressCameraSelection = false; }
                SettingsCameraText.Text = target.DisplayName;

                if (assignIfSceneEmpty && ActiveScene is { } active && active.Sources.Count == 0)
                {
                    await AddCameraSourceToSceneAsync(target, save: false);
                }

                SetState(
                    _nativeCamera is null ? NexusConnectionState.InputReady : NexusConnectionState.Running,
                    $"Found {Cameras.Count} camera device(s).");
            }
            else
            {
                CameraList.SelectedItem = null;
                SettingsCameraText.Text = "No physical cameras detected";
                SetState(
                    _nativeCamera is null ? NexusConnectionState.Idle : NexusConnectionState.Running,
                    "No physical cameras detected. Video-file scenes remain ready.");
            }

            UpdateCameraButtons();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SetState(NexusConnectionState.Faulted, $"Camera discovery error: {ex.Message}");
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshCamerasAsync(assignIfSceneEmpty: false);
        await SyncSceneCameraStreamsAsync();
    }

    private void BrowserBridgeButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!_browserBridge.IsRunning)
                _browserBridge.Start();

            Process.Start(new ProcessStartInfo
            {
                FileName = _browserBridge.BridgePageUrl,
                UseShellExecute = true
            });
            AppendDiagnostic($"Opened Browser Camera Bridge ({_browserBridge.BridgePageUrl}). Pick OBS Virtual Camera in your browser to stream it here.");
            StatusText.Text = "Browser Camera Bridge opened — select OBS Virtual Camera in your browser.";
        }
        catch (Exception ex)
        {
            AppendDiagnostic($"Could not open Browser Camera Bridge: {ex.Message}");
        }
    }

    private void BrowserBridge_CamerasChanged()
    {
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (_closePending)
                return;
            await RefreshCamerasAsync(assignIfSceneEmpty: false);
            await SyncSceneCameraStreamsAsync();
        }));
    }

    private void CameraList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressCameraSelection)
            return;

        if (CameraList.SelectedItem is CameraDeviceModel cam)
            SettingsCameraText.Text = cam.DisplayName;
        UpdateCameraButtons();
    }

    private void UpdateCameraEmptyState()
    {
        CameraEmptyState.Visibility = Cameras.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCameraButtons();
    }

    private void UpdateCameraButtons()
    {
        var hasDevice = CameraList.SelectedItem is CameraDeviceModel;
        AddCameraSourceButton.IsEnabled = hasDevice && ActiveScene is not null;
        SwitchCameraButton.IsEnabled = hasDevice && SelectedSource?.Kind == "Camera";
    }

    private async Task SyncSceneCameraStreamsAsync()
    {
        if (ActiveScene is not { } scene)
            return;

        var physicalCameraIds = scene.Sources
            .Where(s => s.Kind == "Camera" &&
                        !string.IsNullOrWhiteSpace(s.CameraId) &&
                        !BrowserCameraBridgeService.IsBrowserCameraId(s.CameraId))
            .Select(s => s.CameraId!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        await _captureManager.SyncDevicesAsync(physicalCameraIds, _lifetime.Token);

        // Hydrate any cached frames immediately
        foreach (var src in scene.Sources.Where(s => s.Kind == "Camera" && !string.IsNullOrWhiteSpace(s.CameraId)))
        {
            var latest = BrowserCameraBridgeService.IsBrowserCameraId(src.CameraId)
                ? _browserBridge.GetLatestFrame(src.CameraId!)
                : _captureManager.GetLatestFrame(src.CameraId!);
            if (latest is not null && _sourceVisuals.TryGetValue(src.Id, out var el) && el is Image img)
            {
                img.Source = latest;
            }
        }
    }

    private void CaptureManager_FrameReady(string deviceId, BitmapSource frame)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            if (_closePending || ActiveScene is not { } scene)
                return;

            foreach (var src in scene.Sources)
            {
                if (src.Kind == "Camera" &&
                    string.Equals(src.CameraId, deviceId, StringComparison.OrdinalIgnoreCase) &&
                    _sourceVisuals.TryGetValue(src.Id, out var el) &&
                    el is Image img)
                {
                    img.Source = frame;
                    src.NaturalWidth = frame.PixelWidth;
                    src.NaturalHeight = frame.PixelHeight;
                }
            }
        }));
    }

    private void CaptureManager_CameraFailed(string deviceId, Exception ex)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            AppendDiagnostic($"Camera stream warning ({deviceId}): {ex.Message}");
        }));
    }

    #endregion

    #region Scene & Source Layer Management + OBS Canvas Composition

    private async Task ActivateCurrentSceneAsync()
    {
        StopAndClearVideoElements();
        _sourceVisuals.Clear();
        CompositionCanvas.Children.Clear();

        if (ActiveScene is not { } scene)
            return;

        if (SelectedSource is null)
            _selectedSourceId = scene.Sources.LastOrDefault()?.Id;

        RefreshLayerList();
        RebuildCompositionVisuals();
        UpdateSceneControls();
        UpdateSelectionOverlay();
        await SyncSceneCameraStreamsAsync();
    }

    private void StopAndClearVideoElements()
    {
        foreach (var media in _videoElements.Values)
        {
            try
            {
                media.Stop();
                media.Close();
                media.Source = null;
            }
            catch
            {
            }
        }
        _videoElements.Clear();
    }

    private void RebuildCompositionVisuals()
    {
        // Preserve existing MediaElements that remain in the scene so dragging/reordering never restarts video!
        var activeScene = ActiveScene;
        if (activeScene is null)
        {
            CompositionCanvas.Children.Clear();
            UpdatePreviewPlaceholder();
            return;
        }

        var activeIds = new HashSet<string>(activeScene.Sources.Select(s => s.Id), StringComparer.Ordinal);
        foreach (var staleId in _videoElements.Keys.Where(id => !activeIds.Contains(id)).ToArray())
        {
            if (_videoElements.TryGetValue(staleId, out var staleMedia))
            {
                try { staleMedia.Stop(); staleMedia.Close(); staleMedia.Source = null; } catch { }
                _videoElements.Remove(staleId);
            }
            _sourceVisuals.Remove(staleId);
        }
        foreach (var staleId in _sourceVisuals.Keys.Where(id => !activeIds.Contains(id)).ToArray())
        {
            _sourceVisuals.Remove(staleId);
        }

        CompositionCanvas.Children.Clear();
        var stretch = _settings.PreventDistortion ? Stretch.Uniform : Stretch.Fill;

        foreach (var src in activeScene.Sources)
        {
            FrameworkElement visual;
            if (string.Equals(src.Kind, "Video", StringComparison.OrdinalIgnoreCase))
            {
                if (!_videoElements.TryGetValue(src.Id, out var media))
                {
                    media = CreateVideoElementForSource(src, activeScene);
                    _videoElements[src.Id] = media;
                }
                else
                {
                    media.Stretch = stretch;
                    media.Volume = activeScene.IsMuted || src.IsMuted ? 0 : Math.Clamp(activeScene.AudioVolume * src.AudioVolume, 0, 1);
                }
                visual = media;
            }
            else
            {
                if (!_sourceVisuals.TryGetValue(src.Id, out var existing) || existing is not Image img)
                {
                    img = new Image
                    {
                        Stretch = stretch
                    };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    if (!string.IsNullOrWhiteSpace(src.CameraId))
                    {
                        img.Source = BrowserCameraBridgeService.IsBrowserCameraId(src.CameraId)
                            ? _browserBridge.GetLatestFrame(src.CameraId)
                            : _captureManager.GetLatestFrame(src.CameraId);
                    }
                }
                else
                {
                    img.Stretch = stretch;
                }
                visual = img;
            }

            _sourceVisuals[src.Id] = visual;
            visual.Visibility = src.Visible ? Visibility.Visible : Visibility.Collapsed;
            visual.Width = Math.Max(32, src.Width);
            visual.Height = Math.Max(32, src.Height);
            Canvas.SetLeft(visual, src.X);
            Canvas.SetTop(visual, src.Y);

            CompositionCanvas.Children.Add(visual);
        }

        PreviewSourceText.Text = $"{activeScene.Name} · {activeScene.Sources.Count} source(s)";
        UpdatePreviewPlaceholder();
        UpdateVideoCard(activeScene);
    }

    private MediaElement CreateVideoElementForSource(SceneSourceModel src, CameraSceneModel scene)
    {
        var media = new MediaElement
        {
            LoadedBehavior = MediaState.Manual,
            UnloadedBehavior = MediaState.Manual,
            Stretch = _settings.PreventDistortion ? Stretch.Uniform : Stretch.Fill,
            ScrubbingEnabled = true,
            Volume = scene.IsMuted || src.IsMuted ? 0 : Math.Clamp(scene.AudioVolume * src.AudioVolume, 0, 1)
        };
        media.MediaEnded += (_, _) =>
        {
            media.Position = TimeSpan.Zero;
            media.Play();
        };
        media.MediaOpened += (_, _) =>
        {
            if (media.NaturalVideoWidth > 0 && media.NaturalVideoHeight > 0)
            {
                src.NaturalWidth = media.NaturalVideoWidth;
                src.NaturalHeight = media.NaturalVideoHeight;
            }
            if (ActiveScene is { } current)
                UpdateVideoCard(current);
        };
        media.MediaFailed += (_, args) =>
        {
            AppendDiagnostic($"Video source error ({src.Name}): {args.ErrorException?.Message ?? "Playback failed"}");
            if (ActiveScene is { } current)
                UpdateVideoCard(current, failed: true);
        };

        if (!string.IsNullOrWhiteSpace(src.VideoFilePath) && File.Exists(src.VideoFilePath))
        {
            media.Source = new Uri(src.VideoFilePath, UriKind.Absolute);
            media.Play();
        }
        return media;
    }

    private void RefreshLayerList()
    {
        _suppressLayerSelection = true;
        try
        {
            LayerDisplayOrder.Clear();
            if (ActiveScene is { } scene)
            {
                // Reverse so top visual layer appears at the top of the list (OBS convention)
                for (var i = scene.Sources.Count - 1; i >= 0; i--)
                    LayerDisplayOrder.Add(scene.Sources[i]);

                SourceLayerList.SelectedItem = SelectedSource;
                LayerCountLabel.Text = $"SCENE LAYERS ({scene.Sources.Count})";
                LayerEmptyText.Visibility = scene.Sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                LayerCountLabel.Text = "SCENE LAYERS (0)";
                LayerEmptyText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _suppressLayerSelection = false;
        }
        UpdateLayerActionButtons();
    }

    private void UpdateLayerActionButtons()
    {
        var scene = ActiveScene;
        var sel = SelectedSource;
        var hasSel = scene is not null && sel is not null;
        var idx = hasSel ? scene!.Sources.IndexOf(sel!) : -1;

        LayerUpButton.IsEnabled = hasSel && idx < scene!.Sources.Count - 1;
        LayerDownButton.IsEnabled = hasSel && idx > 0;
        LayerToggleVisButton.IsEnabled = hasSel;
        LayerDeleteButton.IsEnabled = hasSel;
        UpdateCameraButtons();
    }

    private void SourceLayerList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLayerSelection)
            return;

        if (SourceLayerList.SelectedItem is SceneSourceModel src)
        {
            _selectedSourceId = src.Id;
            UpdateSelectionOverlay();
            UpdateLayerActionButtons();
            if (ActiveScene is { } scene)
                UpdateVideoCard(scene);

            if (src.Kind == "Video")
                VideoSourceRadio.IsChecked = true;
            else
                CameraSourceRadio.IsChecked = true;
        }
    }

    private (double X, double Y, double W, double H) ComputeFittedBox(
        double naturalW,
        double naturalH,
        double scale = 1.0,
        bool bottomRightPip = false)
    {
        var cw = (double)_settings.OutputWidth;
        var ch = (double)_settings.OutputHeight;
        var aspect = naturalW / Math.Max(1.0, naturalH);
        var w = cw * scale;
        var h = w / aspect;
        if (h > ch * scale)
        {
            h = ch * scale;
            w = h * aspect;
        }
        w = Math.Max(64, Math.Round(w));
        h = Math.Max(64, Math.Round(h));

        if (bottomRightPip)
        {
            var pad = Math.Round(Math.Min(cw, ch) * 0.03);
            return (Math.Max(0, cw - w - pad), Math.Max(0, ch - h - pad), w, h);
        }

        return (Math.Round((cw - w) / 2.0), Math.Round((ch - h) / 2.0), w, h);
    }

    private async Task AddCameraSourceToSceneAsync(CameraDeviceModel camera, bool save = true)
    {
        if (ActiveScene is not { } scene)
            return;

        var hasExisting = scene.Sources.Count > 0;
        var (x, y, w, h) = ComputeFittedBox(16, 9, scale: hasExisting ? 0.34 : 1.0, bottomRightPip: hasExisting);

        var source = new SceneSourceModel
        {
            Kind = "Camera",
            Name = camera.DisplayName,
            Visible = true,
            X = x,
            Y = y,
            Width = w,
            Height = h,
            NaturalWidth = 1280,
            NaturalHeight = 720,
            CameraId = camera.Id,
            CameraDisplayName = camera.DisplayName,
            AudioVolume = 1.0,
            IsMuted = true
        };

        scene.Sources.Add(source);
        scene.SourceType = scene.PrimaryKind;
        _selectedSourceId = source.Id;

        if (save)
            SaveScenes();

        RefreshSceneList();
        RefreshLayerList();
        RebuildCompositionVisuals();
        UpdateSelectionOverlay();
        await SyncSceneCameraStreamsAsync();
        AppendDiagnostic($"Added camera source '{camera.DisplayName}' to scene '{scene.Name}'.");
    }

    private async void AddCameraSourceButton_Click(object sender, RoutedEventArgs e)
    {
        if (CameraList.SelectedItem is CameraDeviceModel camera)
            await AddCameraSourceToSceneAsync(camera, save: true);
    }

    private async void SwitchCameraButton_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveScene is not { } scene || SelectedSource is not { Kind: "Camera" } src ||
            CameraList.SelectedItem is not CameraDeviceModel camera)
        {
            return;
        }

        src.CameraId = camera.Id;
        src.CameraDisplayName = camera.DisplayName;
        src.Name = camera.DisplayName;
        SaveScenes();
        RefreshLayerList();
        RebuildCompositionVisuals();
        UpdateSelectionOverlay();
        await SyncSceneCameraStreamsAsync();
        AppendDiagnostic($"Switched camera layer to '{camera.DisplayName}' in scene '{scene.Name}'.");
    }

    private void BrowseVideoButton_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveScene is not { } scene)
            return;

        var dialog = new OpenFileDialog
        {
            Title = "Add a video source",
            Filter = "Video files|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.webm|All files|*.*",
            CheckFileExists = true
        };
        dialog.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (dialog.ShowDialog(this) != true)
            return;

        var hasExisting = scene.Sources.Count > 0;
        var (x, y, w, h) = ComputeFittedBox(16, 9, scale: hasExisting ? 0.55 : 1.0, bottomRightPip: false);
        var src = new SceneSourceModel
        {
            Kind = "Video",
            Name = System.IO.Path.GetFileName(dialog.FileName),
            Visible = true,
            X = x,
            Y = y,
            Width = w,
            Height = h,
            NaturalWidth = 1920,
            NaturalHeight = 1080,
            VideoFilePath = dialog.FileName,
            AudioVolume = 1.0,
            IsMuted = false
        };

        scene.Sources.Add(src);
        scene.SourceType = scene.PrimaryKind;
        _selectedSourceId = src.Id;
        SaveScenes();
        RefreshSceneList();
        RefreshLayerList();
        RebuildCompositionVisuals();
        UpdateSelectionOverlay();
        AppendDiagnostic($"Added video source '{src.Name}' to scene '{scene.Name}'.");
    }

    private void ReplaceVideoButton_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveScene is not { } scene || SelectedSource is not { Kind: "Video" } src)
            return;

        var dialog = new OpenFileDialog
        {
            Title = "Replace video source",
            Filter = "Video files|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.webm|All files|*.*",
            CheckFileExists = true
        };
        var folder = System.IO.Path.GetDirectoryName(src.VideoFilePath);
        dialog.InitialDirectory = !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder)
            ? folder
            : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (dialog.ShowDialog(this) != true)
            return;

        src.VideoFilePath = dialog.FileName;
        src.Name = System.IO.Path.GetFileName(dialog.FileName);
        if (_videoElements.TryGetValue(src.Id, out var media))
        {
            media.Stop();
            media.Close();
            media.Source = new Uri(dialog.FileName, UriKind.Absolute);
            media.Play();
        }
        SaveScenes();
        RefreshLayerList();
        UpdateVideoCard(scene);
        UpdateSelectionOverlay();
        AppendDiagnostic($"Replaced video source with '{src.Name}'.");
    }

    private void MoveLayerUp_Click(object sender, RoutedEventArgs e) => MoveSelectedLayer(+1);
    private void MoveLayerDown_Click(object sender, RoutedEventArgs e) => MoveSelectedLayer(-1);

    private void MoveSelectedLayer(int delta)
    {
        if (ActiveScene is not { } scene || SelectedSource is not { } sel)
            return;

        var idx = scene.Sources.IndexOf(sel);
        var nextIdx = Math.Clamp(idx + delta, 0, scene.Sources.Count - 1);
        if (idx < 0 || nextIdx == idx)
            return;

        scene.Sources.RemoveAt(idx);
        scene.Sources.Insert(nextIdx, sel);
        SaveScenes();
        RefreshLayerList();
        RebuildCompositionVisuals();
        UpdateSelectionOverlay();
        AppendDiagnostic($"Moved layer '{sel.Name}' {(delta > 0 ? "up (above)" : "down (below)")}.");
    }

    private void ToggleSelectedLayerVisibility_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSource is not { } sel)
            return;

        sel.Visible = !sel.Visible;
        SaveScenes();
        RefreshLayerList();
        RebuildCompositionVisuals();
        UpdateSelectionOverlay();
    }

    private async void DeleteSelectedLayer_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveScene is not { } scene || SelectedSource is not { } sel)
            return;

        scene.Sources.Remove(sel);
        scene.SourceType = scene.PrimaryKind;
        _selectedSourceId = scene.Sources.LastOrDefault()?.Id;
        SaveScenes();
        RefreshSceneList();
        RefreshLayerList();
        RebuildCompositionVisuals();
        UpdateSelectionOverlay();
        await SyncSceneCameraStreamsAsync();
        AppendDiagnostic($"Deleted {sel.Kind.ToLowerInvariant()} source '{sel.Name}' from scene '{scene.Name}'.");
    }

    #endregion

    #region OBS-Style Interactive Drag, 8-Handle Resize, Alignment & Keyboard Nudge

    private void BuildSelectionOverlay()
    {
        SelectionOverlayCanvas.Children.Clear();
        _resizeThumbs.Clear();

        _selectionBox = new Border
        {
            BorderBrush = (Brush)FindResource("AccentBrush"),
            BorderThickness = new Thickness(3),
            Background = new SolidColorBrush(Color.FromArgb(14, 61, 123, 253)),
            Visibility = Visibility.Collapsed
        };

        _moveThumb = new Thumb
        {
            Cursor = Cursors.SizeAll,
            Opacity = 0,
            Background = Brushes.Transparent
        };
        _moveThumb.DragDelta += MoveThumb_DragDelta;
        _moveThumb.DragCompleted += (_, _) => SaveScenes();
        _selectionBox.Child = _moveThumb;

        _selectionLabelText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 20,
            FontWeight = FontWeights.SemiBold
        };
        _selectionLabelChip = new Border
        {
            Background = (Brush)FindResource("AccentBrush"),
            CornerRadius = new CornerRadius(4, 4, 0, 0),
            Padding = new Thickness(10, 3, 10, 3),
            Child = _selectionLabelText,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };

        SelectionOverlayCanvas.Children.Add(_selectionBox);
        SelectionOverlayCanvas.Children.Add(_selectionLabelChip);

        var handleDefs = new (string Dir, Cursor Cursor)[]
        {
            ("nw", Cursors.SizeNWSE),
            ("n", Cursors.SizeNS),
            ("ne", Cursors.SizeNESW),
            ("e", Cursors.SizeWE),
            ("se", Cursors.SizeNWSE),
            ("s", Cursors.SizeNS),
            ("sw", Cursors.SizeNESW),
            ("w", Cursors.SizeWE)
        };

        foreach (var (dir, cursor) in handleDefs)
        {
            var thumb = new Thumb
            {
                Tag = dir,
                Width = 20,
                Height = 20,
                Cursor = cursor,
                Visibility = Visibility.Collapsed,
                Template = CreateHandleTemplate()
            };
            thumb.DragDelta += ResizeThumb_DragDelta;
            thumb.DragCompleted += (_, _) => SaveScenes();
            _resizeThumbs.Add(thumb);
            SelectionOverlayCanvas.Children.Add(thumb);
        }
    }

    private ControlTemplate CreateHandleTemplate()
    {
        var template = new ControlTemplate(typeof(Thumb));
        var factory = new FrameworkElementFactory(typeof(Border));
        factory.SetValue(Border.BackgroundProperty, Brushes.White);
        factory.SetValue(Border.BorderBrushProperty, FindResource("AccentBrush"));
        factory.SetValue(Border.BorderThicknessProperty, new Thickness(3));
        factory.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
        template.VisualTree = factory;
        return template;
    }

    private void UpdateSelectionOverlay()
    {
        if (_selectionBox is null || _selectionLabelChip is null)
            return;

        var sel = SelectedSource;
        if (sel is null || !sel.Visible)
        {
            _selectionBox.Visibility = Visibility.Collapsed;
            _selectionLabelChip.Visibility = Visibility.Collapsed;
            foreach (var t in _resizeThumbs)
                t.Visibility = Visibility.Collapsed;
            CanvasSelectionToolbar.Visibility = Visibility.Collapsed;
            return;
        }

        _selectionBox.Visibility = Visibility.Visible;
        _selectionBox.Width = Math.Max(32, sel.Width);
        _selectionBox.Height = Math.Max(32, sel.Height);
        Canvas.SetLeft(_selectionBox, sel.X);
        Canvas.SetTop(_selectionBox, sel.Y);

        _selectionLabelChip.Visibility = Visibility.Visible;
        if (_selectionLabelText is not null)
            _selectionLabelText.Text = $"{sel.Name}  {sel.Width:0}×{sel.Height:0}";
        Canvas.SetLeft(_selectionLabelChip, sel.X);
        Canvas.SetTop(_selectionLabelChip, Math.Max(0, sel.Y - 34));

        var left = sel.X;
        var top = sel.Y;
        var w = Math.Max(32, sel.Width);
        var h = Math.Max(32, sel.Height);
        var half = 10.0;

        foreach (var thumb in _resizeThumbs)
        {
            thumb.Visibility = Visibility.Visible;
            var dir = (string)thumb.Tag;
            var hx = dir.Contains('w') ? left - half : dir.Contains('e') ? left + w - half : left + w / 2.0 - half;
            var hy = dir.Contains('n') ? top - half : dir.Contains('s') ? top + h - half : top + h / 2.0 - half;
            Canvas.SetLeft(thumb, hx);
            Canvas.SetTop(thumb, hy);
        }

        CanvasSelectionToolbar.Visibility = Visibility.Visible;
        SelectedSourceChipName.Text = sel.Name;
        SelectedSourceCoordsText.Text = $"{sel.X:0},{sel.Y:0} · {sel.Width:0}×{sel.Height:0}";
    }

    private void ApplySelectedTransformToVisual()
    {
        if (SelectedSource is not { } sel)
            return;

        if (_sourceVisuals.TryGetValue(sel.Id, out var el))
        {
            Canvas.SetLeft(el, sel.X);
            Canvas.SetTop(el, sel.Y);
            el.Width = Math.Max(32, sel.Width);
            el.Height = Math.Max(32, sel.Height);
        }
        UpdateSelectionOverlay();
    }

    private void SelectionOverlayCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ActiveScene is not { } scene)
            return;

        var pt = e.GetPosition(SelectionOverlayCanvas);
        SceneSourceModel? hit = null;
        for (var i = scene.Sources.Count - 1; i >= 0; i--)
        {
            var src = scene.Sources[i];
            if (!src.Visible)
                continue;
            if (pt.X >= src.X && pt.X <= src.X + src.Width &&
                pt.Y >= src.Y && pt.Y <= src.Y + src.Height)
            {
                hit = src;
                break;
            }
        }

        _selectedSourceId = hit?.Id;
        _suppressLayerSelection = true;
        try { SourceLayerList.SelectedItem = hit; }
        finally { _suppressLayerSelection = false; }

        UpdateSelectionOverlay();
        UpdateLayerActionButtons();
        if (hit is not null)
            e.Handled = true;
    }

    private void MoveThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (SelectedSource is not { } sel || sel.Locked)
            return;

        var nx = Math.Round(sel.X + e.HorizontalChange);
        var ny = Math.Round(sel.Y + e.VerticalChange);

        const double snap = 14;
        var cw = (double)_settings.OutputWidth;
        var ch = (double)_settings.OutputHeight;
        if (Math.Abs(nx) < snap) nx = 0;
        if (Math.Abs(ny) < snap) ny = 0;
        if (Math.Abs(nx + sel.Width - cw) < snap) nx = cw - sel.Width;
        if (Math.Abs(ny + sel.Height - ch) < snap) ny = ch - sel.Height;
        if (Math.Abs(nx - (cw - sel.Width) / 2.0) < snap) nx = Math.Round((cw - sel.Width) / 2.0);
        if (Math.Abs(ny - (ch - sel.Height) / 2.0) < snap) ny = Math.Round((ch - sel.Height) / 2.0);

        sel.X = nx;
        sel.Y = ny;
        ApplySelectedTransformToVisual();
    }

    private void ResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (SelectedSource is not { } sel || sel.Locked || sender is not Thumb thumb)
            return;

        var dir = (string)thumb.Tag;
        const double minSize = 48;
        var nx = sel.X;
        var ny = sel.Y;
        var nw = sel.Width;
        var nh = sel.Height;
        var aspect = sel.Width / Math.Max(1.0, sel.Height);
        var isCorner = dir.Length == 2;

        if (dir.Contains('e'))
            nw = Math.Max(minSize, Math.Round(sel.Width + e.HorizontalChange));
        if (dir.Contains('s'))
            nh = Math.Max(minSize, Math.Round(sel.Height + e.VerticalChange));
        if (dir.Contains('w'))
        {
            var clampedW = Math.Max(minSize, Math.Round(sel.Width - e.HorizontalChange));
            nx = sel.X + (sel.Width - clampedW);
            nw = clampedW;
        }
        if (dir.Contains('n'))
        {
            var clampedH = Math.Max(minSize, Math.Round(sel.Height - e.VerticalChange));
            ny = sel.Y + (sel.Height - clampedH);
            nh = clampedH;
        }

        if (isCorner && Keyboard.Modifiers != ModifierKeys.Shift)
        {
            if (Math.Abs(e.HorizontalChange) >= Math.Abs(e.VerticalChange))
            {
                var targetH = Math.Max(minSize, Math.Round(nw / aspect));
                if (dir.Contains('n'))
                    ny = sel.Y + (sel.Height - targetH);
                nh = targetH;
            }
            else
            {
                var targetW = Math.Max(minSize, Math.Round(nh * aspect));
                if (dir.Contains('w'))
                    nx = sel.X + (sel.Width - targetW);
                nw = targetW;
            }
        }

        sel.X = Math.Round(nx);
        sel.Y = Math.Round(ny);
        sel.Width = Math.Round(nw);
        sel.Height = Math.Round(nh);
        ApplySelectedTransformToVisual();
    }

    private void NudgeLeft_Click(object sender, RoutedEventArgs e) => NudgeSelected(-10, 0);
    private void NudgeRight_Click(object sender, RoutedEventArgs e) => NudgeSelected(10, 0);
    private void NudgeUp_Click(object sender, RoutedEventArgs e) => NudgeSelected(0, -10);
    private void NudgeDown_Click(object sender, RoutedEventArgs e) => NudgeSelected(0, 10);

    private void NudgeSelected(double dx, double dy)
    {
        if (SelectedSource is not { } sel || sel.Locked)
            return;

        sel.X += dx;
        sel.Y += dy;
        ApplySelectedTransformToVisual();
        SaveScenes();
    }

    private void AlignCenterH_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSource is not { } sel) return;
        sel.X = Math.Round((_settings.OutputWidth - sel.Width) / 2.0);
        ApplySelectedTransformToVisual();
        SaveScenes();
    }

    private void AlignCenterV_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSource is not { } sel) return;
        sel.Y = Math.Round((_settings.OutputHeight - sel.Height) / 2.0);
        ApplySelectedTransformToVisual();
        SaveScenes();
    }

    private void AlignFit_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSource is not { } sel) return;
        var natW = sel.NaturalWidth > 0 ? sel.NaturalWidth : sel.Width;
        var natH = sel.NaturalHeight > 0 ? sel.NaturalHeight : sel.Height;
        var (x, y, w, h) = ComputeFittedBox(natW, natH, scale: 1.0);
        sel.X = x;
        sel.Y = y;
        sel.Width = w;
        sel.Height = h;
        ApplySelectedTransformToVisual();
        SaveScenes();
    }

    private void AlignFill_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSource is not { } sel) return;
        sel.X = 0;
        sel.Y = 0;
        sel.Width = _settings.OutputWidth;
        sel.Height = _settings.OutputHeight;
        ApplySelectedTransformToVisual();
        SaveScenes();
    }

    #endregion

    #region Output Resolution & Settings

    private void ApplyOutputSettingsToUi()
    {
        _suppressOutputSettingChange = true;
        try
        {
            CanvasStageGrid.Width = _settings.OutputWidth;
            CanvasStageGrid.Height = _settings.OutputHeight;
            CompositionCanvas.Width = _settings.OutputWidth;
            CompositionCanvas.Height = _settings.OutputHeight;
            SelectionOverlayCanvas.Width = _settings.OutputWidth;
            SelectionOverlayCanvas.Height = _settings.OutputHeight;

            var matchedPreset = ResolutionPresets.FirstOrDefault(p =>
                p.Id != "custom" && p.Width == _settings.OutputWidth && p.Height == _settings.OutputHeight)
                ?? ResolutionPresets.Last();
            ResolutionCombo.SelectedItem = matchedPreset;
            FpsCombo.SelectedItem = _settings.OutputFps;
            CustomWidthBox.Text = _settings.OutputWidth.ToString();
            CustomHeightBox.Text = _settings.OutputHeight.ToString();
            ActiveDimensionsLabel.Text = $"Active: {_settings.OutputWidth} × {_settings.OutputHeight}";
            PreventDistortionCheck.IsChecked = _settings.PreventDistortion;
            AutoCheckUpdatesCheck.IsChecked = _settings.AutoCheckUpdates;

            var formatText = $"{_settings.OutputWidth} × {_settings.OutputHeight} · {_settings.OutputFps} FPS";
            PreviewInfoText.Text = formatText;
            StatusFormatText.Text = formatText;
            SettingsOutputFormatText.Text = formatText;
        }
        finally
        {
            _suppressOutputSettingChange = false;
        }
    }

    private void ChangeCanvasResolution(int newWidth, int newHeight, int newFps, string presetId)
    {
        var (cleanW, cleanH, valid) = SceneStore.SanitizeResolution(newWidth, newHeight);
        if (!valid)
        {
            CustomResolutionErrorText.Text = "Unsupported resolution. Enter width 160–3840 and height 120–2160.";
            CustomResolutionErrorText.Visibility = Visibility.Visible;
            return;
        }

        CustomResolutionErrorText.Visibility = Visibility.Collapsed;
        var prevW = (double)_settings.OutputWidth;
        var prevH = (double)_settings.OutputHeight;

        if (cleanW != _settings.OutputWidth || cleanH != _settings.OutputHeight)
        {
            var sx = cleanW / prevW;
            var sy = cleanH / prevH;
            foreach (var scene in Scenes)
            {
                foreach (var src in scene.Sources)
                {
                    src.X = Math.Round(src.X * sx);
                    src.Y = Math.Round(src.Y * sy);
                    src.Width = Math.Max(48, Math.Round(src.Width * sx));
                    src.Height = Math.Max(48, Math.Round(src.Height * sy));
                }
            }
            SaveScenes();
        }

        _settings.OutputWidth = cleanW;
        _settings.OutputHeight = cleanH;
        _settings.OutputFps = newFps;
        _settings.OutputPreset = presetId;
        _sceneStore.SaveSettings(_settings);

        _compositeTimer.Interval = TimeSpan.FromMilliseconds(1000.0 / Math.Clamp(_settings.OutputFps, 15, 60));
        _frameWriter.EnsureConfigured(cleanW, cleanH, _nativeCamera is not null);

        ApplyOutputSettingsToUi();
        RebuildCompositionVisuals();
        UpdateSelectionOverlay();

        if (_nativeCamera is not null)
        {
            OutputDeviceText.Text = $"Live · Nexus Virtual Camera ({cleanW}×{cleanH} @ {newFps} FPS)";
        }

        AppendDiagnostic($"Canvas & virtual camera output updated to {cleanW} × {cleanH} @ {newFps} FPS.");
    }

    private void OutputPreset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressOutputSettingChange || ResolutionCombo.SelectedItem is not ResolutionPresetItem preset)
            return;

        if (preset.Id == "custom")
        {
            _settings.OutputPreset = "custom";
            _sceneStore.SaveSettings(_settings);
            return;
        }

        ChangeCanvasResolution(preset.Width, preset.Height, _settings.OutputFps, preset.Id);
    }

    private void OutputFps_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressOutputSettingChange || FpsCombo.SelectedItem is not int fps)
            return;

        ChangeCanvasResolution(_settings.OutputWidth, _settings.OutputHeight, fps, _settings.OutputPreset);
    }

    private void ApplyCustomResolution_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(CustomWidthBox.Text.Trim(), out var w) ||
            !int.TryParse(CustomHeightBox.Text.Trim(), out var h))
        {
            CustomResolutionErrorText.Text = "Enter valid numeric width and height values.";
            CustomResolutionErrorText.Visibility = Visibility.Visible;
            return;
        }

        var matched = ResolutionPresets.FirstOrDefault(p => p.Id != "custom" && p.Width == w && p.Height == h);
        ChangeCanvasResolution(w, h, _settings.OutputFps, matched?.Id ?? "custom");
    }

    private void PreventDistortionCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressOutputSettingChange || _settings is null)
            return;

        _settings.PreventDistortion = PreventDistortionCheck.IsChecked == true;
        _sceneStore.SaveSettings(_settings);
        RebuildCompositionVisuals();
    }

    #endregion

    #region Virtual Camera Output Pipeline (Supports Video, Camera & Multi-Source Scenes)

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _outputRequested = true;
            StartCompositedVirtualCamera();
            _reconnectTimer.Start();
        }
        catch (Exception ex)
        {
            AppendDiagnostic($"Start failed: {ex.Message}");
            _compositeTimer.Stop();
            _frameWriter.MarkInactive();
            _nativeCamera?.Dispose();
            _nativeCamera = null;
            _outputRequested = false;
            SetState(NexusConnectionState.Faulted, $"Nexus Virtual Camera could not start: {ex.Message}");
        }
    }

    private void StartCompositedVirtualCamera()
    {
        SetState(NexusConnectionState.Starting, "Starting Nexus Virtual Camera composited media pipeline...");
        _frameWriter.EnsureConfigured(_settings.OutputWidth, _settings.OutputHeight, active: true);

        var candidate = new NativeVirtualCameraClient();
        try
        {
            candidate.CreateComposited("Nexus Virtual Camera");
            candidate.Start();
        }
        catch
        {
            try { candidate.Dispose(); } catch { }
            throw;
        }

        var previous = _nativeCamera;
        _nativeCamera = candidate;
        try { previous?.Dispose(); } catch { }

        _compositeTimer.Start();
        StartButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        OutputDeviceText.Text = $"Live · Nexus Virtual Camera ({_settings.OutputWidth}×{_settings.OutputHeight} @ {_settings.OutputFps} FPS)";
        SetState(NexusConnectionState.Running, "Nexus Virtual Camera is live.");
        AppendDiagnostic($"Started composited virtual camera output ({_settings.OutputWidth}×{_settings.OutputHeight} @ {_settings.OutputFps} FPS) at {candidate.SymbolicLink}.");
    }

    private void CompositeTimer_Tick(object? sender, EventArgs e)
    {
        if (_nativeCamera is null || _closePending)
            return;

        var w = _settings.OutputWidth;
        var h = _settings.OutputHeight;
        var stride = w * 4;
        var neededBytes = checked(stride * h);

        if (_renderTarget is null || _compositeBuffer is null || _compositeBufferW != w || _compositeBufferH != h)
        {
            _renderTarget = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            _compositeBuffer = new byte[neededBytes];
            _compositeBufferW = w;
            _compositeBufferH = h;
        }

        try
        {
            using (var dc = _compositeVisual.RenderOpen())
            {
                var brush = new VisualBrush(CompositionCanvas)
                {
                    Stretch = Stretch.Fill,
                    AlignmentX = AlignmentX.Left,
                    AlignmentY = AlignmentY.Top
                };
                dc.DrawRectangle(brush, null, new Rect(0, 0, w, h));
            }

            _renderTarget.Render(_compositeVisual);
            _renderTarget.CopyPixels(_compositeBuffer, stride, 0);
            _frameWriter.WriteFrame(w, h, _compositeBuffer);
        }
        catch
        {
            // Keep render loop resilient across transient frame state updates
        }
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        await StopOutputAsync(userInitiated: true);
    }

    private Task StopOutputAsync(bool userInitiated)
    {
        _reconnectTimer.Stop();
        _compositeTimer.Stop();
        _frameWriter.MarkInactive();

        if (userInitiated)
            _outputRequested = false;

        SetState(NexusConnectionState.Stopping, "Stopping Nexus Virtual Camera...");
        try
        {
            _nativeCamera?.Dispose();
            _nativeCamera = null;
            OutputDeviceText.Text = "Output device is stopped";
            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            SetState(NexusConnectionState.Idle, "Nexus Virtual Camera stopped.");
        }
        catch (Exception ex)
        {
            AppendDiagnostic($"Stop failed: {ex.Message}");
            SetState(NexusConnectionState.Faulted, "Cleanup failed; inspect diagnostics.");
        }
        return Task.CompletedTask;
    }

    private async void ReconnectTimer_Tick(object? sender, EventArgs e)
    {
        if (_closePending || ActiveScene is not { } scene)
            return;

        var missingCamera = scene.Sources.Any(s =>
            s.Kind == "Camera" &&
            !string.IsNullOrWhiteSpace(s.CameraId) &&
            !BrowserCameraBridgeService.IsBrowserCameraId(s.CameraId) &&
            _captureManager.GetLatestFrame(s.CameraId!) is null);

        if (missingCamera)
        {
            try
            {
                await SyncSceneCameraStreamsAsync();
            }
            catch
            {
            }
        }
    }

    #endregion

    #region Scenes & Audio Controls

    private async void SceneList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSceneSelection || ActiveScene is not { } scene)
            return;

        HideSceneEditors();
        _selectedSourceId = scene.Sources.LastOrDefault()?.Id;
        await ActivateCurrentSceneAsync();
        AppendDiagnostic($"Switched to scene '{scene.Name}'.");
    }

    private void SourceTypeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressSourceTypeChange || VideoSourcePanel is null || CameraSourcePanel is null || sender is not RadioButton radio)
            return;

        var isVideo = radio.Tag?.ToString() == "Video";
        VideoSourcePanel.Visibility = isVideo ? Visibility.Visible : Visibility.Collapsed;
        CameraSourcePanel.Visibility = isVideo ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SceneVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _suppressSceneAudioChange || SceneList is null || ActiveScene is not { } scene)
            return;

        scene.AudioVolume = e.NewValue;
        ApplyAudioToSceneVideos(scene);
        UpdateAudioStatus(scene);
        SaveScenes();
    }

    private void SceneMuteToggle_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveScene is not { } scene)
            return;

        scene.IsMuted = SceneMuteToggle.IsChecked == true;
        ApplyAudioToSceneVideos(scene);
        UpdateAudioStatus(scene);
        SaveScenes();
    }

    private void ApplyAudioToSceneVideos(CameraSceneModel scene)
    {
        foreach (var src in scene.Sources.Where(s => s.Kind == "Video"))
        {
            if (_videoElements.TryGetValue(src.Id, out var media))
            {
                media.Volume = scene.IsMuted || src.IsMuted ? 0 : Math.Clamp(scene.AudioVolume * src.AudioVolume, 0, 1);
            }
        }
    }

    private void AddSceneButton_Click(object sender, RoutedEventArgs e)
    {
        _renamingScene = null;
        var index = Scenes.Count + 1;
        while (Scenes.Any(scene => string.Equals(scene.Name, $"Scene {index}", StringComparison.OrdinalIgnoreCase)))
            index++;
        ShowSceneEditor("New scene name", $"Scene {index}");
    }

    private void RenameSceneButton_Click(object sender, RoutedEventArgs e) => BeginRenameScene();

    private void BeginRenameScene()
    {
        if (ActiveScene is not { } scene)
            return;

        _renamingScene = scene;
        ShowSceneEditor("Rename scene", scene.Name);
    }

    private void ShowSceneEditor(string label, string text)
    {
        SceneDeleteConfirm.Visibility = Visibility.Collapsed;
        SceneEditorLabel.Text = label;
        SceneEditorLabel.Foreground = (Brush)FindResource("TextSecondary");
        NewSceneNameText.Text = text;
        SceneEditor.Visibility = Visibility.Visible;
        NewSceneNameText.Focus();
        NewSceneNameText.SelectAll();
    }

    private void HideSceneEditors()
    {
        var editorHadFocus = SceneEditor.IsKeyboardFocusWithin || SceneDeleteConfirm.IsKeyboardFocusWithin;
        SceneEditor.Visibility = Visibility.Collapsed;
        SceneDeleteConfirm.Visibility = Visibility.Collapsed;
        _renamingScene = null;
        if (editorHadFocus)
            FocusSelectedScene();
    }

    private void FocusSelectedScene()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (SceneList.SelectedItem is not null &&
                SceneList.ItemContainerGenerator.ContainerFromItem(SceneList.SelectedItem) is UIElement item)
                item.Focus();
            else
                SceneList.Focus();
        }));
    }

    private void SceneEditorConfirm_Click(object sender, RoutedEventArgs e) => CommitSceneEditor();
    private void SceneEditorCancel_Click(object sender, RoutedEventArgs e) => HideSceneEditors();

    private void NewSceneNameText_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitSceneEditor();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            HideSceneEditors();
            e.Handled = true;
        }
    }

    private void CommitSceneEditor()
    {
        var name = NewSceneNameText.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowSceneEditorError("Enter a scene name.");
            return;
        }

        if (Scenes.Any(scene => !ReferenceEquals(scene, _renamingScene) &&
                                string.Equals(scene.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowSceneEditorError($"A scene named '{name}' already exists.");
            return;
        }

        if (_renamingScene is { } renaming)
        {
            var previousName = renaming.Name;
            renaming.Name = name;
            HideSceneEditors();
            SaveScenes();
            RefreshSceneList();
            UpdateSceneControls();
            AppendDiagnostic($"Renamed scene '{previousName}' to '{name}'.");
            return;
        }

        var scene = new CameraSceneModel { Name = name };
        HideSceneEditors();
        Scenes.Add(scene);
        SceneList.SelectedItem = scene;
        SceneList.ScrollIntoView(scene);
        FocusSelectedScene();
        NewSceneNameText.Clear();
        SaveScenes();
        UpdateSceneControls();
        AppendDiagnostic($"Created scene '{scene.Name}'.");
    }

    private void ShowSceneEditorError(string message)
    {
        SceneEditorLabel.Text = message;
        SceneEditorLabel.Foreground = (Brush)FindResource("DangerBrush");
        NewSceneNameText.Focus();
        NewSceneNameText.SelectAll();
    }

    private void SceneList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(SceneList, e.OriginalSource as DependencyObject) is ListBoxItem)
            BeginRenameScene();
    }

    private void SceneList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F2)
        {
            BeginRenameScene();
            e.Handled = true;
        }
        else if (e.Key == Key.Delete)
        {
            DeleteSceneButton_Click(sender, e);
            e.Handled = true;
        }
    }

    private void DeleteSceneButton_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveScene is not { } scene || Scenes.Count <= 1)
            return;

        SceneEditor.Visibility = Visibility.Collapsed;
        SceneDeleteText.Text = $"Delete scene '{scene.Name}'?";
        SceneDeleteConfirm.Visibility = Visibility.Visible;
        SceneDeleteConfirmButton.Focus();
    }

    private void SceneDeleteCancel_Click(object sender, RoutedEventArgs e) => HideSceneEditors();

    private void SceneDeleteConfirm_Click(object sender, RoutedEventArgs e)
    {
        HideSceneEditors();
        if (ActiveScene is not { } scene || Scenes.Count <= 1)
            return;

        var index = SceneList.SelectedIndex;
        Scenes.Remove(scene);
        SceneList.SelectedIndex = Math.Clamp(index, 0, Scenes.Count - 1);
        SaveScenes();
        UpdateSceneControls();
        AppendDiagnostic($"Deleted scene '{scene.Name}'.");
    }

    private void UpdateSceneControls()
    {
        var hasScene = ActiveScene is not null;
        DeleteSceneButton.IsEnabled = hasScene && Scenes.Count > 1;
        RenameSceneButton.IsEnabled = hasScene;
        if (ActiveScene is { } scene)
        {
            SourceSceneText.Text = scene.Name;
            _suppressSceneAudioChange = true;
            try
            {
                UpdateVideoCard(scene);
                SceneVolumeSlider.Value = Math.Clamp(scene.AudioVolume, 0, 1);
                SceneMuteToggle.IsChecked = scene.IsMuted;
                UpdateAudioStatus(scene);
            }
            finally
            {
                _suppressSceneAudioChange = false;
            }
        }
        UpdateCameraButtons();
    }

    private void UpdateVideoCard(CameraSceneModel scene, bool failed = false)
    {
        var target = SelectedSource?.Kind == "Video"
            ? SelectedSource
            : scene.Sources.LastOrDefault(s => s.Kind == "Video");

        if (target is null)
        {
            VideoFileCard.Visibility = Visibility.Collapsed;
            return;
        }

        VideoFileCard.Visibility = Visibility.Visible;
        VideoFileText.Text = target.Name;
        VideoPathText.Text = target.VideoFilePath ?? string.Empty;

        var exists = !string.IsNullOrWhiteSpace(target.VideoFilePath) && File.Exists(target.VideoFilePath);
        var (status, brush) = !exists ? ("File not found", "DangerBrush")
            : failed ? ("Could not be played", "DangerBrush")
            : _nativeCamera is not null ? ("Streaming to Virtual Camera", "SuccessBrush")
            : ("Ready in canvas", "SuccessBrush");

        VideoStatusText.Text = status;
        VideoStatusDot.Fill = (Brush)FindResource(brush);
    }

    private void UpdateAudioStatus(CameraSceneModel scene)
    {
        var volume = Math.Clamp(scene.AudioVolume, 0, 1);
        AudioLevelText.Text = $"{volume * 100:0}%";
        if (scene.IsMuted)
        {
            AudioStatusText.Text = "Muted";
            AudioStatusDot.Fill = (Brush)FindResource("DangerBrush");
        }
        else if (volume <= 0)
        {
            AudioStatusText.Text = "Volume at 0%";
            AudioStatusDot.Fill = (Brush)FindResource("WarningBrush");
        }
        else
        {
            AudioStatusText.Text = $"Audio on · {20 * Math.Log10(volume):0.0} dB";
            AudioStatusDot.Fill = (Brush)FindResource("SuccessBrush");
        }
    }

    private void RefreshSceneList()
    {
        var selected = SceneList.SelectedItem;
        _suppressSceneSelection = true;
        try
        {
            SceneList.Items.Refresh();
            if (!ReferenceEquals(SceneList.SelectedItem, selected))
                SceneList.SelectedItem = selected;
        }
        finally
        {
            _suppressSceneSelection = false;
        }
    }

    private void SaveScenes()
    {
        try
        {
            _sceneStore.Save(Scenes);
        }
        catch (Exception ex)
        {
            AppendDiagnostic($"Could not save scenes: {ex.Message}");
        }
    }

    #endregion

    #region Auto-Update System

    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        await CheckUpdatesAsync(silentOnUpToDate: false);
    }

    private void AutoCheckUpdatesCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressOutputSettingChange || _settings is null)
            return;

        _settings.AutoCheckUpdates = AutoCheckUpdatesCheck.IsChecked == true;
        _sceneStore.SaveSettings(_settings);
    }

    private async Task CheckUpdatesAsync(bool silentOnUpToDate)
    {
        CheckUpdatesButton.IsEnabled = false;
        CheckUpdatesLabel.Text = "Checking...";
        UpdateErrorBanner.Visibility = Visibility.Collapsed;

        try
        {
            var release = await _updater.CheckLatestReleaseAsync(_lifetime.Token);
            _latestRelease = release;

            var isNewer = AutoUpdaterService.CompareVersions(release.Version, _installedVersion) > 0;
            UpdateReleaseCard.Visibility = Visibility.Visible;
            ReleaseTitleText.Text = release.Name;
            ReleaseMetaText.Text = $"Tag {release.TagName}" +
                (release.PublishedAt.HasValue ? $" · Published {release.PublishedAt.Value.LocalDateTime:g}" : "");
            ReleaseAssetText.Text = release.MsiAsset is { Size: > 0 } a
                ? $"{a.Name} ({a.Size / (1024.0 * 1024.0):0.1} MB)"
                : release.MsiAsset?.Name ?? "NexusVirtualCamera-Setup.msi";
            ReleaseNotesText.Text = string.IsNullOrWhiteSpace(release.Body)
                ? "Release assets verified via GitHub Releases."
                : release.Body;

            if (isNewer)
            {
                ReleaseBadgeText.Text = "UPDATE AVAILABLE";
                ReleaseBadgeText.Foreground = (Brush)FindResource("AccentHover");
                ReleaseBadgeBorder.Background = (Brush)FindResource("AccentSubtle");
                UpdateButton.Visibility = Visibility.Visible;
                UpdateButton.IsEnabled = true;
                DownloadUpdateButtonText.Text = $"Download {release.TagName}";

                UpdateAvailableBadge.Visibility = Visibility.Visible;
                UpdateBadgeText.Text = $"Update {release.TagName} available";
                AppendDiagnostic($"New release detected: {release.TagName} (installed v{_installedVersion}).");
            }
            else
            {
                ReleaseBadgeText.Text = "UP TO DATE";
                ReleaseBadgeText.Foreground = (Brush)FindResource("SuccessBrush");
                ReleaseBadgeBorder.Background = new SolidColorBrush(Color.FromArgb(38, 52, 199, 123));
                UpdateButton.Visibility = Visibility.Collapsed;
                UpdateAvailableBadge.Visibility = Visibility.Collapsed;

                if (!silentOnUpToDate)
                    AppendDiagnostic($"Nexus Virtual Camera v{_installedVersion} is up to date.");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!silentOnUpToDate)
            {
                UpdateErrorText.Text = $"Could not check for updates: {ex.Message}";
                UpdateErrorBanner.Visibility = Visibility.Visible;
            }
            AppendDiagnostic($"Update check failed: {ex.Message}");
        }
        finally
        {
            CheckUpdatesButton.IsEnabled = true;
            CheckUpdatesLabel.Text = "Check now";
        }
    }

    private async void DownloadUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_latestRelease?.MsiAsset is not { } asset)
            return;

        _updateDownloadCts?.Cancel();
        _updateDownloadCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _verifiedDownload = null;

        UpdateErrorBanner.Visibility = Visibility.Collapsed;
        UpdateIntegrityBorder.Visibility = Visibility.Collapsed;
        InstallRestartButton.Visibility = Visibility.Collapsed;
        UpdateProgressPanel.Visibility = Visibility.Visible;
        UpdateProgressBar.Value = 0;
        UpdateProgressLabel.Text = $"Downloading {asset.Name}...";
        UpdateProgressStats.Text = "Starting...";

        UpdateButton.IsEnabled = false;
        TopUpdateButton.IsEnabled = false;
        CancelDownloadButton.Visibility = Visibility.Visible;

        try
        {
            var progress = new Progress<UpdateDownloadProgress>(p =>
            {
                UpdateProgressBar.Value = p.Percentage;
                UpdateProgressLabel.Text = $"Downloading ({p.Percentage}%)...";
                var mbRecv = p.BytesReceived / (1024.0 * 1024.0);
                var mbTotal = p.TotalBytes > 0 ? p.TotalBytes / (1024.0 * 1024.0) : 0;
                var speedKb = p.BytesPerSecond / 1024.0;
                UpdateProgressStats.Text = p.TotalBytes > 0
                    ? $"{mbRecv:0.1} / {mbTotal:0.1} MB · {speedKb:0} KB/s"
                    : $"{mbRecv:0.1} MB · {speedKb:0} KB/s";
            });

            var result = await _updater.DownloadAndVerifyAsync(asset, progress, _updateDownloadCts.Token);
            _verifiedDownload = result;

            UpdateProgressBar.Value = 100;
            UpdateProgressLabel.Text = "Download & verification complete";
            UpdateIntegrityBorder.Visibility = Visibility.Visible;

            if (result.HashMatched == true)
            {
                UpdateIntegrityBorder.BorderBrush = (Brush)FindResource("SuccessBrush");
                UpdateIntegrityTitle.Text = "SHA-256 Checksum Verified";
                UpdateIntegrityTitle.Foreground = (Brush)FindResource("SuccessBrush");
            }
            else
            {
                UpdateIntegrityBorder.BorderBrush = (Brush)FindResource("BorderStrong");
                UpdateIntegrityTitle.Text = "SHA-256 Computed (No upstream digest published)";
                UpdateIntegrityTitle.Foreground = (Brush)FindResource("TextPrimary");
            }

            UpdateIntegrityHash.Text = $"SHA-256: {result.ComputedSha256}" +
                (result.SignerSubject is not null ? $"\nSignature: {result.SignerSubject}" : "\nSignature: Unsigned community MSI");

            UpdateButton.Visibility = Visibility.Collapsed;
            InstallRestartButton.Visibility = Visibility.Visible;
            AppendDiagnostic($"Verified update MSI SHA-256: {result.ComputedSha256}");
        }
        catch (OperationCanceledException)
        {
            UpdateProgressPanel.Visibility = Visibility.Collapsed;
            UpdateErrorText.Text = "Download canceled safely.";
            UpdateErrorBanner.Visibility = Visibility.Visible;
            AppendDiagnostic("Update download canceled by user.");
        }
        catch (Exception ex)
        {
            UpdateProgressPanel.Visibility = Visibility.Collapsed;
            UpdateErrorText.Text = $"Update download failed: {ex.Message}";
            UpdateErrorBanner.Visibility = Visibility.Visible;
            AppendDiagnostic($"Update failed: {ex.Message}");
        }
        finally
        {
            CancelDownloadButton.Visibility = Visibility.Collapsed;
            UpdateButton.IsEnabled = true;
            TopUpdateButton.IsEnabled = true;
        }
    }

    private void CancelDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        _updateDownloadCts?.Cancel();
    }

    private async void InstallRestartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_verifiedDownload is not { } result || !File.Exists(result.FilePath))
            return;

        if (result.HashMatched == false)
        {
            UpdateErrorText.Text = "Cannot install an unverified or corrupted installer.";
            UpdateErrorBanner.Visibility = Visibility.Visible;
            return;
        }

        InstallRestartButton.IsEnabled = false;
        try
        {
            SaveScenes();
            _sceneStore.SaveSettings(_settings);

            AutoUpdaterService.LaunchMsiUpgradeAndRelaunch(result.FilePath);

            _closePending = true;
            _lifetime.Cancel();
            await StopOutputAsync(userInitiated: true);
            await _captureManager.DisposeAsync();
            _browserBridge.Dispose();
            _frameWriter.Dispose();
            StopAndClearVideoElements();
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            InstallRestartButton.IsEnabled = true;
            UpdateErrorText.Text = $"Could not launch installer: {ex.Message}";
            UpdateErrorBanner.Visibility = Visibility.Visible;
            AppendDiagnostic($"Installer launch error: {ex.Message}");
        }
    }

    #endregion

    #region Status, Diagnostics, Settings & Fullscreen Helpers

    private void SetState(NexusConnectionState state, string message)
    {
        _state = state;
        StatusText.Text = message;
        StatusDot.Fill = state switch
        {
            NexusConnectionState.Running => (Brush)FindResource("SuccessBrush"),
            NexusConnectionState.Faulted => (Brush)FindResource("DangerBrush"),
            NexusConnectionState.ReconnectPending or NexusConnectionState.Starting or NexusConnectionState.Stopping => (Brush)FindResource("WarningBrush"),
            _ => (Brush)FindResource("TextSecondary")
        };
        UpdateStateIndicators(state, message);
        AppendDiagnostic(message);
    }

    private void UpdateStateIndicators(NexusConnectionState state, string message)
    {
        var live = _nativeCamera is not null;
        var (pillText, pillBrush) = state switch
        {
            NexusConnectionState.Starting => ("STARTING", "WarningBrush"),
            NexusConnectionState.ReconnectPending when _outputRequested => ("RECONNECTING", "WarningBrush"),
            _ when live => ("VIRTUAL CAM LIVE", "DangerBrush"),
            _ => ("VIRTUAL CAM OFF", "TextMuted")
        };
        OutputPillText.Text = pillText;
        OutputPillText.Foreground = (Brush)FindResource(live ? "TextPrimary" : "TextSecondary");
        OutputPillDot.Fill = (Brush)FindResource(pillBrush);
        PreviewLiveText.Text = live ? "LIVE" : "PREVIEW";
        PreviewLiveText.Foreground = (Brush)FindResource(live ? "TextPrimary" : "TextSecondary");
        PreviewLiveDot.Fill = (Brush)FindResource(live ? "DangerBrush" : "TextMuted");

        var faulted = state == NexusConnectionState.Faulted;
        PreviewErrorText.Text = faulted ? message : string.Empty;
        PreviewErrorText.Visibility = faulted ? Visibility.Visible : Visibility.Collapsed;
        PreviewIcon.Foreground = (Brush)FindResource(faulted ? "DangerBrush" : "TextSecondary");
        PreviewSpinner.Visibility = state is NexusConnectionState.Discovering or NexusConnectionState.Starting
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdatePreviewPlaceholder()
    {
        var hasVisibleSources = ActiveScene?.Sources.Any(s => s.Visible) == true;
        PreviewPlaceholder.Visibility = hasVisibleSources ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AppendDiagnostic(string message)
    {
        DiagnosticsText.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        DiagnosticsText.ScrollToEnd();
    }

    private void DiagnosticsToggle_Click(object sender, RoutedEventArgs e)
    {
        DiagnosticsPanel.Visibility = DiagnosticsToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (DiagnosticsPanel.Visibility == Visibility.Visible)
            DiagnosticsText.ScrollToEnd();
    }

    private void CloseDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        DiagnosticsToggle.IsChecked = false;
        DiagnosticsPanel.Visibility = Visibility.Collapsed;
    }

    private void CopyDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(DiagnosticsText.Text); }
        catch (Exception ex) { AppendDiagnostic($"Could not copy diagnostics: {ex.Message}"); }
    }

    private void ClearDiagnostics_Click(object sender, RoutedEventArgs e) => DiagnosticsText.Clear();

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettings(0);

    private void OpenUpdatesTab_Click(object sender, RoutedEventArgs e)
    {
        OpenSettings(2);
        if (_latestRelease is null)
            _ = CheckUpdatesAsync(silentOnUpToDate: false);
    }

    private void OpenSettings(int tabIndex = 0)
    {
        _focusBeforeSettings = Keyboard.FocusedElement as IInputElement;
        SettingsTabs.SelectedIndex = tabIndex;
        SettingsOverlay.Visibility = Visibility.Visible;
        if (SettingsTabs.SelectedItem is TabItem tab)
            tab.Focus();
    }

    private void CloseSettings()
    {
        SettingsOverlay.Visibility = Visibility.Collapsed;
        _focusBeforeSettings?.Focus();
        _focusBeforeSettings = null;
    }

    private void CloseSettings_Click(object sender, RoutedEventArgs e) => CloseSettings();

    private void SettingsOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, SettingsOverlay))
            CloseSettings();
    }

    private void FullscreenButton_Click(object sender, RoutedEventArgs e) => SetPreviewFullscreen(!_isPreviewFullscreen);

    private void PreviewHost_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            SetPreviewFullscreen(!_isPreviewFullscreen);
            e.Handled = true;
            return;
        }

        if (ReferenceEquals(e.OriginalSource, PreviewHost) && SelectedSource is not null)
        {
            _selectedSourceId = null;
            _suppressLayerSelection = true;
            try { SourceLayerList.SelectedItem = null; }
            finally { _suppressLayerSelection = false; }
            UpdateSelectionOverlay();
            UpdateLayerActionButtons();
        }
    }

    private void SetPreviewFullscreen(bool fullscreen)
    {
        if (fullscreen == _isPreviewFullscreen)
            return;

        _isPreviewFullscreen = fullscreen;
        var chrome = fullscreen ? Visibility.Collapsed : Visibility.Visible;
        TopBar.Visibility = chrome;
        StatusBar.Visibility = chrome;
        DockSplitter.Visibility = chrome;
        DockGrid.Visibility = chrome;
        DiagnosticsPanel.Visibility = !fullscreen && DiagnosticsToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        StudioGrid.Margin = fullscreen ? new Thickness(0) : new Thickness(8, 8, 8, 0);
        PreviewHost.CornerRadius = new CornerRadius(fullscreen ? 0 : 8);
        PreviewHost.BorderThickness = new Thickness(fullscreen ? 0 : 1);

        var dockRow = StudioGrid.RowDefinitions[2];
        var splitterRow = StudioGrid.RowDefinitions[1];
        if (fullscreen)
        {
            _restoreDockRowHeight = dockRow.Height;
            _restoreDockRowMinHeight = dockRow.MinHeight;
            dockRow.MinHeight = 0;
            dockRow.Height = new GridLength(0);
            splitterRow.Height = new GridLength(0);

            _restoreWindowState = WindowState;
            _restoreWindowStyle = WindowStyle;
            _restoreResizeMode = ResizeMode;
            if (WindowState == WindowState.Maximized)
                WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }
        else
        {
            dockRow.Height = _restoreDockRowHeight;
            dockRow.MinHeight = _restoreDockRowMinHeight;
            splitterRow.Height = new GridLength(8);

            WindowStyle = _restoreWindowStyle;
            ResizeMode = _restoreResizeMode;
            WindowState = _restoreWindowState;
        }

        FullscreenButton.Content = fullscreen ? "\uE73F" : "\uE740";
        FullscreenButton.ToolTip = fullscreen ? "Exit fullscreen (Esc)" : "Fullscreen preview (F11)";
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            SetPreviewFullscreen(!_isPreviewFullscreen);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && SettingsOverlay.Visibility == Visibility.Visible)
        {
            CloseSettings();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _isPreviewFullscreen)
        {
            SetPreviewFullscreen(false);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OpenSettings(0);
            e.Handled = true;
            return;
        }

        if (Keyboard.FocusedElement is TextBox || SettingsOverlay.Visibility == Visibility.Visible || SceneEditor.Visibility == Visibility.Visible)
            return;

        if (SelectedSource is not null && !ReferenceEquals(Keyboard.FocusedElement, SceneList))
        {
            var step = Keyboard.Modifiers == ModifierKeys.Shift ? 10 : 2;
            switch (e.Key)
            {
                case Key.Left:
                    NudgeSelected(-step, 0);
                    e.Handled = true;
                    break;
                case Key.Right:
                    NudgeSelected(step, 0);
                    e.Handled = true;
                    break;
                case Key.Up:
                    NudgeSelected(0, -step);
                    e.Handled = true;
                    break;
                case Key.Down:
                    NudgeSelected(0, step);
                    e.Handled = true;
                    break;
                case Key.Delete:
                    DeleteSelectedLayer_Click(sender, e);
                    e.Handled = true;
                    break;
            }
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        const int DwmUseImmersiveDarkMode = 20;
        var enabled = 1;
        _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, DwmUseImmersiveDarkMode, ref enabled, sizeof(int));
    }

    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closePending)
            return;

        e.Cancel = true;
        _closePending = true;
        SaveScenes();
        _sceneStore.SaveSettings(_settings);
        _updateDownloadCts?.Cancel();
        _lifetime.Cancel();
        await StopOutputAsync(userInitiated: true);
        await _captureManager.DisposeAsync();
        _browserBridge.Dispose();
        _frameWriter.Dispose();
        StopAndClearVideoElements();
        _reconnectTimer.Stop();
        Close();
    }

    #endregion
}
