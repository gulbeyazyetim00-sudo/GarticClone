using System.Buffers.Binary;
using System.Net;
using GarticClone.Server.Protocol;
using GarticClone.Server.Protocol.Opcodes;
using GarticClone.Server.Tests.Framework;
using GarticClone.Server.Tests.Helpers;

namespace GarticClone.Server.Tests.Draw;

/// <summary>
/// Draw module (v2) end-to-end: relay prefix, sender exclusion, ack, gating, size caps,
/// per-(chain, step) journals and fetch permissions, with real WebSocket clients playing a game.
/// </summary>
public class DrawModuleLiveTests
{
    private static readonly byte[] Start = [0x00, 0x01, 2, 4, 0x00, 0x64, 0x00, 0xC8]; // id 1, color 2, thick 4, (100,200)
    private static readonly byte[] Deltas = [0x00, 0x01, 0x00, 0x64, 0x00, 0xC8, 2, 3, 4, 0xFF, 0xFE]; // 2 steps
    private static readonly byte[] End = [0x00, 0x01];

    private const int RelayPrefixSize = 6;  // chainId u8 | step u8 | seq u32
    private const int DumpHeaderSize = 6;   // chainId u8 | step u8 | count u32

    private static ServerApp StartServer() => ServerApp.Start(new ServerConfig
    {
        Host = IPAddress.Loopback,
        Port = 0,
        HeartbeatInterval = TimeSpan.FromMinutes(1),
    });

    private static (byte Chain, byte Step, uint Seq, byte[] Payload) ParseRelay(AppMessage m)
    {
        var p = m.Payload.Span;
        return (p[0], p[1], BinaryPrimitives.ReadUInt32BigEndian(p[2..]), p[RelayPrefixSize..].ToArray());
    }

    private static List<(uint Seq, byte[] Entry)> ParseDump(AppMessage m, out byte chain, out byte step)
    {
        var p = m.Payload.Span;
        chain = p[0];
        step = p[1];
        uint count = BinaryPrimitives.ReadUInt32BigEndian(p[2..]);
        var list = new List<(uint, byte[])>();
        int offset = DumpHeaderSize;
        for (int i = 0; i < count; i++)
        {
            uint seq = BinaryPrimitives.ReadUInt32BigEndian(p[offset..]);
            int len = BinaryPrimitives.ReadUInt16BigEndian(p[(offset + 4)..]);
            list.Add((seq, p.Slice(offset + 6, len).ToArray()));
            offset += 6 + len;
        }
        Assert.Equal(p.Length, offset, "dump length matches its entries");
        return list;
    }

