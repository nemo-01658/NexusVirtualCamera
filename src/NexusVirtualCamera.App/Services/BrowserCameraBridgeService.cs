using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using NexusVirtualCamera.App.Models;

namespace NexusVirtualCamera.App.Services;

public sealed class BrowserCameraBridgeService : IDisposable
{
    public const string BrowserIdPrefix = "browser:";
    private const uint PacketMagic = 0x5242584E; // 'NXBR' little-endian
    private const int DefaultBasePort = 47821;
    private const int PortProbeCount = 10;

    private sealed class BrowserCameraEntry
    {
        public string Id { get; init; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string ConnectionId { get; init; } = string.Empty;
        public DateTimeOffset LastSeenUtc { get; set; }
    }

    private readonly ConcurrentDictionary<string, BrowserCameraEntry> _cameras = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BitmapSource> _latestFrames = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, WebSocket> _clients = new(StringComparer.Ordinal);
    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private Task? _acceptTask;
    private bool _disposed;

    public int Port { get; private set; }
    public bool IsRunning => _listener is not null;
    public string BridgePageUrl => Port > 0 ? $"http://127.0.0.1:{Port}/" : $"http://127.0.0.1:{DefaultBasePort}/";

    public event Action<string, BitmapSource>? FrameReady;
    public event Action? CamerasChanged;
    public event Action<string>? DiagnosticMessage;

    public static bool IsBrowserCameraId(string? deviceId) =>
        !string.IsNullOrWhiteSpace(deviceId) &&
        deviceId.StartsWith(BrowserIdPrefix, StringComparison.OrdinalIgnoreCase);

    public void Start()
    {
        if (_disposed || _listener is not null)
            return;

        TcpListener? bound = null;
        var chosenPort = 0;

        for (var offset = 0; offset < PortProbeCount; offset++)
        {
            var candidatePort = DefaultBasePort + offset;
            try
            {
                var l = new TcpListener(IPAddress.Loopback, candidatePort);
                l.Start();
                bound = l;
                chosenPort = candidatePort;
                break;
            }
            catch
            {
                // Port occupied; try next in range
            }
        }

        if (bound is null)
        {
            DiagnosticMessage?.Invoke("Browser camera bridge could not bind any loopback port (47821-47830).");
            return;
        }

        _listener = bound;
        Port = chosenPort;
        _cts = new CancellationTokenSource();
        _acceptTask = Task.Run(() => AcceptLoopAsync(bound, _cts.Token));
        DiagnosticMessage?.Invoke($"Browser Camera Bridge listening at {BridgePageUrl}");
    }

    public IReadOnlyList<CameraDeviceModel> GetActiveDevices()
    {
        return _cameras.Values
            .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(c => new CameraDeviceModel(c.Id, c.DisplayName))
            .ToArray();
    }

    public BitmapSource? GetLatestFrame(string deviceId) =>
        _latestFrames.TryGetValue(deviceId, out var frame) ? frame : null;

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                continue;
            }

