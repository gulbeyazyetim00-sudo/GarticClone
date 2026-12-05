using System.Buffers.Binary;
using GarticClone.Server.Modules.Session;
using GarticClone.Server.Protocol;
using GarticClone.Server.Protocol.Opcodes;

namespace GarticClone.Server.Modules.Draw;

/// <summary>
/// Journals drawing messages by (chain, step) and relays them with the journal sequence.
/// </summary>
public sealed class DrawModule : IModule
{
    private readonly RoomManager _rooms;

    public string Name => "draw";
    public IReadOnlyDictionary<byte, MessageHandler> Handlers { get; }

    public DrawModule(RoomManager rooms)
    {
        _rooms = rooms;
        Handlers = new Dictionary<byte, MessageHandler>
        {
            [DrawOp.StrokeStart] = OnDraw,
            [DrawOp.StrokeDeltas] = OnDraw,
            [DrawOp.StrokeEnd] = OnDraw,
            [DrawOp.StrokeUndo] = OnDraw,
            [DrawOp.CanvasClear] = OnDraw,
            [DrawOp.DrawFetch] = OnFetch,
        };
    }

    private void OnDraw(HandlerContext ctx)
    {
        var msg = ctx.Message;
        var payload = msg.Payload.Span;

        bool compressed = msg.Flags.HasFlag(MessageFlags.Compressed);
        if (!(compressed ? IsValidCompressed(msg.Opcode, payload) : IsValid(msg.Opcode, payload)))
        {
            SendError(ctx, "INVALID_DRAW", $"Malformed {OpcodeRegistry.NameOf(msg.Opcode)} payload.");
            return;
        }
        var entry = new byte[2 + payload.Length];
        entry[0] = msg.Opcode;
        entry[1] = (byte)msg.Flags;
        payload.CopyTo(entry.AsSpan(2));

        var (room, chain, step, seq, error) = _rooms.RecordStroke(
            ctx.Session.Id,
            entry,
            isStrokeStart: msg.Opcode == DrawOp.StrokeStart,
            isClear: msg.Opcode == DrawOp.CanvasClear);
        if (error is not null || room is null)
        {
            SendError(ctx, "DRAW_REJECTED", error ?? "Unable to record drawing.");
            return;
        }

        var wire = new byte[6 + payload.Length];
        wire[0] = chain;
        wire[1] = step;
        BinaryPrimitives.WriteUInt32BigEndian(wire.AsSpan(2), seq);
        payload.CopyTo(wire.AsSpan(6));
        ctx.Services.Sessions.Broadcast(
            msg.Opcode,
            wire,
            msg.Flags,
            filter: s => room.HasActiveSession(s.Id),
            exceptId: ctx.Session.Id);

        if (msg.Opcode is DrawOp.StrokeEnd or DrawOp.StrokeUndo or DrawOp.CanvasClear)
        {
            var ack = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(ack, seq);
            ctx.Reply(DrawOp.DrawAck, ack);
        }
    }

    private void OnFetch(HandlerContext ctx)
    {
        var payload = ctx.Message.Payload.Span;
        if (payload.Length != 6)
        {
            SendError(ctx, "INVALID_DRAW_FETCH", "DrawFetch payload must be 6 bytes.");
            return;
        }

        byte chain = payload[0];
        byte step = payload[1];
        uint afterSeq = BinaryPrimitives.ReadUInt32BigEndian(payload[2..]);
        if (!_rooms.TryGetJournalForFetch(ctx.Session.Id, chain, step, out var journal, out var error))
        {
            SendError(ctx, "DRAW_FETCH_FAILED", error ?? "Unable to fetch drawing.");
            return;
        }

        var entries = journal?.GetEntriesAfter(afterSeq) ?? [];
        int length = 6 + entries.Sum(e => 6 + e.Payload.Length);
        var dump = new byte[length];
        dump[0] = chain;
        dump[1] = step;
        BinaryPrimitives.WriteUInt32BigEndian(dump.AsSpan(2), (uint)entries.Count);
        int offset = 6;
        foreach (var item in entries)
        {
            if (item.Payload.Length > ushort.MaxValue)
            {
                SendError(ctx, "DRAW_FETCH_FAILED", "Journal entry exceeds the dump format limit.");
                return;
            }
            BinaryPrimitives.WriteUInt32BigEndian(dump.AsSpan(offset), item.Seq);
            BinaryPrimitives.WriteUInt16BigEndian(dump.AsSpan(offset + 4), (ushort)item.Payload.Length);
            item.Payload.CopyTo(dump, offset + 6);
            offset += 6 + item.Payload.Length;
        }
        ctx.Reply(DrawOp.DrawDump, dump);
    }

    private static bool IsValid(byte opcode, ReadOnlySpan<byte> p) => opcode switch
    {
        DrawOp.StrokeStart => p.Length == 8,
        DrawOp.StrokeDeltas => p.Length >= 7 && p.Length == 7 + 2 * p[6],
        DrawOp.StrokeEnd => p.Length == 2,
        DrawOp.StrokeUndo => p.Length == 2,
        DrawOp.CanvasClear => p.Length == 0,
        _ => false,
    };

    // A compressed payload cannot be length-checked without inflating it, so only delta batches (the only
    // large draw messages) may be compressed, and the size is capped. Clients inflate and validate on receipt.
    private const int MaxCompressedBytes = 1024;

    private static bool IsValidCompressed(byte opcode, ReadOnlySpan<byte> p) =>
        opcode == DrawOp.StrokeDeltas && p.Length > 0 && p.Length <= MaxCompressedBytes;

    private static void SendError(HandlerContext ctx, string code, string detail) =>
        ctx.Reply(SystemOp.Error, JsonPayload.Encode(new ErrorPayload(code, detail, ctx.Message.Seq)));
}
