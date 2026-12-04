using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Controls;
using NexusVirtualCamera.App.Models;
using NexusVirtualCamera.App.Services;

namespace NexusVirtualCamera.App;

public partial class MainWindow : Window
{
    private static readonly HttpClient UpdateClient = new() { Timeout = TimeSpan.FromMinutes(5) };
    private const string LatestInstallerUrl = "https://github.com/nemo-01658/NexusVirtualCamera/releases/latest/download/NexusVirtualCamera-Setup.msi";
    private readonly CameraDiscoveryService _discovery = new();
    private readonly CameraPreviewService _preview = new();
    private readonly ObsWebSocketService _obs = new();
    private NativeVirtualCameraClient? _nativeCamera;
    private readonly DispatcherTimer _reconnectTimer;
    private CancellationTokenSource _lifetime = new();
    private bool _closePending;
    private bool _outputRequested;
    private bool _reconnectInProgress;
    private bool _suppressSelectionChange;
    private string? _selectedCameraId;
    private readonly object _previewFrameLock = new();
    private BitmapSource? _latestPreviewFrame;
    private bool _previewUpdateQueued;
    private NexusConnectionState _state = NexusConnectionState.Idle;

    public ObservableCollection<CameraDeviceModel> Cameras { get; } = new();
    public ObservableCollection<CameraFormatModel> Resolutions { get; } = new();
    public ObservableCollection<string> FrameRates { get; } = new();
    public ObservableCollection<ObsSceneModel> ObsScenes { get; } = new();
    public ObservableCollection<ObsSceneItemModel> ObsSceneItems { get; } = new();

    private bool _suppressObsSceneChange;
    private bool _suppressObsSourceChange;

    public MainWindow()
    {
        InitializeComponent();
        InputCameraCombo.ItemsSource = Cameras;
        ResolutionCombo.ItemsSource = Resolutions;
        FpsCombo.ItemsSource = FrameRates;
        ObsSceneCombo.ItemsSource = ObsScenes;
        ObsSourceList.ItemsSource = ObsSceneItems;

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

    private async void ObsConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_obs.IsConnected)
        {
            ObsConnectButton.IsEnabled = false;
            try
            {
                await _obs.DisconnectAsync();
                ObsScenes.Clear();
                ObsSceneItems.Clear();
                ObsSceneCombo.IsEnabled = false;
                ObsSourceList.IsEnabled = false;
                ObsRefreshButton.IsEnabled = false;
                ObsStatusText.Text = "Not connected";
                ObsConnectButton.Content = "Connect OBS";
                AppendDiagnostic("Disconnected from OBS WebSocket.");
            }
            finally
            {
                ObsConnectButton.IsEnabled = true;
            }
            return;
        }

        if (!int.TryParse(ObsPortText.Text, out var port) || port is < 1 or > 65535)
        {
            ObsStatusText.Text = "Enter a valid OBS WebSocket port.";
            return;
        }

        ObsConnectButton.IsEnabled = false;
        ObsStatusText.Text = "Connecting...";
        try
        {
            await _obs.ConnectAsync(ObsHostText.Text.Trim(), port, ObsPasswordBox.Password, _lifetime.Token);
            ObsConnectButton.Content = "Disconnect OBS";
            ObsRefreshButton.IsEnabled = true;
            ObsSceneCombo.IsEnabled = true;
            ObsSourceList.IsEnabled = true;
            ObsStatusText.Text = "Connected to OBS.";
            AppendDiagnostic($"Connected to OBS WebSocket at {ObsHostText.Text.Trim()}:{port}.");
            await RefreshObsScenesAsync();
        }
        catch (Exception ex)
        {
            ObsStatusText.Text = $"OBS connection failed: {ex.Message}";
            AppendDiagnostic($"OBS connection failed: {ex.Message}");
            await _obs.DisconnectAsync();
        }
        finally
        {
            ObsConnectButton.IsEnabled = true;
        }
    }

    private async void ObsRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshObsScenesAsync();
    }

    private async Task RefreshObsScenesAsync()
    {
        if (!_obs.IsConnected)
            return;

        try
        {
            var selectedName = (ObsSceneCombo.SelectedItem as ObsSceneModel)?.Name;
            var scenes = await _obs.GetScenesAsync(_lifetime.Token);
            _suppressObsSceneChange = true;
            try
            {
                ObsScenes.Clear();
                foreach (var scene in scenes)
                    ObsScenes.Add(scene);
                ObsSceneCombo.SelectedItem = ObsScenes.FirstOrDefault(scene => scene.Name == selectedName) ?? ObsScenes.FirstOrDefault();
            }
            finally
            {
                _suppressObsSceneChange = false;
            }

            if (ObsSceneCombo.SelectedItem is ObsSceneModel selected)
                await LoadObsSceneItemsAsync(selected.Name);
            ObsStatusText.Text = $"Connected. {ObsScenes.Count} scene(s) available.";
        }
        catch (Exception ex)
        {
            ObsStatusText.Text = $"OBS refresh failed: {ex.Message}";
            AppendDiagnostic($"OBS scene refresh failed: {ex.Message}");
        }
    }

    private async void ObsSceneCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressObsSceneChange || ObsSceneCombo.SelectedItem is not ObsSceneModel scene || !_obs.IsConnected)
            return;

        try
        {
            await _obs.SetCurrentSceneAsync(scene.Name, _lifetime.Token);
            await LoadObsSceneItemsAsync(scene.Name);
            ObsStatusText.Text = $"Active scene: {scene.Name}";
            AppendDiagnostic($"Switched OBS to scene '{scene.Name}'.");
        }
        catch (Exception ex)
        {
            ObsStatusText.Text = $"Scene switch failed: {ex.Message}";
            AppendDiagnostic($"OBS scene switch failed: {ex.Message}");
        }
    }

    private async Task LoadObsSceneItemsAsync(string sceneName)
    {
        var items = await _obs.GetSceneItemsAsync(sceneName, _lifetime.Token);
        _suppressObsSourceChange = true;
        try
        {
            ObsSceneItems.Clear();
            foreach (var item in items)
                ObsSceneItems.Add(item);
        }
        finally
        {
            _suppressObsSourceChange = false;
        }
    }

    private async void ObsSourceCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressObsSourceChange || sender is not CheckBox checkBox || checkBox.DataContext is not ObsSceneItemModel item || ObsSceneCombo.SelectedItem is not ObsSceneModel scene || !_obs.IsConnected)
            return;

        try
        {
            var enabled = checkBox.IsChecked == true;
            await _obs.SetSceneItemEnabledAsync(scene.Name, item.Id, enabled, _lifetime.Token);
            item.IsEnabled = enabled;
            AppendDiagnostic($"OBS source '{item.SourceName}' {(enabled ? "enabled" : "hidden")} in '{scene.Name}'.");
        }
        catch (Exception ex)
        {
            checkBox.IsChecked = item.IsEnabled;
            AppendDiagnostic($"OBS source update failed: {ex.Message}");
        }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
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
        await _obs.DisposeAsync();
        _reconnectTimer.Stop();
        Close();
    }
}
