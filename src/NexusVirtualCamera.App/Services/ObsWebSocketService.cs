using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusVirtualCamera.App.Models;

namespace NexusVirtualCamera.App.Services;

public sealed class ObsWebSocketService : IAsyncDisposable
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket? _socket;
    private int _requestId;

    public bool IsConnected => _socket?.State == WebSocketState.Open;

    public async Task ConnectAsync(string host, int port, string password, CancellationToken cancellationToken = default)
    {
        await DisconnectAsync().ConfigureAwait(false);
        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(new Uri($"ws://{host}:{port}"), cancellationToken).ConfigureAwait(false);
            var hello = await ReceiveMessageAsync(socket, cancellationToken).ConfigureAwait(false);
            if (hello["op"]?.GetValue<int>() != 0)
                throw new InvalidOperationException("OBS did not send a WebSocket Hello message.");

            var helloData = hello["d"]?.AsObject() ?? throw new InvalidOperationException("OBS Hello message was invalid.");
            var identifyData = new JsonObject { ["rpcVersion"] = 1 };
            var authentication = helloData["authentication"]?.AsObject();
            if (authentication is not null)
            {
                if (string.IsNullOrEmpty(password))
                    throw new InvalidOperationException("OBS WebSocket authentication is enabled. Enter the OBS password.");

                var salt = authentication["salt"]?.GetValue<string>() ?? string.Empty;
                var challenge = authentication["challenge"]?.GetValue<string>() ?? string.Empty;
                var secret = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(password + salt)));
                identifyData["authentication"] = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(secret + challenge)));
            }

            await SendMessageAsync(socket, new JsonObject { ["op"] = 1, ["d"] = identifyData }, cancellationToken).ConfigureAwait(false);
            var identified = await ReceiveMessageAsync(socket, cancellationToken).ConfigureAwait(false);
            if (identified["op"]?.GetValue<int>() != 2)
            {
                var reason = identified["d"]?["message"]?.GetValue<string>() ?? "OBS rejected the connection.";
                throw new InvalidOperationException(reason);
            }

            _socket = socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task<IReadOnlyList<ObsSceneModel>> GetScenesAsync(CancellationToken cancellationToken = default)
    {
        var response = await RequestAsync("GetSceneList", null, cancellationToken).ConfigureAwait(false);
        return response["scenes"]?.AsArray()
            .Select(scene => new ObsSceneModel(scene?["sceneName"]?.GetValue<string>() ?? string.Empty))
            .Where(scene => !string.IsNullOrWhiteSpace(scene.Name))
            .ToArray() ?? [];
    }

    public async Task SetCurrentSceneAsync(string sceneName, CancellationToken cancellationToken = default)
    {
        await RequestAsync("SetCurrentProgramScene", new JsonObject { ["sceneName"] = sceneName }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ObsSceneItemModel>> GetSceneItemsAsync(string sceneName, CancellationToken cancellationToken = default)
    {
        var response = await RequestAsync("GetSceneItemList", new JsonObject { ["sceneName"] = sceneName }, cancellationToken).ConfigureAwait(false);
        return response["sceneItems"]?.AsArray()
            .Select(item => new ObsSceneItemModel(
                item?["sceneItemId"]?.GetValue<long>() ?? 0,
                item?["sourceName"]?.GetValue<string>() ?? "Unnamed source",
                item?["sceneItemEnabled"]?.GetValue<bool>() ?? false))
            .Where(item => item.Id != 0)
            .ToArray() ?? [];
    }

    public async Task SetSceneItemEnabledAsync(string sceneName, long sceneItemId, bool enabled, CancellationToken cancellationToken = default)
    {
        await RequestAsync("SetSceneItemEnabled", new JsonObject
        {
            ["sceneName"] = sceneName,
            ["sceneItemId"] = sceneItemId,
            ["sceneItemEnabled"] = enabled
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonObject> RequestAsync(string requestType, JsonObject? requestData, CancellationToken cancellationToken)
    {
        var socket = _socket;
        if (socket?.State != WebSocketState.Open)
            throw new InvalidOperationException("OBS is not connected.");

        var requestId = Interlocked.Increment(ref _requestId).ToString();
        var message = new JsonObject
        {
            ["op"] = 6,
            ["d"] = new JsonObject
            {
                ["requestType"] = requestType,
                ["requestId"] = requestId,
                ["requestData"] = requestData
            }
        };

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SendMessageAsync(socket, message, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                var response = await ReceiveMessageAsync(socket, cancellationToken).ConfigureAwait(false);
                if (response["op"]?.GetValue<int>() != 7)
                    continue;

                var data = response["d"]?.AsObject() ?? throw new InvalidOperationException("OBS returned an invalid response.");
                if (!string.Equals(data["requestId"]?.GetValue<string>(), requestId, StringComparison.Ordinal))
                    continue;
                if (data["requestStatus"]?["result"]?.GetValue<bool>() != true)
                    throw new InvalidOperationException(data["requestStatus"]?["comment"]?.GetValue<string>() ?? $"OBS rejected {requestType}.");
                return data["responseData"]?.AsObject() ?? new JsonObject();
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static async Task SendMessageAsync(ClientWebSocket socket, JsonObject message, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonObject> ReceiveMessageAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException("OBS closed the WebSocket connection.");
            await buffer.WriteAsync(chunk.AsMemory(0, result.Count), cancellationToken).ConfigureAwait(false);
        }
        while (!result.EndOfMessage);

        return JsonNode.Parse(buffer.ToArray())?.AsObject() ?? throw new InvalidOperationException("OBS returned invalid JSON.");
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _sendLock.Dispose();
    }

    public Task DisconnectAsync() => DisconnectSocketAsync();

    private async Task DisconnectSocketAsync()
    {
        var socket = Interlocked.Exchange(ref _socket, null);
        if (socket is null)
            return;
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
        }
        finally
        {
            socket.Dispose();
        }
    }
}
