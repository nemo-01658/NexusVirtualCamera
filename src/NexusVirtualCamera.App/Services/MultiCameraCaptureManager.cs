using System.Collections.Concurrent;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace NexusVirtualCamera.App.Services;

public sealed class MultiCameraCaptureManager : IAsyncDisposable
{
    private sealed class CameraSession : IAsyncDisposable
    {
        private readonly string _deviceId;
        private readonly Action<string, BitmapSource> _onFrame;
        private readonly Action<string, Exception> _onFailed;
        private MediaCapture? _capture;
        private MediaFrameReader? _reader;
        private int _frameBusy;

        public CameraSession(
            string deviceId,
            Action<string, BitmapSource> onFrame,
            Action<string, Exception> onFailed)
        {
            _deviceId = deviceId;
            _onFrame = onFrame;
            _onFailed = onFailed;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            _capture = new MediaCapture();
            await _capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                VideoDeviceId = _deviceId,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly
            });

            var source = _capture.FrameSources.Values
                .Where(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
                .OrderByDescending(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview)
                .FirstOrDefault();

            if (source is null)
                throw new InvalidOperationException("Selected camera exposes no color video source.");

            _reader = await _capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
            _reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            _reader.FrameArrived += Reader_FrameArrived;

            var status = await _reader.StartAsync();
            if (status != MediaFrameReaderStartStatus.Success)
                throw new InvalidOperationException($"Camera reader could not start: {status}.");
        }

        private void Reader_FrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
        {
            if (Interlocked.Exchange(ref _frameBusy, 1) != 0)
                return;

            try
            {
                using var frame = sender.TryAcquireLatestFrame();
                var softwareBitmap = frame?.VideoMediaFrame?.SoftwareBitmap;
                if (softwareBitmap is null)
                    return;

                SoftwareBitmap? converted = null;
                var bitmapForWpf = softwareBitmap;
                if (softwareBitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8 ||
                    softwareBitmap.BitmapAlphaMode != BitmapAlphaMode.Premultiplied)
                {
                    converted = SoftwareBitmap.Convert(
                        softwareBitmap,
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Premultiplied);
                    bitmapForWpf = converted;
                }

                BitmapSource wpfBitmap;
                try
                {
                    wpfBitmap = ToBitmapSource(bitmapForWpf);
                }
                finally
                {
                    converted?.Dispose();
                }

                wpfBitmap.Freeze();
                _onFrame(_deviceId, wpfBitmap);
            }
            catch (Exception ex)
            {
                _onFailed(_deviceId, ex);
            }
            finally
            {
                Volatile.Write(ref _frameBusy, 0);
            }
        }

        private static BitmapSource ToBitmapSource(SoftwareBitmap bitmap)
        {
            var width = checked((int)bitmap.PixelWidth);
            var height = checked((int)bitmap.PixelHeight);
            var stride = checked(width * 4);
            var bytes = new byte[checked(stride * height)];
            var buffer = new Windows.Storage.Streams.Buffer(checked((uint)bytes.Length));
            bitmap.CopyToBuffer(buffer);
            using var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer);
            reader.ReadBytes(bytes);

            return BitmapSource.Create(
                width,
                height,
                96,
                96,
                PixelFormats.Pbgra32,
                null,
                bytes,
                stride);
        }

        public async ValueTask DisposeAsync()
        {
            if (_reader is not null)
            {
                _reader.FrameArrived -= Reader_FrameArrived;
                try { await _reader.StopAsync(); } catch { }
                _reader.Dispose();
                _reader = null;
            }

            _capture?.Dispose();
            _capture = null;
        }
    }

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CameraSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BitmapSource> _latestFrames = new(StringComparer.OrdinalIgnoreCase);

    public event Action<string, BitmapSource>? FrameReady;
    public event Action<string, Exception>? CameraFailed;

    public BitmapSource? GetLatestFrame(string deviceId)
        => _latestFrames.TryGetValue(deviceId, out var frame) ? frame : null;

    public async Task SyncDevicesAsync(IEnumerable<string> requiredDeviceIds, CancellationToken cancellationToken = default)
    {
        var desired = new HashSet<string>(
            requiredDeviceIds.Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);

        await _syncLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var existingId in _sessions.Keys.ToArray())
            {
                if (!desired.Contains(existingId) && _sessions.TryRemove(existingId, out var session))
                {
                    _latestFrames.TryRemove(existingId, out _);
                    await session.DisposeAsync();
                }
            }

            foreach (var deviceId in desired)
            {
                if (_sessions.ContainsKey(deviceId))
                    continue;

                var session = new CameraSession(
                    deviceId,
                    (id, frame) =>
                    {
                        _latestFrames[id] = frame;
                        FrameReady?.Invoke(id, frame);
                    },
                    (id, ex) => CameraFailed?.Invoke(id, ex));

                try
                {
                    await session.StartAsync(cancellationToken);
                    _sessions[deviceId] = session;
                }
                catch (Exception ex)
                {
                    await session.DisposeAsync();
                    CameraFailed?.Invoke(deviceId, ex);
                }
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task StopAllAsync()
    {
        await _syncLock.WaitAsync();
        try
        {
            foreach (var kv in _sessions.ToArray())
            {
                if (_sessions.TryRemove(kv.Key, out var session))
                    await session.DisposeAsync();
            }
            _latestFrames.Clear();
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAllAsync();
        _syncLock.Dispose();
    }
}
