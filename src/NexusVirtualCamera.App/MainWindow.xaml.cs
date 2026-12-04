using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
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
    private string? _selectedCameraId;
    private readonly object _previewFrameLock = new();
    private BitmapSource? _latestPreviewFrame;
    private bool _previewUpdateQueued;
    private NexusConnectionState _state = NexusConnectionState.Idle;

    public ObservableCollection<CameraDeviceModel> Cameras { get; } = new();
    public ObservableCollection<CameraFormatModel> Resolutions { get; } = new();
    public ObservableCollection<string> FrameRates { get; } = new();
    public ObservableCollection<CameraSceneModel> Scenes { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        InputCameraCombo.ItemsSource = Cameras;
        ResolutionCombo.ItemsSource = Resolutions;
        FpsCombo.ItemsSource = FrameRates;
        SceneCombo.ItemsSource = Scenes;

        foreach (var scene in _sceneStore.Load())
            Scenes.Add(scene);
        if (Scenes.Count == 0)
            Scenes.Add(new CameraSceneModel { Name = "Default scene" });
        SceneCombo.SelectedIndex = 0;
        UpdateSceneControls();

        _preview.FrameReady += Preview_FrameReady;
        _preview.PreviewFailed += Preview_PreviewFailed;
        _reconnectTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _reconnectTimer.Tick += ReconnectTimer_Tick;
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await RefreshCamerasAsync();
    }

    private async Task RefreshCamerasAsync()
    {
        SetState(NexusConnectionState.Discovering, "Discovering camera devices...");
        try
        {
            var previousId = _selectedCameraId ?? (InputCameraCombo.SelectedItem as CameraDeviceModel)?.Id;
            if (SceneCombo.SelectedItem is CameraSceneModel activeScene && activeScene.SourceType == "Camera" && !string.IsNullOrWhiteSpace(activeScene.CameraId))
                previousId = activeScene.CameraId;
            var devices = await _discovery.FindCameraDevicesAsync(_lifetime.Token);
            Cameras.Clear();
            foreach (var device in devices)
                Cameras.Add(device);

            if (Cameras.Count == 0)
            {
                InputCameraCombo.SelectedItem = null;
                SetState(
                    _outputRequested ? NexusConnectionState.ReconnectPending : NexusConnectionState.Idle,
                        _outputRequested ? "Waiting for the selected camera to return..." : "No camera devices are available.");
                PreviewTitle.Text = "Select a camera";
                PreviewSubtitle.Text = "Connect a camera, then refresh devices";
                return;
            }

            var restoredCamera = Cameras.FirstOrDefault(camera => camera.Id == previousId);
            if (_outputRequested && restoredCamera is null)
            {
                _suppressSelectionChange = true;
                try { InputCameraCombo.SelectedItem = null; }
                finally { _suppressSelectionChange = false; }

                SetState(NexusConnectionState.ReconnectPending, "Waiting for the selected camera to return...");
                return;
            }

            restoredCamera ??= Cameras[0];
            _suppressSelectionChange = true;
            try { InputCameraCombo.SelectedItem = restoredCamera; }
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

    private async void InputCameraCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_suppressSelectionChange || InputCameraCombo.SelectedItem is not CameraDeviceModel camera)
            return;

        await InitializeCameraAsync(camera);
        UpdateSceneControls();
    }

    private async Task<bool> InitializeCameraAsync(CameraDeviceModel camera)
    {
        try
        {
            var previousCameraId = _selectedCameraId;
            _selectedCameraId = camera.Id;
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
            PreviewTitle.Text = camera.DisplayName;
            PreviewSubtitle.Text = "Live input preview";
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

            if (nextFrame is not null)
                PreviewImage.Source = nextFrame;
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

    private async void SceneCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (SceneCombo.SelectedItem is not CameraSceneModel scene)
            return;

        UpdateSceneControls();
        if (scene.SourceType == "Video")
        {
            ApplyVideoScene(scene);
            AppendDiagnostic($"Switched to video scene '{scene.Name}'.");
            return;
        }

        if (string.IsNullOrWhiteSpace(scene.CameraId))
        {
            SceneSourceText.Text = "No camera source assigned. Select a camera, then choose Save source.";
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
        try { InputCameraCombo.SelectedItem = camera; }
        finally { _suppressSelectionChange = false; }
        await InitializeCameraAsync(camera);
        AppendDiagnostic($"Switched to scene '{scene.Name}' using {camera.DisplayName}.");
    }

    private void SourceTypeCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_suppressSourceTypeChange || SceneCombo.SelectedItem is not CameraSceneModel scene || SourceTypeCombo.SelectedItem is not System.Windows.Controls.ComboBoxItem item)
            return;

        scene.SourceType = item.Tag?.ToString() == "Video" ? "Video" : "Camera";
        UpdateSceneControls();
        SaveScenes();
        if (scene.SourceType == "Video")
            ApplyVideoScene(scene);
        else
        {
            VideoPreview.Stop();
            VideoPreview.Visibility = Visibility.Collapsed;
            PreviewImage.Visibility = Visibility.Visible;
        }
    }

    private void BrowseVideoButton_Click(object sender, RoutedEventArgs e)
    {
        if (SceneCombo.SelectedItem is not CameraSceneModel scene)
            return;

        var dialog = new OpenFileDialog
        {
            Title = "Select a video source",
            Filter = "Video files|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.webm|All files|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true)
            return;

        scene.SourceType = "Video";
        scene.VideoFilePath = dialog.FileName;
        SaveScenes();
        UpdateSceneControls();
        ApplyVideoScene(scene);
        AppendDiagnostic($"Added video source '{Path.GetFileName(dialog.FileName)}' to scene '{scene.Name}'.");
    }

    private void ApplyVideoScene(CameraSceneModel scene)
    {
        VideoFileText.Text = string.IsNullOrWhiteSpace(scene.VideoFilePath) ? "No video selected" : Path.GetFileName(scene.VideoFilePath);
        PreviewImage.Visibility = Visibility.Collapsed;
        VideoPreview.Visibility = Visibility.Visible;
        VideoPreview.Volume = scene.IsMuted ? 0 : scene.AudioVolume;
        if (File.Exists(scene.VideoFilePath))
        {
            VideoPreview.Source = new Uri(scene.VideoFilePath, UriKind.Absolute);
            VideoPreview.Play();
            PreviewTitle.Text = scene.Name;
            PreviewSubtitle.Text = "Video source preview";
        }
        else
        {
            VideoPreview.Stop();
            PreviewTitle.Text = "Select a video";
            PreviewSubtitle.Text = "Choose a video file for this scene";
        }
    }

    private void VideoPreview_MediaEnded(object sender, RoutedEventArgs e)
    {
        VideoPreview.Position = TimeSpan.Zero;
        VideoPreview.Play();
    }

    private void SceneVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSceneAudioChange || SceneCombo.SelectedItem is not CameraSceneModel scene)
            return;

        scene.AudioVolume = e.NewValue;
        VideoPreview.Volume = scene.IsMuted ? 0 : scene.AudioVolume;
        SaveScenes();
    }

    private void SceneMuteCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (SceneCombo.SelectedItem is not CameraSceneModel scene)
            return;

        scene.IsMuted = SceneMuteCheckBox.IsChecked == true;
        VideoPreview.Volume = scene.IsMuted ? 0 : scene.AudioVolume;
        SaveScenes();
    }

    private void AddSceneButton_Click(object sender, RoutedEventArgs e)
    {
        var name = NewSceneNameText.Text.Trim();
        if (string.IsNullOrWhiteSpace(name) || string.Equals(name, "New scene name", StringComparison.OrdinalIgnoreCase))
        {
            AppendDiagnostic("Enter a name before adding a scene.");
            return;
        }

        if (Scenes.Any(scene => string.Equals(scene.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            AppendDiagnostic($"A scene named '{name}' already exists.");
            return;
        }

        var scene = new CameraSceneModel { Name = name };
        if (InputCameraCombo.SelectedItem is CameraDeviceModel camera)
        {
            scene.CameraId = camera.Id;
            scene.CameraDisplayName = camera.DisplayName;
        }
        Scenes.Add(scene);
        SceneCombo.SelectedItem = scene;
        NewSceneNameText.Clear();
        SaveScenes();
        UpdateSceneControls();
        AppendDiagnostic($"Created scene '{scene.Name}'.");
    }

    private void SaveSceneButton_Click(object sender, RoutedEventArgs e)
    {
        if (SceneCombo.SelectedItem is not CameraSceneModel scene || InputCameraCombo.SelectedItem is not CameraDeviceModel camera)
            return;

        AssignCameraToActiveScene(camera, persist: true);
        AppendDiagnostic($"Saved {camera.DisplayName} as the source for scene '{scene.Name}'.");
    }

    private void DeleteSceneButton_Click(object sender, RoutedEventArgs e)
    {
        if (SceneCombo.SelectedItem is not CameraSceneModel scene || Scenes.Count <= 1)
            return;

        var index = SceneCombo.SelectedIndex;
        Scenes.Remove(scene);
        SceneCombo.SelectedIndex = Math.Clamp(index, 0, Scenes.Count - 1);
        SaveScenes();
        UpdateSceneControls();
        AppendDiagnostic($"Deleted scene '{scene.Name}'.");
    }

    private void AssignCameraToActiveScene(CameraDeviceModel camera, bool persist)
    {
        if (SceneCombo.SelectedItem is not CameraSceneModel scene)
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
        var hasScene = SceneCombo.SelectedItem is CameraSceneModel;
        SaveSceneButton.IsEnabled = hasScene && InputCameraCombo.SelectedItem is CameraDeviceModel;
        DeleteSceneButton.IsEnabled = hasScene && Scenes.Count > 1;
        if (SceneCombo.SelectedItem is CameraSceneModel scene)
        {
            SceneSourceText.Text = string.IsNullOrWhiteSpace(scene.CameraDisplayName) ? "No camera source assigned" : $"Source: {scene.CameraDisplayName}";
            _suppressSourceTypeChange = true;
            _suppressSceneAudioChange = true;
            try
            {
                SourceTypeCombo.SelectedValue = scene.SourceType;
                SourceTypeCombo.SelectedIndex = scene.SourceType == "Video" ? 1 : 0;
                VideoSourcePanel.Visibility = scene.SourceType == "Video" ? Visibility.Visible : Visibility.Collapsed;
                VideoFileText.Text = string.IsNullOrWhiteSpace(scene.VideoFilePath) ? "No video selected" : Path.GetFileName(scene.VideoFilePath);
                SceneVolumeSlider.Value = Math.Clamp(scene.AudioVolume, 0, 1);
                SceneMuteCheckBox.IsChecked = scene.IsMuted;
            }
            finally
            {
                _suppressSourceTypeChange = false;
                _suppressSceneAudioChange = false;
            }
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

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (SceneCombo.SelectedItem is CameraSceneModel { SourceType: "Video" })
        {
            SetState(NexusConnectionState.Faulted, "Video-file scenes require the media output pipeline and cannot start the camera bridge yet.");
            return;
        }

        if (InputCameraCombo.SelectedItem is not CameraDeviceModel camera)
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

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateButton.IsEnabled = false;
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
                UpdateButton.IsEnabled = true;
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
            UpdateButton.IsEnabled = true;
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
        AppendDiagnostic(message);
    }

    private void AppendDiagnostic(string message)
    {
        DiagnosticsText.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        DiagnosticsText.ScrollToEnd();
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
