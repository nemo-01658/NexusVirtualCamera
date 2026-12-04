using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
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
    private static readonly HttpClient UpdateClient = new() { Timeout = TimeSpan.FromMinutes(5) };
    private const string LatestInstallerUrl = "https://github.com/nemo-01658/NexusVirtualCamera/releases/latest/download/NexusVirtualCamera-Setup.msi";
    private const string CameraGlyph = "\uE722";
    private const string VideoGlyph = "\uE714";
    private readonly CameraDiscoveryService _discovery = new();
    private readonly CameraPreviewService _preview = new();
    private readonly SceneStore _sceneStore = new();
    private NativeVirtualCameraClient? _nativeCamera;
    private readonly DispatcherTimer _reconnectTimer;
    private CancellationTokenSource _lifetime = new();
    private bool _closePending;
    private bool _outputRequested;
    private bool _reconnectInProgress;
    private bool _suppressSelectionChange;
    private bool _suppressSourceTypeChange;
    private bool _suppressSceneAudioChange;
    private bool _suppressSceneSelection;
    private string? _selectedCameraId;
    private readonly object _previewFrameLock = new();
    private BitmapSource? _latestPreviewFrame;
    private bool _previewUpdateQueued;
    private NexusConnectionState _state = NexusConnectionState.Idle;
    private bool _previewBusy;
    private bool _videoReady;
    private (int Width, int Height) _lastFrameSize;
    private CameraSceneModel? _renamingScene;
    private bool _isPreviewFullscreen;
    private IInputElement? _focusBeforeSettings;
    private WindowState _restoreWindowState;
    private WindowStyle _restoreWindowStyle;
    private ResizeMode _restoreResizeMode;
    private GridLength _restoreDockRowHeight;
    private double _restoreDockRowMinHeight;

    public ObservableCollection<CameraDeviceModel> Cameras { get; } = new();
    public ObservableCollection<CameraFormatModel> Resolutions { get; } = new();
    public ObservableCollection<string> FrameRates { get; } = new();
    public ObservableCollection<CameraSceneModel> Scenes { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        CameraList.ItemsSource = Cameras;
        ResolutionCombo.ItemsSource = Resolutions;
        FpsCombo.ItemsSource = FrameRates;
        SceneList.ItemsSource = Scenes;
        Cameras.CollectionChanged += (_, _) => UpdateCameraEmptyState();
        Scenes.CollectionChanged += (_, _) => SceneCountText.Text = Scenes.Count.ToString();

        var versionText = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        AppVersionText.Text = $"Nexus Virtual Camera {versionText}";
        StatusVersionText.Text = $"v{versionText}";

        foreach (var scene in _sceneStore.Load())
            Scenes.Add(scene);
        if (Scenes.Count == 0)
            Scenes.Add(new CameraSceneModel { Name = "Default scene" });
        SceneCountText.Text = Scenes.Count.ToString();
        SceneList.SelectedIndex = 0;
        UpdateSceneControls();
        UpdateCameraEmptyState();

        _preview.FrameReady += Preview_FrameReady;
        _preview.PreviewFailed += Preview_PreviewFailed;
        _reconnectTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _reconnectTimer.Tick += ReconnectTimer_Tick;
        Loaded += MainWindow_Loaded;
    }

    private bool IsVideoSceneActive => SceneList.SelectedItem is CameraSceneModel { SourceType: "Video" };

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await RefreshCamerasAsync();
    }

    private async Task RefreshCamerasAsync()
    {
        SetState(NexusConnectionState.Discovering, "Discovering camera devices...");
        try
        {
            var previousId = _selectedCameraId ?? (CameraList.SelectedItem as CameraDeviceModel)?.Id;
            if (SceneList.SelectedItem is CameraSceneModel activeScene && activeScene.SourceType == "Camera" && !string.IsNullOrWhiteSpace(activeScene.CameraId))
                previousId = activeScene.CameraId;
            var devices = await _discovery.FindCameraDevicesAsync(_lifetime.Token);
            Cameras.Clear();
            foreach (var device in devices)
                Cameras.Add(device);

            if (Cameras.Count == 0)
            {
                CameraList.SelectedItem = null;
                SetState(
                    _outputRequested ? NexusConnectionState.ReconnectPending : NexusConnectionState.Idle,
                        _outputRequested ? "Waiting for the selected camera to return..." : "No camera devices are available.");
                if (!IsVideoSceneActive)
                {
                    PreviewTitle.Text = "No camera found";
                    PreviewSubtitle.Text = "Connect a camera, then press Refresh in the Sources panel";
                }
                return;
            }

            var restoredCamera = Cameras.FirstOrDefault(camera => camera.Id == previousId);
            if (_outputRequested && restoredCamera is null)
            {
                _suppressSelectionChange = true;
                try { CameraList.SelectedItem = null; }
                finally { _suppressSelectionChange = false; }

                SetState(NexusConnectionState.ReconnectPending, "Waiting for the selected camera to return...");
                return;
            }

            restoredCamera ??= Cameras[0];
            _suppressSelectionChange = true;
            try { CameraList.SelectedItem = restoredCamera; }
            finally { _suppressSelectionChange = false; }
            _selectedCameraId = restoredCamera.Id;
            AssignCameraToActiveScene(restoredCamera, persist: false);
            if (!await InitializeCameraAsync(restoredCamera))
                return;
            SetState(NexusConnectionState.InputReady, $"Found {Cameras.Count} camera device(s).");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SetState(NexusConnectionState.Faulted, ex.Message);
        }
    }

    private async void CameraList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_suppressSelectionChange || CameraList.SelectedItem is not CameraDeviceModel camera)
            return;

        await InitializeCameraAsync(camera);
        UpdateSceneControls();
    }

    private async Task<bool> InitializeCameraAsync(CameraDeviceModel camera)
    {
        SetPreviewBusy(true);
        try
        {
            var previousCameraId = _selectedCameraId;
            _selectedCameraId = camera.Id;
            SettingsCameraText.Text = camera.DisplayName;
            await _preview.StartAsync(camera.Id, _lifetime.Token);
            var formats = await _preview.GetFormatsAsync(camera.Id, _lifetime.Token);
            Resolutions.Clear();
            FrameRates.Clear();
            foreach (var format in formats)
            {
                if (!Resolutions.Any(existing => existing.Width == format.Width && existing.Height == format.Height))
                    Resolutions.Add(format);
                var fps = format.FpsDisplayName;
                if (!FrameRates.Contains(fps))
                    FrameRates.Add(fps);
            }

            ResolutionCombo.SelectedItem = Resolutions.LastOrDefault();
            FpsCombo.SelectedItem = FrameRates.FirstOrDefault(rate => rate.StartsWith("30", StringComparison.Ordinal)) ?? FrameRates.FirstOrDefault();
            if (!IsVideoSceneActive)
            {
                PreviewTitle.Text = camera.DisplayName;
                PreviewSubtitle.Text = "Waiting for camera frames...";
                PreviewSourceText.Text = camera.DisplayName;
            }
            SetState(_nativeCamera is null ? NexusConnectionState.InputReady : NexusConnectionState.Running, "Camera input preview is live.");
            AppendDiagnostic($"Selected {camera.DisplayName} ({camera.Id}). Formats: {formats.Count}.");

            if (_outputRequested && _nativeCamera is not null && !String.Equals(previousCameraId, camera.Id, StringComparison.Ordinal))
            {
                AppendDiagnostic("Input camera changed. Restarting the native CameraWrapper for the new source.");
                await StopOutputAsync(userInitiated: false);
                await StartOutputAsync(camera);
                _reconnectTimer.Start();
            }
            return true;
        }
        catch (Exception ex)
        {
            SetState(NexusConnectionState.Faulted, $"Preview initialization failed: {ex.Message}");
            return false;
        }
        finally
        {
            SetPreviewBusy(false);
        }
    }

    private void Preview_FrameReady(BitmapSource frame)
    {
        lock (_previewFrameLock)
        {
            _latestPreviewFrame = frame;
            if (_previewUpdateQueued)
                return;

            _previewUpdateQueued = true;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            BitmapSource? nextFrame;
            lock (_previewFrameLock)
            {
                nextFrame = _latestPreviewFrame;
                _latestPreviewFrame = null;
                _previewUpdateQueued = false;
            }

            if (nextFrame is null)
                return;

            PreviewImage.Source = nextFrame;
            var size = (nextFrame.PixelWidth, nextFrame.PixelHeight);
            if (size != _lastFrameSize)
            {
                _lastFrameSize = size;
                if (!IsVideoSceneActive)
                    ShowPreviewInfo($"{size.PixelWidth} × {size.PixelHeight}");
            }
            if (PreviewPlaceholder.Visibility == Visibility.Visible)
                UpdatePreviewPlaceholder();
        }));
    }

    private void Preview_PreviewFailed(Exception exception)
    {
        Dispatcher.Invoke(() =>
        {
            AppendDiagnostic($"Preview error: {exception.Message}");
            if (_nativeCamera is not null)
                SetState(NexusConnectionState.ReconnectPending, "Camera preview failed; reconnect pending.");
        });
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshCamerasAsync();
    }

    private async void SceneList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_suppressSceneSelection || SceneList.SelectedItem is not CameraSceneModel scene)
            return;

        HideSceneEditors();
        UpdateSceneControls();
        if (scene.SourceType == "Video")
        {
            ApplyVideoScene(scene);
            AppendDiagnostic($"Switched to video scene '{scene.Name}'.");
            return;
        }

        ShowCameraPreview();
        if (string.IsNullOrWhiteSpace(scene.CameraId))
        {
            SceneSourceText.Text = "No camera source assigned. Select a camera, then choose Save to scene.";
            return;
        }

        var camera = Cameras.FirstOrDefault(item => string.Equals(item.Id, scene.CameraId, StringComparison.Ordinal));
        if (camera is null)
        {
            SceneSourceText.Text = $"Source unavailable: {scene.CameraDisplayName ?? "camera"}";
            AppendDiagnostic($"Scene '{scene.Name}' is waiting for its camera source to return.");
            return;
        }

        _suppressSelectionChange = true;
        try { CameraList.SelectedItem = camera; }
        finally { _suppressSelectionChange = false; }
        await InitializeCameraAsync(camera);
        AppendDiagnostic($"Switched to scene '{scene.Name}' using {camera.DisplayName}.");
    }

    private void SourceTypeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressSourceTypeChange || SceneList?.SelectedItem is not CameraSceneModel scene || sender is not System.Windows.Controls.RadioButton radio)
            return;

        scene.SourceType = radio.Tag?.ToString() == "Video" ? "Video" : "Camera";
        UpdateSceneControls();
        SaveScenes();
        RefreshSceneList();
        if (scene.SourceType == "Video")
            ApplyVideoScene(scene);
        else
            ShowCameraPreview();
    }

    private void BrowseVideoButton_Click(object sender, RoutedEventArgs e)
    {
        if (SceneList.SelectedItem is not CameraSceneModel scene)
            return;

        var dialog = new OpenFileDialog
        {
            Title = "Select a video source",
            Filter = "Video files|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.webm|All files|*.*",
            CheckFileExists = true
        };
        var currentFolder = Path.GetDirectoryName(scene.VideoFilePath);
        dialog.InitialDirectory = !string.IsNullOrWhiteSpace(currentFolder) && Directory.Exists(currentFolder)
            ? currentFolder
            : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (dialog.ShowDialog(this) != true)
            return;

        scene.SourceType = "Video";
        scene.VideoFilePath = dialog.FileName;
        SaveScenes();
        UpdateSceneControls();
        RefreshSceneList();
        ApplyVideoScene(scene);
        AppendDiagnostic($"Added video source '{Path.GetFileName(dialog.FileName)}' to scene '{scene.Name}'.");
    }

    private void RemoveVideoButton_Click(object sender, RoutedEventArgs e)
    {
        if (SceneList.SelectedItem is not CameraSceneModel scene || string.IsNullOrWhiteSpace(scene.VideoFilePath))
            return;

        var removed = Path.GetFileName(scene.VideoFilePath);
        scene.VideoFilePath = null;
        SaveScenes();
        UpdateSceneControls();
        ApplyVideoScene(scene);
        AppendDiagnostic($"Removed video source '{removed}' from scene '{scene.Name}'.");
    }

    private void ApplyVideoScene(CameraSceneModel scene)
    {
        _videoReady = false;
        PreviewImage.Visibility = Visibility.Collapsed;
        VideoPreview.Visibility = Visibility.Visible;
        VideoPreview.Volume = scene.IsMuted ? 0 : scene.AudioVolume;
        PreviewIcon.Text = VideoGlyph;
        PreviewInfoChip.Visibility = Visibility.Collapsed;
        PreviewErrorText.Visibility = Visibility.Collapsed;
        if (File.Exists(scene.VideoFilePath))
        {
            VideoPreview.Source = null;
            VideoPreview.Source = new Uri(scene.VideoFilePath, UriKind.Absolute);
            VideoPreview.Play();
            PreviewTitle.Text = scene.Name;
            PreviewSubtitle.Text = "Loading video source...";
            PreviewSourceText.Text = Path.GetFileName(scene.VideoFilePath);
            SetPreviewBusy(true);
        }
        else
        {
            VideoPreview.Stop();
            VideoPreview.Source = null;
            SetPreviewBusy(false);
            var missing = !string.IsNullOrWhiteSpace(scene.VideoFilePath);
            PreviewTitle.Text = missing ? "Video file not found" : "Add a video source";
            PreviewSubtitle.Text = missing ? "Replace or remove the missing file in the Sources panel" : "Choose Add Video Source in the Sources panel";
            PreviewSourceText.Text = missing ? Path.GetFileName(scene.VideoFilePath)! : "No video selected";
        }
        UpdateVideoCard(scene);
        UpdatePreviewPlaceholder();
    }

    private void ShowCameraPreview()
    {
        _videoReady = false;
        VideoPreview.Stop();
        VideoPreview.Visibility = Visibility.Collapsed;
        PreviewImage.Visibility = Visibility.Visible;
        PreviewIcon.Text = CameraGlyph;
        var camera = CameraList.SelectedItem as CameraDeviceModel;
        PreviewSourceText.Text = camera?.DisplayName ?? "No camera";
        PreviewTitle.Text = camera?.DisplayName ?? "Select a camera";
        PreviewSubtitle.Text = camera is null ? "Select a camera device in the Sources panel" : "Waiting for camera frames...";
        if (_lastFrameSize.Width > 0 && PreviewImage.Source is not null)
            ShowPreviewInfo($"{_lastFrameSize.Width} × {_lastFrameSize.Height}");
        else
            PreviewInfoChip.Visibility = Visibility.Collapsed;
        UpdatePreviewPlaceholder();
    }

    private void VideoPreview_MediaEnded(object sender, RoutedEventArgs e)
    {
        VideoPreview.Position = TimeSpan.Zero;
        VideoPreview.Play();
    }

    private void VideoPreview_MediaOpened(object sender, RoutedEventArgs e)
    {
        _videoReady = true;
        SetPreviewBusy(false);
        if (VideoPreview.NaturalVideoWidth > 0)
            ShowPreviewInfo($"{VideoPreview.NaturalVideoWidth} × {VideoPreview.NaturalVideoHeight}");
        if (SceneList.SelectedItem is CameraSceneModel scene)
            UpdateVideoCard(scene);
        UpdatePreviewPlaceholder();
    }

    private void VideoPreview_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _videoReady = false;
        SetPreviewBusy(false);
        PreviewTitle.Text = "Video could not be played";
        PreviewSubtitle.Text = "Check that Windows has a codec for this file, or choose another video.";
        PreviewErrorText.Text = e.ErrorException?.Message ?? "Unknown media error.";
        PreviewErrorText.Visibility = Visibility.Visible;
        if (SceneList.SelectedItem is CameraSceneModel scene)
            UpdateVideoCard(scene, failed: true);
        AppendDiagnostic($"Video preview failed: {e.ErrorException?.Message}");
        UpdatePreviewPlaceholder();
    }

    private void SceneVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSceneAudioChange || SceneList.SelectedItem is not CameraSceneModel scene)
            return;

        scene.AudioVolume = e.NewValue;
        VideoPreview.Volume = scene.IsMuted ? 0 : scene.AudioVolume;
        UpdateAudioStatus(scene);
        SaveScenes();
    }

    private void SceneMuteToggle_Click(object sender, RoutedEventArgs e)
    {
        if (SceneList.SelectedItem is not CameraSceneModel scene)
            return;

        scene.IsMuted = SceneMuteToggle.IsChecked == true;
        VideoPreview.Volume = scene.IsMuted ? 0 : scene.AudioVolume;
        UpdateAudioStatus(scene);
        SaveScenes();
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
        if (SceneList.SelectedItem is not CameraSceneModel scene)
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
            if (SceneList.SelectedItem is not null && SceneList.ItemContainerGenerator.ContainerFromItem(SceneList.SelectedItem) is UIElement item)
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
            AppendDiagnostic("Enter a name before adding a scene.");
            return;
        }

        if (Scenes.Any(scene => !ReferenceEquals(scene, _renamingScene) && string.Equals(scene.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowSceneEditorError($"A scene named '{name}' already exists.");
            AppendDiagnostic($"A scene named '{name}' already exists.");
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
        if (CameraList.SelectedItem is CameraDeviceModel camera)
        {
            scene.CameraId = camera.Id;
            scene.CameraDisplayName = camera.DisplayName;
        }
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
        if (System.Windows.Controls.ItemsControl.ContainerFromElement(SceneList, e.OriginalSource as DependencyObject) is System.Windows.Controls.ListBoxItem)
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

    private void SaveSceneButton_Click(object sender, RoutedEventArgs e)
    {
        if (SceneList.SelectedItem is not CameraSceneModel scene || CameraList.SelectedItem is not CameraDeviceModel camera)
            return;

        AssignCameraToActiveScene(camera, persist: true);
        AppendDiagnostic($"Saved {camera.DisplayName} as the source for scene '{scene.Name}'.");
    }

    private void DeleteSceneButton_Click(object sender, RoutedEventArgs e)
    {
        if (SceneList.SelectedItem is not CameraSceneModel scene || Scenes.Count <= 1)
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
        if (SceneList.SelectedItem is not CameraSceneModel scene || Scenes.Count <= 1)
            return;

        var index = SceneList.SelectedIndex;
        Scenes.Remove(scene);
        SceneList.SelectedIndex = Math.Clamp(index, 0, Scenes.Count - 1);
        SaveScenes();
        UpdateSceneControls();
        AppendDiagnostic($"Deleted scene '{scene.Name}'.");
    }

    private void AssignCameraToActiveScene(CameraDeviceModel camera, bool persist)
    {
        if (SceneList.SelectedItem is not CameraSceneModel scene)
            return;

        scene.CameraId = camera.Id;
        scene.CameraDisplayName = camera.DisplayName;
        SceneSourceText.Text = $"Source: {camera.DisplayName}";
        if (persist)
            SaveScenes();
        UpdateSceneControls();
    }

    private void UpdateSceneControls()
    {
        var hasScene = SceneList.SelectedItem is CameraSceneModel;
        SaveSceneButton.IsEnabled = hasScene && CameraList.SelectedItem is CameraDeviceModel;
        DeleteSceneButton.IsEnabled = hasScene && Scenes.Count > 1;
        RenameSceneButton.IsEnabled = hasScene;
        if (SceneList.SelectedItem is CameraSceneModel scene)
        {
            var isVideo = scene.SourceType == "Video";
            SceneSourceText.Text = string.IsNullOrWhiteSpace(scene.CameraDisplayName) ? "No camera source assigned" : $"Source: {scene.CameraDisplayName}";
            SourceSceneText.Text = scene.Name;
            _suppressSourceTypeChange = true;
            _suppressSceneAudioChange = true;
            try
            {
                CameraSourceRadio.IsChecked = !isVideo;
                VideoSourceRadio.IsChecked = isVideo;
                VideoSourcePanel.Visibility = isVideo ? Visibility.Visible : Visibility.Collapsed;
                CameraSourcePanel.Visibility = isVideo ? Visibility.Collapsed : Visibility.Visible;
                UpdateVideoCard(scene);
                SceneVolumeSlider.Value = Math.Clamp(scene.AudioVolume, 0, 1);
                SceneMuteToggle.IsChecked = scene.IsMuted;
                UpdateAudioStatus(scene);
            }
            finally
            {
                _suppressSourceTypeChange = false;
                _suppressSceneAudioChange = false;
            }
        }
    }

    private void UpdateVideoCard(CameraSceneModel scene, bool failed = false)
    {
        var hasPath = !string.IsNullOrWhiteSpace(scene.VideoFilePath);
        AddVideoButton.Visibility = hasPath ? Visibility.Collapsed : Visibility.Visible;
        VideoFileCard.Visibility = hasPath ? Visibility.Visible : Visibility.Collapsed;
        VideoFileText.Text = hasPath ? Path.GetFileName(scene.VideoFilePath)! : "No video selected";
        VideoPathText.Text = hasPath ? scene.VideoFilePath! : string.Empty;
        if (!hasPath)
            return;

        var (status, brush) = !File.Exists(scene.VideoFilePath) ? ("File not found", "DangerBrush")
            : failed ? ("Could not be played", "DangerBrush")
            : _videoReady && IsVideoSceneActive ? ("Playing in preview", "SuccessBrush")
            : ("Ready", "TextMuted");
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

    private void UpdateCameraEmptyState()
    {
        CameraEmptyState.Visibility = Cameras.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (SceneList.SelectedItem is CameraSceneModel { SourceType: "Video" })
        {
            SetState(NexusConnectionState.Faulted, "Video-file scenes require the media output pipeline and cannot start the camera bridge yet.");
            return;
        }

        if (CameraList.SelectedItem is not CameraDeviceModel camera)
        {
            SetState(NexusConnectionState.Faulted, "Select a camera first.");
            return;
        }

        try
        {
            _outputRequested = true;
            await StartOutputAsync(camera);
            _reconnectTimer.Start();
        }
        catch (Exception ex)
        {
            AppendDiagnostic($"Start failed: {ex.Message}");
            _nativeCamera?.Dispose();
            _nativeCamera = null;
            _outputRequested = false;
            SetState(NexusConnectionState.Faulted, "Nexus Virtual Camera could not start.");
        }
    }

    private Task StartOutputAsync(CameraDeviceModel camera)
    {
        SetState(NexusConnectionState.Starting, "Registering Nexus Virtual Camera...");
        var candidate = new NativeVirtualCameraClient();
        try
        {
            candidate.Create("Nexus Virtual Camera", camera.Id);
            candidate.Start();
        }
        catch
        {
            try { candidate.Dispose(); } catch (Exception cleanupError) { AppendDiagnostic($"Failed to clean up failed native start: {cleanupError.Message}"); }
            throw;
        }

        var previous = _nativeCamera;
        _nativeCamera = candidate;
        try { previous?.Dispose(); } catch (Exception cleanupError) { AppendDiagnostic($"Previous native camera cleanup failed after replacement: {cleanupError.Message}"); }

        StartButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        OutputDeviceText.Text = $"Running as {_nativeCamera.SymbolicLink ?? "Nexus Virtual Camera"}";
        SetState(NexusConnectionState.Running, "Nexus Virtual Camera is active.");
        AppendDiagnostic($"Started CameraWrapper output for {camera.DisplayName}. No synthetic source is used.");
        AppendDiagnostic("Preview capability selections are informational; native output is negotiated from the selected camera source.");
        return Task.CompletedTask;
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        await StopOutputAsync(userInitiated: true);
    }

    private void SetUpdateEnabled(bool enabled)
    {
        UpdateButton.IsEnabled = enabled;
        TopUpdateButton.IsEnabled = enabled;
    }

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        SetUpdateEnabled(false);
        SetState(NexusConnectionState.Stopping, "Downloading the latest Nexus update...");
        var installerPath = Path.Combine(Path.GetTempPath(), $"NexusVirtualCamera-Setup-{Guid.NewGuid():N}.msi");
        try
        {
            await using (var response = await UpdateClient.GetStreamAsync(LatestInstallerUrl, _lifetime.Token))
            await using (var output = File.Create(installerPath))
            {
                await response.CopyToAsync(output, _lifetime.Token);
            }

            AppendDiagnostic($"Downloaded update installer to {installerPath}.");
            var installedVersion = ReadInstalledMsiVersion();
            var downloadedVersion = ReadMsiProductVersion(installerPath);
            if (installedVersion is not null && downloadedVersion is not null && downloadedVersion <= installedVersion)
            {
                File.Delete(installerPath);
                SetUpdateEnabled(true);
                SetState(NexusConnectionState.Idle, $"Latest version {installedVersion} is already installed.");
                AppendDiagnostic($"Update skipped because downloaded MSI version {downloadedVersion} is not newer than {installedVersion}.");
                return;
            }

            AppendDiagnostic($"Installing MSI version {downloadedVersion?.ToString() ?? "unknown"} over {installedVersion?.ToString() ?? "unknown"}.");
            Process.Start(new ProcessStartInfo
            {
                FileName = "msiexec.exe",
                Arguments = $"/i \"{installerPath}\" /passive /norestart",
                UseShellExecute = true,
                Verb = "runas"
            });
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/C timeout /t 10 /nobreak >nul & del /f /q \"{installerPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            });

            _closePending = true;
            _lifetime.Cancel();
            await StopOutputAsync(userInitiated: true);
            await _preview.DisposeAsync();
            _reconnectTimer.Stop();
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException) when (_closePending)
        {
        }
        catch (Exception ex)
        {
            try { File.Delete(installerPath); } catch { }
            SetUpdateEnabled(true);
            SetState(NexusConnectionState.Faulted, $"Update failed: {ex.Message}");
        }
    }

    private static Version? ReadInstalledMsiVersion()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"Software\Nexus\Nexus Virtual Camera");
            var value = key?.GetValue("InstalledVersion") as string;
            return Version.TryParse(value, out var version) ? version : null;
        }
        catch
        {
            return null;
        }
    }

    private static Version? ReadMsiProductVersion(string path)
    {
        try
        {
            var installerType = Type.GetTypeFromProgID("WindowsInstaller.Installer");
            if (installerType is null)
                return null;

            dynamic installer = Activator.CreateInstance(installerType)!;
            dynamic database = installer.OpenDatabase(path, 0);
            dynamic view = database.OpenView("SELECT `Value` FROM `Property` WHERE `Property`='ProductVersion'");
            view.Execute();
            dynamic record = view.Fetch();
            string value = record.StringData[1];
            return Version.TryParse(value, out var version) ? version : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task StopOutputAsync(bool userInitiated)
    {
        _reconnectTimer.Stop();
        if (userInitiated)
            _outputRequested = false;

        SetState(NexusConnectionState.Stopping, userInitiated ? "Stopping Nexus Virtual Camera..." : "Camera disconnected; stopping output before reconnect.");
        try
        {
            await _preview.StopAsync();
            _nativeCamera?.Dispose();
            _nativeCamera = null;
            OutputDeviceText.Text = "Output device is stopped";
            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            PreviewImage.Source = null;
            _lastFrameSize = default;
            if (!IsVideoSceneActive)
            {
                PreviewInfoChip.Visibility = Visibility.Collapsed;
                PreviewSubtitle.Text = "Camera preview stopped. Select the camera or press Refresh to resume.";
            }
            UpdatePreviewPlaceholder();
            if (userInitiated)
                SetState(NexusConnectionState.Idle, "Nexus Virtual Camera stopped.");
        }
        catch (Exception ex)
        {
            AppendDiagnostic($"Stop failed: {ex.Message}");
            SetState(NexusConnectionState.Faulted, "Cleanup failed; inspect diagnostics.");
        }
    }

    private async void ReconnectTimer_Tick(object? sender, EventArgs e)
    {
        if (!_outputRequested || _reconnectInProgress || _selectedCameraId is null)
            return;

        _reconnectInProgress = true;
        try
        {
            var selectedId = _selectedCameraId;
            var isPresent = await _discovery.IsPresentAsync(selectedId, _lifetime.Token);
            if (isPresent)
            {
                var available = Cameras.FirstOrDefault(camera => camera.Id == selectedId);
                if (available is null)
                {
                    await RefreshCamerasAsync();
                    available = Cameras.FirstOrDefault(camera => camera.Id == selectedId);
                }

                if (_nativeCamera is null && available is not null)
                {
                    AppendDiagnostic("Selected camera returned. Recreating Nexus output.");
                    await StartOutputAsync(available);
                }

                return;
            }

            if (_nativeCamera is not null)
            {
                AppendDiagnostic("Selected camera disappeared. Beginning automatic reconnect.");
                await StopOutputAsync(userInitiated: false);
            }

            SetState(NexusConnectionState.ReconnectPending, "Waiting for the selected camera to return...");
            await RefreshCamerasAsync();
        }
        catch (Exception ex)
        {
            AppendDiagnostic($"Reconnect check failed: {ex.Message}");
            SetState(NexusConnectionState.ReconnectPending, "Reconnect will retry.");
        }
        finally
        {
            _reconnectInProgress = false;
            if (_outputRequested && !_closePending)
                _reconnectTimer.Start();
        }
    }

    private void OutputSetting_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ResolutionCombo.SelectedItem is CameraFormatModel resolution && FpsCombo.SelectedItem is string fps)
        {
            FormatHint.Text = $"Input capability: {resolution.DisplayName} at {fps}. Preview settings are informational; native output is negotiated by the selected camera and the Windows client.";
            StatusFormatText.Text = $"{resolution.DisplayName} · {fps}";
        }
    }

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
        UpdateSpinner();
    }

    private void SetPreviewBusy(bool busy)
    {
        _previewBusy = busy;
        UpdateSpinner();
    }

    private void UpdateSpinner()
    {
        var busy = _previewBusy || _state is NexusConnectionState.Discovering or NexusConnectionState.Starting;
        PreviewSpinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowPreviewInfo(string text)
    {
        PreviewInfoText.Text = text;
        PreviewInfoChip.Visibility = Visibility.Visible;
    }

    private void UpdatePreviewPlaceholder()
    {
        var showingVideo = VideoPreview.Visibility == Visibility.Visible && _videoReady;
        var showingCamera = PreviewImage.Visibility == Visibility.Visible && PreviewImage.Source is not null;
        PreviewPlaceholder.Visibility = showingVideo || showingCamera ? Visibility.Collapsed : Visibility.Visible;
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
        try
        {
            Clipboard.SetText(DiagnosticsText.Text);
        }
        catch (Exception ex)
        {
            AppendDiagnostic($"Could not copy diagnostics: {ex.Message}");
        }
    }

    private void ClearDiagnostics_Click(object sender, RoutedEventArgs e) => DiagnosticsText.Clear();

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private void OpenSettings()
    {
        _focusBeforeSettings = Keyboard.FocusedElement as IInputElement;
        SettingsOverlay.Visibility = Visibility.Visible;
        if (SettingsTabs.SelectedItem is System.Windows.Controls.TabItem tab)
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
        }
        else if (e.Key == Key.Escape && SettingsOverlay.Visibility == Visibility.Visible)
        {
            CloseSettings();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _isPreviewFullscreen)
        {
            SetPreviewFullscreen(false);
            e.Handled = true;
        }
        else if (e.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OpenSettings();
            e.Handled = true;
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
        _lifetime.Cancel();
        await StopOutputAsync(userInitiated: true);
        await _preview.DisposeAsync();
        _reconnectTimer.Stop();
        Close();
    }
}