            _ = Task.Run(() => HandleTcpClientAsync(client, cancellationToken), cancellationToken);
        }
    }

    private async Task HandleTcpClientAsync(TcpClient tcpClient, CancellationToken cancellationToken)
    {
        var connectionId = Guid.NewGuid().ToString("N");
        try
        {
            tcpClient.NoDelay = true;
            using var stream = tcpClient.GetStream();

            var headerText = await ReadHttpHeaderAsync(stream, cancellationToken);
            if (string.IsNullOrWhiteSpace(headerText))
                return;

            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
                return;

            var requestParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var method = requestParts.Length > 0 ? requestParts[0].ToUpperInvariant() : "GET";
            var rawPath = requestParts.Length > 1 ? requestParts[1] : "/";
            var path = rawPath.Split('?')[0];

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i < lines.Length; i++)
            {
                var colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    var key = lines[i][..colon].Trim();
                    var val = lines[i][(colon + 1)..].Trim();
                    headers[key] = val;
                }
            }

            if (method == "OPTIONS")
            {
                await WriteHttpResponseAsync(stream, "204 No Content", "text/plain", Array.Empty<byte>(), cancellationToken);
                return;
            }

            if (headers.TryGetValue("Upgrade", out var upgrade) &&
                string.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase) &&
                headers.TryGetValue("Sec-WebSocket-Key", out var wsKey))
            {
                await HandleWebSocketConnectionAsync(stream, wsKey, connectionId, cancellationToken);
                return;
            }

            if (string.Equals(path, "/status", StringComparison.OrdinalIgnoreCase))
            {
                var payloadObj = new
                {
                    ok = true,
                    port = Port,
                    bridgeUrl = BridgePageUrl,
                    connectedSources = _cameras.Values.Select(c => new { id = c.Id, name = c.DisplayName }).ToArray()
                };
                var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payloadObj));
                await WriteHttpResponseAsync(stream, "200 OK", "application/json; charset=utf-8", jsonBytes, cancellationToken);
                return;
            }

            var htmlBytes = Encoding.UTF8.GetBytes(BuildBridgeHtml(Port));
            await WriteHttpResponseAsync(stream, "200 OK", "text/html; charset=utf-8", htmlBytes, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            CleanupConnectionSources(connectionId);
            try { tcpClient.Dispose(); } catch { }
        }
    }

    private static async Task<string> ReadHttpHeaderAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        var totalRead = 0;

        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken);
            if (read == 0)
                break;

            totalRead += read;
            var text = Encoding.ASCII.GetString(buffer, 0, totalRead);
            var endIdx = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (endIdx >= 0)
                return text[..endIdx];
        }

        return string.Empty;
    }

    private static async Task WriteHttpResponseAsync(
        NetworkStream stream,
        string status,
        string contentType,
        byte[] body,
        CancellationToken cancellationToken)
    {
        var headers = new StringBuilder()
            .Append($"HTTP/1.1 {status}\r\n")
            .Append($"Content-Type: {contentType}\r\n")
            .Append($"Content-Length: {body.Length}\r\n")
            .Append("Access-Control-Allow-Origin: *\r\n")
            .Append("Access-Control-Allow-Private-Network: true\r\n")
            .Append("Access-Control-Allow-Methods: GET, OPTIONS\r\n")
            .Append("Access-Control-Allow-Headers: *\r\n")
            .Append("Cache-Control: no-store\r\n")
            .Append("Connection: close\r\n\r\n")
            .ToString();

        var headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes, cancellationToken);
        if (body.Length > 0)
            await stream.WriteAsync(body, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private async Task HandleWebSocketConnectionAsync(
        NetworkStream stream,
        string secWebSocketKey,
        string connectionId,
        CancellationToken cancellationToken)
    {
        var acceptRaw = SHA1.HashData(Encoding.ASCII.GetBytes(secWebSocketKey.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
        var acceptKey = Convert.ToBase64String(acceptRaw);

        var handshake =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), cancellationToken);
        await stream.FlushAsync(cancellationToken);

        using var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(15));
        _clients[connectionId] = ws;
        DiagnosticMessage?.Invoke("Browser camera bridge client connected.");

        var recvBuffer = new byte[128 * 1024];
        using var messageStream = new MemoryStream(256 * 1024);

        try
        {
            while (ws.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                messageStream.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(recvBuffer, cancellationToken);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        try
                        {
                            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
                        }
                        catch
                        {
                        }
                        return;
                    }

                    if (result.Count > 0)
                        messageStream.Write(recvBuffer, 0, result.Count);

                    if (messageStream.Length > 16 * 1024 * 1024)
                        return; // Safety cap
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    var text = Encoding.UTF8.GetString(messageStream.GetBuffer(), 0, (int)messageStream.Length);
                    HandleControlMessage(text, connectionId);
                }
                else if (result.MessageType == WebSocketMessageType.Binary)
                {
                    HandleBinaryFrame(messageStream.GetBuffer(), (int)messageStream.Length, connectionId);
                }
            }
        }
        finally
        {
            _clients.TryRemove(connectionId, out _);
            DiagnosticMessage?.Invoke("Browser camera bridge client disconnected.");
        }
    }

    private void HandleControlMessage(string json, string connectionId)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;
            var rawSourceId = root.TryGetProperty("sourceId", out var idProp) ? idProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(rawSourceId))
                return;

            var deviceId = EnsurePrefixedId(rawSourceId);
            if (string.Equals(type, "hello", StringComparison.OrdinalIgnoreCase))
            {
                var rawName = root.TryGetProperty("displayName", out var nProp) ? nProp.GetString() : null;
                var displayName = FormatDisplayName(rawName);
                RegisterOrUpdateSource(deviceId, displayName, connectionId);
            }
            else if (string.Equals(type, "bye", StringComparison.OrdinalIgnoreCase))
            {
                if (_cameras.TryRemove(deviceId, out _))
                {
                    _latestFrames.TryRemove(deviceId, out _);
                    CamerasChanged?.Invoke();
                }
            }
        }
        catch
        {
        }
    }

    private void HandleBinaryFrame(byte[] buffer, int length, string connectionId)
    {
        if (length <= 16)
            return;

        var span = buffer.AsSpan(0, length);
        if (BinaryPrimitives.ReadUInt32LittleEndian(span[..4]) != PacketMagic)
            return;

        var idLen = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(4, 2));
        var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(6, 2));
        var headerEnd = 16 + idLen + nameLen;
        if (headerEnd >= length)
            return;

        var rawSourceId = Encoding.UTF8.GetString(span.Slice(16, idLen));
        if (string.IsNullOrWhiteSpace(rawSourceId))
            return;

        var rawName = nameLen > 0 ? Encoding.UTF8.GetString(span.Slice(16 + idLen, nameLen)) : "Browser Camera";
        var deviceId = EnsurePrefixedId(rawSourceId);
        var displayName = FormatDisplayName(rawName);

        RegisterOrUpdateSource(deviceId, displayName, connectionId);

        try
        {
            using var imgStream = new MemoryStream(buffer, headerEnd, length - headerEnd, writable: false);
            var frame = BitmapFrame.Create(imgStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (frame.CanFreeze)
                frame.Freeze();

            _latestFrames[deviceId] = frame;
            FrameReady?.Invoke(deviceId, frame);
        }
        catch
        {
            // Ignore malformed single frame
        }
    }

    private void RegisterOrUpdateSource(string deviceId, string displayName, string connectionId)
    {
        var addedOrRenamed = false;
        _cameras.AddOrUpdate(
            deviceId,
            _ =>
            {
                addedOrRenamed = true;
                return new BrowserCameraEntry
                {
                    Id = deviceId,
                    DisplayName = displayName,
                    ConnectionId = connectionId,
                    LastSeenUtc = DateTimeOffset.UtcNow
                };
            },
            (_, existing) =>
            {
                if (!string.Equals(existing.DisplayName, displayName, StringComparison.Ordinal))
                    addedOrRenamed = true;
                existing.DisplayName = displayName;
                existing.LastSeenUtc = DateTimeOffset.UtcNow;
                return existing;
            });

        if (addedOrRenamed)
        {
            DiagnosticMessage?.Invoke($"Browser camera ready: {displayName}");
            CamerasChanged?.Invoke();
        }
    }

    private void CleanupConnectionSources(string connectionId)
    {
        var removedAny = false;
        foreach (var kv in _cameras.ToArray())
        {
            if (string.Equals(kv.Value.ConnectionId, connectionId, StringComparison.Ordinal) &&
                _cameras.TryRemove(kv.Key, out _))
            {
                _latestFrames.TryRemove(kv.Key, out _);
                removedAny = true;
            }
        }

        if (removedAny)
            CamerasChanged?.Invoke();
    }

    private static string EnsurePrefixedId(string rawId) =>
        rawId.StartsWith(BrowserIdPrefix, StringComparison.OrdinalIgnoreCase)
            ? rawId
            : BrowserIdPrefix + rawId;

    private static string FormatDisplayName(string? rawName)
    {
        var clean = string.IsNullOrWhiteSpace(rawName) ? "Browser Camera" : rawName.Trim();
        return clean.StartsWith("[Browser]", StringComparison.OrdinalIgnoreCase)
            ? clean
            : $"[Browser] {clean}";
    }

    private static string BuildBridgeHtml(int port) => $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8" />