    private static byte[] Fetch(byte chain, byte step, uint afterSeq)
    {
        var b = new byte[6];
        b[0] = chain;
        b[1] = step;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(2), afterSeq);
        return b;
    }

    private static async Task DisposeAll(IEnumerable<GameClient> players)
    {
        foreach (var p in players) await p.DisposeAsync();
    }

    // ------------------------------------------------------------------ live game

    [Test("relay carries chainId|step|seq prefix, excludes the sender, drawer gets DrawAck")]
    public async Task RelayAndAck()
    {
        var app = StartServer();
        var players = await GameClient.SetUpDrawingStepAsync(app.Port, 3);
        try
        {
            var drawer = players[0];
            await drawer.SendAsync(DrawOp.StrokeStart, Start);
            await drawer.SendAsync(DrawOp.StrokeDeltas, Deltas);
            await drawer.SendAsync(DrawOp.StrokeEnd, End);

            var ack = await drawer.WaitForAsync(DrawOp.DrawAck);
            Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(ack.Payload.Span), "ack carries the StrokeEnd seq");

            foreach (var other in players.Skip(1))
            {
                var (chain, step, seq, payload) = ParseRelay(await other.WaitForAsync(DrawOp.StrokeStart));
                Assert.Equal(drawer.DrawingChainId, chain);
                Assert.Equal((byte)1, step);
                Assert.Equal(1u, seq);
                Assert.SequenceEqual(Start, payload);

                var d = ParseRelay(await other.WaitForAsync(DrawOp.StrokeDeltas));
                Assert.Equal(2u, d.Seq);
                Assert.SequenceEqual(Deltas, d.Payload);

                var e = ParseRelay(await other.WaitForAsync(DrawOp.StrokeEnd));
                Assert.Equal(3u, e.Seq);
            }

            Assert.False(drawer.HasReceived(DrawOp.StrokeStart), "sender must not get its own stroke back");
        }
        finally
        {
            await DisposeAll(players);
            await app.StopAsync();
        }
    }

    [Test("gating: rejected outside Drawing, after submitting, and on bad sizes")]
    public async Task Gating()
    {
        var app = StartServer();
        await using var loner = await GameClient.ConnectAsync(app.Port, "loner");
        var players = new List<GameClient>();
        try
        {
            // Not in a room at all.
            await loner.SendAsync(DrawOp.StrokeStart, Start);
            Assert.Equal("DRAW_REJECTED", await loner.WaitForErrorAsync());

            players = await GameClient.SetUpDrawingStepAsync(app.Port, 2);
            var p0 = players[0];

            // Wrong size.
            await p0.SendAsync(DrawOp.StrokeStart, new byte[5]);
            Assert.Equal("INVALID_DRAW", await p0.WaitForErrorAsync());
            await p0.SendAsync(DrawOp.DrawFetch, new byte[3]);
            Assert.Equal("INVALID_DRAW_FETCH", await p0.WaitForErrorAsync());

            // After "done", further strokes are rejected.
            await p0.SendJsonAsync(SessionOp.PhaseSubmit, new { content = "" });
            await p0.SendAsync(DrawOp.StrokeStart, Start);
            Assert.Equal("DRAW_REJECTED", await p0.WaitForErrorAsync());
            Assert.False(players[1].HasReceived(DrawOp.StrokeStart), "rejected strokes are not relayed");
        }
        finally
        {
            await DisposeAll(players);
            await app.StopAsync();
        }
    }

    [Test("journals are separate per chain; CanvasClear resets only the sender's journal")]
    public async Task SeparateJournalsAndClear()
    {
        var app = StartServer();
        var players = await GameClient.SetUpDrawingStepAsync(app.Port, 2);
        try
        {
            var (a, b) = (players[0], players[1]);
            Assert.True(a.DrawingChainId != b.DrawingChainId, "players draw on different chains");

            await a.SendAsync(DrawOp.StrokeStart, Start);
            await a.SendAsync(DrawOp.StrokeEnd, End);
            await a.WaitForAsync(DrawOp.DrawAck);

            await b.SendAsync(DrawOp.StrokeStart, Start);
            await b.SendAsync(DrawOp.StrokeEnd, End);
            Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian((await b.WaitForAsync(DrawOp.DrawAck)).Payload.Span),
                "b's seq starts at 1 in its own journal");

            await a.SendAsync(DrawOp.CanvasClear);
            Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian((await a.WaitForAsync(DrawOp.DrawAck)).Payload.Span),
                "seq keeps counting after a clear");

            // a's own journal now holds only the clear; b's journal is untouched.
            await a.SendAsync(DrawOp.DrawFetch, Fetch(a.DrawingChainId, 1, 0));
            var own = ParseDump(await a.WaitForAsync(DrawOp.DrawDump), out byte chain, out byte step);
            Assert.Equal(a.DrawingChainId, chain);
            Assert.Equal((byte)1, step);
            Assert.Equal(1, own.Count);
            Assert.Equal(DrawOp.CanvasClear, own[0].Entry[0]);

            await b.SendAsync(DrawOp.DrawFetch, Fetch(b.DrawingChainId, 1, 0));
            Assert.Equal(2, ParseDump(await b.WaitForAsync(DrawOp.DrawDump), out _, out _).Count);
        }
        finally
        {
            await DisposeAll(players);
            await app.StopAsync();
        }
    }

    [Test("fetch: own current step and completed steps allowed, opponent in-progress denied")]
    public async Task FetchPermissions()
    {
        var app = StartServer();
        var players = await GameClient.SetUpDrawingStepAsync(app.Port, 3);
        try
        {
            var (a, b) = (players[0], players[1]);
            await b.SendAsync(DrawOp.StrokeStart, Start);
            await b.SendAsync(DrawOp.StrokeEnd, End);
            await b.WaitForAsync(DrawOp.DrawAck);

            // Opponent's in-progress drawing: denied.
            await a.SendAsync(DrawOp.DrawFetch, Fetch(b.DrawingChainId, 1, 0));
            Assert.Equal("DRAW_FETCH_FAILED", await a.WaitForErrorAsync());

            // Completed step 0 (prompt, no strokes): allowed, empty dump.
            await a.SendAsync(DrawOp.DrawFetch, Fetch(b.DrawingChainId, 0, 0));
            Assert.Equal(0, ParseDump(await a.WaitForAsync(DrawOp.DrawDump), out _, out _).Count);

            // Own current step with nothing drawn yet: allowed, empty dump.
            await a.SendAsync(DrawOp.DrawFetch, Fetch(a.DrawingChainId, 1, 0));
            Assert.Equal(0, ParseDump(await a.WaitForAsync(DrawOp.DrawDump), out _, out _).Count);

            // Out-of-range chain: denied.
            await a.SendAsync(DrawOp.DrawFetch, Fetch(99, 1, 0));
            Assert.Equal("DRAW_FETCH_FAILED", await a.WaitForErrorAsync());
        }
        finally
        {
            await DisposeAll(players);
            await app.StopAsync();
        }
    }

    [Test("after Reveal any drawing can be fetched, afterSeq skips what the client has")]
    public async Task FetchAfterReveal()
    {
        var app = StartServer();
        var players = await GameClient.SetUpDrawingStepAsync(app.Port, 2);
        try
        {
            var (a, b) = (players[0], players[1]);
            await a.SendAsync(DrawOp.StrokeStart, Start);
            await a.SendAsync(DrawOp.StrokeDeltas, Deltas);
            await a.SendAsync(DrawOp.StrokeEnd, End);
            await a.WaitForAsync(DrawOp.DrawAck);

            // N = 2: step 1 is the last step, so both "done" -> Reveal (GameResult first).
            await a.SendJsonAsync(SessionOp.PhaseSubmit, new { content = "" });
            await b.SendJsonAsync(SessionOp.PhaseSubmit, new { content = "" });
            var result = GameClient.Json(await b.WaitForAsync(SessionOp.GameResult));
            Assert.Equal(2, result.GetProperty("chains").GetArrayLength());

            // isStrokeStart made a's drawing count as input; b never drew, so its step is carried forward.
            bool CarriedForward(byte chainId) => result.GetProperty("chains").EnumerateArray()
                .First(c => c.GetProperty("chainId").GetByte() == chainId)
                .GetProperty("steps").EnumerateArray()
                .First(s => s.GetProperty("step").GetInt32() == 1)
                .GetProperty("carriedForward").GetBoolean();
            Assert.False(CarriedForward(a.DrawingChainId), "a drew, so its drawing step is real input");
            Assert.True(CarriedForward(b.DrawingChainId), "b drew nothing, so its drawing step is carried forward");

            await b.SendAsync(DrawOp.DrawFetch, Fetch(a.DrawingChainId, 1, 0));
            var all = ParseDump(await b.WaitForAsync(DrawOp.DrawDump), out _, out _);
            Assert.SequenceEqual(new uint[] { 1, 2, 3 }, all.Select(e => e.Seq));
            Assert.SequenceEqual(new byte[] { DrawOp.StrokeStart, 0 }.Concat(Start), all[0].Entry, "journal entry = opcode|flags|payload");

            await b.SendAsync(DrawOp.DrawFetch, Fetch(a.DrawingChainId, 1, 1));
            Assert.SequenceEqual(new uint[] { 2, 3 }, ParseDump(await b.WaitForAsync(DrawOp.DrawDump), out _, out _).Select(e => e.Seq));
        }
        finally
        {
            await DisposeAll(players);
            await app.StopAsync();
        }
    }

    [Test("undo is journaled and relayed with its own seq, acked to the drawer, and a bad length is rejected")]
    public async Task Undo()
    {
        var app = StartServer();
        var players = await GameClient.SetUpDrawingStepAsync(app.Port, 2);
        try
        {
            var (a, b) = (players[0], players[1]);
            byte[] undo = [0x00, 0x01]; // stroke id 1, the stroke drawn below

            await a.SendAsync(DrawOp.StrokeStart, Start);
            await a.SendAsync(DrawOp.StrokeEnd, End);
            await a.WaitForAsync(DrawOp.DrawAck); // StrokeEnd -> seq 2

            await a.SendAsync(DrawOp.StrokeUndo, undo);
            var ack = await a.WaitForAsync(DrawOp.DrawAck);
            Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(ack.Payload.Span), "undo takes the next journal seq and is acked");

            var relayed = ParseRelay(await b.WaitForAsync(DrawOp.StrokeUndo));
            Assert.Equal(a.DrawingChainId, relayed.Chain);
            Assert.Equal((byte)1, relayed.Step);
            Assert.Equal(3u, relayed.Seq);
            Assert.SequenceEqual(undo, relayed.Payload);
            Assert.False(a.HasReceived(DrawOp.StrokeUndo), "sender must not get its own undo back");

            // The journal keeps the undo as its own entry (opcode | flags | payload) after the stroke.
            await a.SendAsync(DrawOp.DrawFetch, Fetch(a.DrawingChainId, 1, 0));
            var journal = ParseDump(await a.WaitForAsync(DrawOp.DrawDump), out _, out _);
            Assert.Equal(3, journal.Count);
            Assert.Equal(DrawOp.StrokeUndo, journal[2].Entry[0]);

            // Wrong size.
            await a.SendAsync(DrawOp.StrokeUndo, new byte[1]);
            Assert.Equal("INVALID_DRAW", await a.WaitForErrorAsync());
        }
        finally
        {
            await DisposeAll(players);
            await app.StopAsync();
        }
    }

    [Test("compressed delta batches are accepted and relayed with their flag; the flag is rejected on other messages and when oversized")]
    public async Task CompressedDeltas()
    {
        var app = StartServer();
        var players = await GameClient.SetUpDrawingStepAsync(app.Port, 2);
        try
        {
            var (a, b) = (players[0], players[1]);
            byte[] blob = [0x4B, 0x4C, 0x4A, 0x06, 0x00]; // stands in for Deflate data: the server does not inflate

            await a.SendAsync(DrawOp.StrokeStart, Start);
            await a.SendAsync(DrawOp.StrokeDeltas, blob, MessageFlags.Compressed);

            var relayed = await b.WaitForAsync(DrawOp.StrokeDeltas);
            Assert.True(relayed.Flags.HasFlag(MessageFlags.Compressed), "the compressed flag is relayed");
            var r = ParseRelay(relayed);
            Assert.Equal(2u, r.Seq);
            Assert.SequenceEqual(blob, r.Payload);

            // The journal keeps the flag in the entry (opcode | flags | payload), so replays know to inflate.
            await a.SendAsync(DrawOp.DrawFetch, Fetch(a.DrawingChainId, 1, 0));
            var journal = ParseDump(await a.WaitForAsync(DrawOp.DrawDump), out _, out _);
            Assert.Equal(2, journal.Count);
            Assert.Equal((byte)MessageFlags.Compressed, journal[1].Entry[1]);

            // Only delta batches may be compressed, and only up to the size cap.
            await a.SendAsync(DrawOp.StrokeEnd, End, MessageFlags.Compressed);
            Assert.Equal("INVALID_DRAW", await a.WaitForErrorAsync());
            await a.SendAsync(DrawOp.StrokeDeltas, new byte[2000], MessageFlags.Compressed);
            Assert.Equal("INVALID_DRAW", await a.WaitForErrorAsync());
        }
        finally
        {
            await DisposeAll(players);
            await app.StopAsync();
        }
    }
}
