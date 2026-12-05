using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using GarticClone.Server.Protocol;
using GarticClone.Server.Protocol.Opcodes;

namespace GarticClone.Server.Tests.Helpers;

/// <summary>
/// A test player: a real WebSocket client that collects every server message in the
/// background, so tests can wait for a given opcode or check that one never arrived.
/// </summary>
public sealed class GameClient : IAsyncDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly List<AppMessage> _inbox = [];
    private readonly SemaphoreSlim _arrived = new(0);
    private uint _seq;

    public string Name { get; }
    public string? RoomId { get; private set; }
    public byte DrawingChainId { get; set; }

    private GameClient(string name) => Name = name;

    public static async Task<GameClient> ConnectAsync(int port, string name)
    {
        var c = new GameClient(name);
        c._ws.Options.KeepAliveInterval = TimeSpan.Zero;
        await c._ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), CancellationToken.None);
        _ = Task.Run(c.ReceiveLoopAsync);
        return c;
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (_ws.State == WebSocketState.Open)
            {
                var bytes = await LoopbackConnection.ReceiveMessageAsync(_ws);
                lock (_inbox) _inbox.Add(MessageCodec.Decode(bytes));
                _arrived.Release();
            }
        }
        catch { /* closed */ }
    }

    public Task SendAsync(byte opcode, ReadOnlySpan<byte> payload = default, MessageFlags flags = MessageFlags.None)
    {
        var bytes = MessageCodec.Encode(opcode, payload, flags, seq: _seq++);
        return _ws.SendAsync(bytes, WebSocketMessageType.Binary, true, CancellationToken.None);
    }

    public Task SendJsonAsync<T>(byte opcode, T body) => SendAsync(opcode, JsonPayload.Encode(body));

    /// <summary>Wait for (and remove) the first message with this opcode that matches the predicate.</summary>
    public async Task<AppMessage> WaitForAsync(byte opcode, Func<AppMessage, bool>? match = null, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            lock (_inbox)
            {
                int i = _inbox.FindIndex(m => m.Opcode == opcode && (match is null || match(m)));
                if (i >= 0)
                {
                    var m = _inbox[i];
                    _inbox.RemoveAt(i);
                    return m;
                }
            }
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero || !await _arrived.WaitAsync(left))
                throw new TimeoutException($"{Name}: no message 0x{opcode:x2} within {timeoutMs} ms");
        }
    }

    public bool HasReceived(byte opcode)
    {
        lock (_inbox) return _inbox.Any(m => m.Opcode == opcode);
    }

    /// <summary>Wait for an ERROR reply and return its code.</summary>
    public async Task<string> WaitForErrorAsync()
    {
        var m = await WaitForAsync(SystemOp.Error);
        return JsonDocument.Parse(m.Payload.ToArray()).RootElement.GetProperty("code").GetString()!;
    }

    public static JsonElement Json(AppMessage m) => JsonDocument.Parse(m.Payload.ToArray()).RootElement;

    // ------------------------------------------------------------- game setup

    /// <summary>
    /// Connects n players, creates and joins a room, starts the game and submits every prompt,
    /// so the game is in step 1 (Drawing). Each client's DrawingChainId comes from its RoundAssignment.
    /// </summary>
    public static async Task<List<GameClient>> SetUpDrawingStepAsync(int port, int n)
    {
        var players = new List<GameClient>();
        for (int i = 0; i < n; i++) players.Add(await ConnectAsync(port, $"P{i}"));

        await players[0].SendJsonAsync(SessionOp.RoomCreate, new { playerName = "P0", roundDurationSec = 60, textDurationSec = 30 });
        string roomId = Json(await players[0].WaitForAsync(SessionOp.RoomState)).GetProperty("roomId").GetString()!;
        foreach (var p in players) p.RoomId = roomId;

        for (int i = 1; i < n; i++)
        {
            await players[i].SendJsonAsync(SessionOp.RoomJoin, new { roomId, playerName = $"P{i}" });
            await players[i].WaitForAsync(SessionOp.RoomState);
        }

        await players[0].SendAsync(SessionOp.GameStart);
        foreach (var p in players)
            await p.WaitForAsync(SessionOp.RoundAssignment, m => Json(m).GetProperty("step").GetInt32() == 0);

        foreach (var p in players)
            await p.SendJsonAsync(SessionOp.PhaseSubmit, new { content = $"prompt from {p.Name}" });

        foreach (var p in players)
        {
            var a = Json(await p.WaitForAsync(SessionOp.RoundAssignment, m => Json(m).GetProperty("step").GetInt32() == 1));
            p.DrawingChainId = a.GetProperty("chainId").GetByte();
        }
        return players;
    }

    public async ValueTask DisposeAsync()
    {
        _ws.Abort();
        _ws.Dispose();
        await Task.CompletedTask;
    }
}