<meta name="viewport" content="width=device-width, initial-scale=1.0" />
<title>Nexus Browser Camera Bridge</title>
<style>
  :root {
    --bg: #0e1014; --panel: #15181e; --raised: #1e222a; --border: #2a2f39;
    --text: #e9ecf2; --muted: #9aa2b3; --accent: #3d7bfd; --green: #34c77b; --red: #f04b5c;
  }
  * { box-sizing: border-box; }
  body {
    margin: 0; font-family: "Segoe UI", system-ui, sans-serif;
    background: var(--bg); color: var(--text); padding: 24px;
  }
  .wrap { max-width: 920px; margin: 0 auto; }
  .card {
    background: var(--panel); border: 1px solid var(--border); border-radius: 10px;
    padding: 18px; margin-bottom: 16px;
  }
  .row { display: flex; flex-wrap: wrap; gap: 12px; align-items: center; justify-content: space-between; }
  h1 { margin: 0 0 6px; font-size: 19px; }
  p { margin: 0; color: var(--muted); font-size: 13px; }
  .pill {
    display: inline-flex; align-items: center; gap: 8px; padding: 6px 12px;
    border-radius: 999px; font-size: 12px; font-weight: 700;
    background: var(--raised); border: 1px solid var(--border);
  }
  .dot { width: 8px; height: 8px; border-radius: 50%; background: var(--muted); }
  .dot.ok { background: var(--green); }
  .dot.live { background: var(--red); }
  select, button {
    height: 36px; border-radius: 6px; border: 1px solid var(--border);
    background: var(--raised); color: var(--text); font-size: 13px; padding: 0 12px;
  }
  button { cursor: pointer; font-weight: 600; }
  button.primary { background: var(--accent); border-color: var(--accent); color: #fff; }
  button.danger { background: rgba(240,75,92,.18); border-color: var(--red); color: #ffd0d5; }
  button:disabled { opacity: .45; cursor: not-allowed; }
  .preview {
    background: #050608; border: 1px solid var(--border); border-radius: 8px;
    aspect-ratio: 16 / 9; width: 100%; overflow: hidden; display: flex; align-items: center; justify-content: center;
  }
  video { width: 100%; height: 100%; object-fit: contain; background: #000; }
  .controls { display: flex; flex-wrap: wrap; gap: 10px; margin-top: 14px; }
  .stats { font-family: Consolas, monospace; font-size: 12px; color: var(--muted); margin-top: 10px; }
</style>
</head>
<body>
<div class="wrap">
  <div class="card">
    <div class="row">
      <div>
        <h1>Nexus Browser Camera Bridge</h1>
        <p>Select OBS Virtual Camera or any browser-visible camera below to stream it directly into the Nexus Desktop App.</p>
      </div>
      <div class="pill">
        <span id="wsDot" class="dot"></span>
        <span id="wsStatus">Connecting to Desktop App (:{{port}})...</span>
      </div>
    </div>

    <div class="controls">
      <select id="camSelect" style="flex:1; min-width:240px;"></select>
      <select id="resSelect">
        <option value="1280x720" selected>1280 × 720 (HD)</option>
        <option value="1920x1080">1920 × 1080 (Full HD)</option>
        <option value="640x480">640 × 480 (SD)</option>
      </select>
      <select id="fpsSelect">
        <option value="30" selected>30 FPS</option>
        <option value="24">24 FPS</option>
        <option value="60">60 FPS</option>
      </select>
      <button id="refreshBtn">Refresh Cameras</button>
      <button id="startBtn" class="primary">Start Streaming to App</button>
      <button id="stopBtn" class="danger" disabled>Stop</button>
    </div>
    <div id="stats" class="stats">Idle · Allow camera permission if OBS Virtual Camera is not named yet.</div>
  </div>

  <div class="preview">
    <video id="video" autoplay playsinline muted></video>
  </div>
</div>

<script>
const WS_URL = "ws://127.0.0.1:{{port}}/ws";
const camSelect = document.getElementById("camSelect");
const resSelect = document.getElementById("resSelect");
const fpsSelect = document.getElementById("fpsSelect");
const refreshBtn = document.getElementById("refreshBtn");
const startBtn = document.getElementById("startBtn");
const stopBtn = document.getElementById("stopBtn");
const wsDot = document.getElementById("wsDot");
const wsStatus = document.getElementById("wsStatus");
const stats = document.getElementById("stats");
const video = document.getElementById("video");

let ws = null;
let stream = null;
let worker = null;
let currentSourceId = null;
let currentLabel = "";
let encodingBusy = false;
let framesSent = 0;

const canvas = document.createElement("canvas");
const ctx = canvas.getContext("2d", { alpha: false });
const enc = new TextEncoder();

function connectWs() {
  if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) return;
  ws = new WebSocket(WS_URL);
  ws.binaryType = "arraybuffer";
  ws.onopen = () => {
    wsDot.className = stream ? "dot live" : "dot ok";
    wsStatus.textContent = stream ? "Streaming to Desktop App" : "Desktop App Connected";
    if (stream && currentSourceId) {
      ws.send(JSON.stringify({ type: "hello", sourceId: currentSourceId, displayName: currentLabel }));
    }
  };
  ws.onclose = () => {
    wsDot.className = "dot";
    wsStatus.textContent = "Reconnecting to Desktop App...";
    setTimeout(connectWs, 1500);
  };
  ws.onerror = () => {};
}

async function loadCameras(requestPerm) {
  try {
    if (requestPerm && navigator.mediaDevices?.getUserMedia) {
      const tmp = await navigator.mediaDevices.getUserMedia({ video: true, audio: false });
      tmp.getTracks().forEach(t => t.stop());
    }
    const all = await navigator.mediaDevices.enumerateDevices();
    const cams = all.filter(d => d.kind === "videoinput" && !d.label.toLowerCase().includes("nexus virtual camera"));
    const prev = camSelect.value;
    camSelect.innerHTML = "";
    if (cams.length === 0) {
      const opt = document.createElement("option");
      opt.value = "";
      opt.textContent = "No cameras found (start OBS Virtual Cam & Refresh)";
      camSelect.appendChild(opt);
      return;
    }
    cams.forEach((c, idx) => {
      const opt = document.createElement("option");
      opt.value = c.deviceId || `cam-${idx}`;
      opt.textContent = c.label || `Camera ${idx + 1} (click Refresh to unlock name)`;
      camSelect.appendChild(opt);
    });
    if (prev && [...camSelect.options].some(o => o.value === prev)) {
      camSelect.value = prev;
    } else {
      const obsOpt = [...camSelect.options].find(o => o.textContent.toLowerCase().includes("obs"));
      if (obsOpt) camSelect.value = obsOpt.value;
    }
  } catch (err) {
    stats.textContent = "Camera access error: " + err.message;
  }
}

function startWorkerTimer(fps) {
  stopWorkerTimer();
  const ms = Math.max(15, Math.round(1000 / fps));
  const blob = new Blob([`setInterval(() => postMessage(1), ${ms});`], { type: "application/javascript" });
  worker = new Worker(URL.createObjectURL(blob));
  worker.onmessage = () => captureAndSend();
}

function stopWorkerTimer() {
  if (worker) {
    worker.terminate();
    worker = null;
  }
}

async function captureAndSend() {
  if (!stream || !ws || ws.readyState !== WebSocket.OPEN || encodingBusy) return;
  if (ws.bufferedAmount > 1024 * 1024) return;
  const vw = video.videoWidth;
  const vh = video.videoHeight;
  if (!vw || !vh) return;

  encodingBusy = true;
  try {
    const [rw, rh] = resSelect.value.split("x").map(Number);
    const outW = rw || vw;
    const outH = rh || vh;
    if (canvas.width !== outW || canvas.height !== outH) {
      canvas.width = outW;
      canvas.height = outH;
    }
    ctx.fillStyle = "#000";
    ctx.fillRect(0, 0, outW, outH);
    const scale = Math.min(outW / vw, outH / vh);
    const dw = Math.round(vw * scale);
    const dh = Math.round(vh * scale);
    ctx.drawImage(video, Math.round((outW - dw) / 2), Math.round((outH - dh) / 2), dw, dh);

    const blob = await new Promise(resolve => canvas.toBlob(resolve, "image/jpeg", 0.85));
    if (!blob || !ws || ws.readyState !== WebSocket.OPEN) return;
    const jpegBytes = new Uint8Array(await blob.arrayBuffer());
    const idBytes = enc.encode(currentSourceId);
    const nameBytes = enc.encode(currentLabel);
    const packet = new Uint8Array(16 + idBytes.length + nameBytes.length + jpegBytes.length);
    const view = new DataView(packet.buffer);
    view.setUint32(0, 0x5242584E, true);
    view.setUint16(4, idBytes.length, true);
    view.setUint16(6, nameBytes.length, true);
    view.setUint32(8, outW, true);
    view.setUint32(12, outH, true);
    packet.set(idBytes, 16);
    packet.set(nameBytes, 16 + idBytes.length);
    packet.set(jpegBytes, 16 + idBytes.length + nameBytes.length);
    ws.send(packet);
    framesSent++;
    if (framesSent % 15 === 0) {
      stats.textContent = `Streaming '${currentLabel}' · ${outW}×${outH} · ${framesSent} frames sent`;
    }
  } finally {
    encodingBusy = false;
  }
}

async function startStreaming() {
  stopStreaming();
  const deviceId = camSelect.value;
  if (!deviceId) {
    await loadCameras(true);
    return;
  }
  const [w, h] = resSelect.value.split("x").map(Number);
  const fps = Number(fpsSelect.value) || 30;
  try {
    try {
      stream = await navigator.mediaDevices.getUserMedia({
        audio: false,
        video: { deviceId: { exact: deviceId }, width: { ideal: w }, height: { ideal: h }, frameRate: { ideal: fps } }
      });
    } catch {
      stream = await navigator.mediaDevices.getUserMedia({
        audio: false,
        video: { deviceId: { exact: deviceId } }
      });
    }
    video.srcObject = stream;
    await video.play();
    const track = stream.getVideoTracks()[0];
    currentLabel = track?.label || camSelect.options[camSelect.selectedIndex]?.textContent || "Browser Camera";
    currentSourceId = deviceId.slice(0, 40);
    framesSent = 0;

    connectWs();
    if (ws && ws.readyState === WebSocket.OPEN) {
      ws.send(JSON.stringify({ type: "hello", sourceId: currentSourceId, displayName: currentLabel }));
    }
    startWorkerTimer(fps);
    startBtn.disabled = true;
    stopBtn.disabled = false;
    wsDot.className = "dot live";
    wsStatus.textContent = "Streaming to Desktop App";
    stats.textContent = `Streaming '${currentLabel}' to Nexus Virtual Camera Desktop App...`;
  } catch (err) {
    stats.textContent = "Could not open camera: " + err.message;
  }
}

function stopStreaming() {
  stopWorkerTimer();
  if (ws && ws.readyState === WebSocket.OPEN && currentSourceId) {
    ws.send(JSON.stringify({ type: "bye", sourceId: currentSourceId }));
  }
  if (stream) {
    stream.getTracks().forEach(t => t.stop());
    stream = null;
  }
  video.srcObject = null;
  startBtn.disabled = false;
  stopBtn.disabled = true;
  wsDot.className = ws && ws.readyState === WebSocket.OPEN ? "dot ok" : "dot";
  wsStatus.textContent = ws && ws.readyState === WebSocket.OPEN ? "Desktop App Connected" : "Connecting...";
  stats.textContent = "Stopped";
}

refreshBtn.onclick = () => loadCameras(true);
startBtn.onclick = startStreaming;
stopBtn.onclick = stopStreaming;
navigator.mediaDevices?.addEventListener?.("devicechange", () => loadCameras(false));

connectWs();
loadCameras(true);
</script>
</body>
</html>
""";

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        foreach (var ws in _clients.Values)
        {
            try { ws.Abort(); ws.Dispose(); } catch { }
        }
        _clients.Clear();
        _cameras.Clear();
        _latestFrames.Clear();
        _listener = null;
    }
}
