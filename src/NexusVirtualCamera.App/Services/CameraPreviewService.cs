using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.Core;
using Windows.Media.MediaProperties;

namespace NexusVirtualCamera.App.Services;

public sealed class CameraPreviewService : IAsyncDisposable
{
    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private MediaFrameSource? _source;
    private int _frameBusy;

    public event Action<BitmapSource>? FrameReady;
    public event Action<Exception>? PreviewFailed;

    public async Task<IReadOnlyList<Models.CameraFormatModel>> GetFormatsAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        using var capture = new MediaCapture();
        await capture.InitializeAsync(new MediaCaptureInitializationSettings
        {
            VideoDeviceId = deviceId,
            StreamingCaptureMode = StreamingCaptureMode.Video,
            SharingMode = MediaCaptureSharingMode.SharedReadOnly
        });

        return capture.VideoDeviceController
            .GetAvailableMediaStreamProperties(MediaStreamType.VideoRecord)
            .OfType<VideoEncodingProperties>()
            .Where(properties => properties.Width > 0 && properties.Height > 0 && properties.FrameRate.Numerator > 0)
            .Select(properties => new Models.CameraFormatModel(
                properties.Width,
                properties.Height,
                properties.FrameRate.Denominator == 0 ? properties.FrameRate.Numerator : (double)properties.FrameRate.Numerator / properties.FrameRate.Denominator))
            .GroupBy(format => (format.Width, format.Height, Math.Round(format.FramesPerSecond, 2)))
            .Select(group => group.First())
            .OrderBy(format => format.Width)
            .ThenBy(format => format.Height)
            .ThenBy(format => format.FramesPerSecond)
            .ToArray();
    }

    public async Task StartAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        await StopAsync();
        cancellationToken.ThrowIfCancellationRequested();

        _capture = new MediaCapture();
        await _capture.InitializeAsync(new MediaCaptureInitializationSettings
        {
            VideoDeviceId = deviceId,
            StreamingCaptureMode = StreamingCaptureMode.Video,
            SharingMode = MediaCaptureSharingMode.SharedReadOnly
        });

        _source = _capture.FrameSources.Values
            .Where(source => source.Info.SourceKind == MediaFrameSourceKind.Color)
            .OrderByDescending(source => source.Info.MediaStreamType == MediaStreamType.VideoPreview)
            .FirstOrDefault();

        if (_source is null)
            throw new InvalidOperationException("The selected camera exposes no color video source.");

        _reader = await _capture.CreateFrameReaderAsync(_source, MediaEncodingSubtypes.Bgra8);
        _reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
        _reader.FrameArrived += Reader_FrameArrived;

        var result = await _reader.StartAsync();
        if (result != MediaFrameReaderStartStatus.Success)
            throw new InvalidOperationException($"Media frame reader could not start: {result}.");
    }

    private async void Reader_FrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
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
            if (softwareBitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || softwareBitmap.BitmapAlphaMode != BitmapAlphaMode.Premultiplied)
            {
                converted = SoftwareBitmap.Convert(softwareBitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                bitmapForWpf = converted;
            }

            BitmapSource bitmap;
            try
            {
                bitmap = ToBitmapSource(bitmapForWpf);
            }
            finally
            {
                converted?.Dispose();
            }

            bitmap.Freeze();
            FrameReady?.Invoke(bitmap);
        }
        catch (Exception ex)
        {
            PreviewFailed?.Invoke(ex);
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

    public async Task StopAsync()
    {
        if (_reader is not null)
        {
            _reader.FrameArrived -= Reader_FrameArrived;
            try { await _reader.StopAsync(); } catch { }
            _reader.Dispose();
            _reader = null;
        }

        _source = null;
        _capture?.Dispose();
        _capture = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
