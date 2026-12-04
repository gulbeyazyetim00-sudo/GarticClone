using System.Collections.Generic;
using System.Linq;
using GarticClone.Server.Protocol;
using GarticClone.Server.Protocol.Opcodes;

namespace GarticClone.Server.Modules.Session;

public sealed class SessionModule : IModule
{
    public RoomManager Rooms { get; }

    public string Name => "session";

    public IReadOnlyDictionary<byte, MessageHandler> Handlers { get; }

    public SessionModule(RoomManager? rooms = null)
    {
        Rooms = rooms ?? new RoomManager();
        Handlers = new Dictionary<byte, MessageHandler>
        {
            [SessionOp.RoomCreate] = OnRoomCreate,
            [SessionOp.RoomJoin] = OnRoomJoin,
            [SessionOp.RoomLeave] = OnRoomLeave,
            [SessionOp.GameStart] = OnGameStart,
            [SessionOp.PhaseSubmit] = OnPhaseSubmit,
            [SessionOp.SyncRequest] = OnSyncRequest,
        };
    }

    private void OnRoomCreate(HandlerContext ctx)
    {
        var req = ctx.Message.Payload.Length > 0
            ? JsonPayload.Decode<RoomCreateRequest>(ctx.Message.Payload.Span)
            : new RoomCreateRequest(null);

        string name = ResolvePlayerName(ctx, req?.PlayerName);
        var (room, player) = Rooms.CreateRoom(
            ctx.Session.Id,
            name,
            req?.MaxPlayers ?? 20,
            req?.RoundDurationSec ?? 60,
            req?.TextDurationSec ?? 30);

        SendRoomState(ctx.Session, room, player.PlayerId);
    }

    private void OnRoomJoin(HandlerContext ctx)
    {
        var req = JsonPayload.Decode<RoomJoinRequest>(ctx.Message.Payload.Span);
        if (req is null || string.IsNullOrWhiteSpace(req.RoomId))
        {
            SendError(ctx, "INVALID_REQUEST", "RoomId is required.");
            return;
        }

        string name = ResolvePlayerName(ctx, req.PlayerName);
        var (room, player, error) = Rooms.JoinRoom(ctx.Session.Id, req.RoomId, name);
        if (error is not null || room is null || player is null)
        {
            SendError(ctx, "JOIN_FAILED", error ?? "Unable to join room.");
            return;
        }

        BroadcastRoomState(ctx.Services.Sessions, room);
        BroadcastPlayerStatus(ctx.Services.Sessions, room, player, "JOINED", exceptSessionId: ctx.Session.Id);
    }

    private void OnRoomLeave(HandlerContext ctx)
    {
        var (room, player, roomClosed) = Rooms.LeaveRoom(ctx.Session.Id, out var transition);
        if (room is null || player is null || roomClosed) return;

        BroadcastPlayerStatus(ctx.Services.Sessions, room, player, "LEFT");
        BroadcastRoomState(ctx.Services.Sessions, room);
        if (transition is not null)
            BroadcastTransition(ctx.Services.Sessions, transition);
    }

    private void OnGameStart(HandlerContext ctx)
    {
        var (room, _, error) = Rooms.StartGame(ctx.Session.Id, out var transition);
        if (error is not null || room is null || transition is null)
        {
            SendError(ctx, "START_FAILED", error ?? "Cannot start game.");
            return;
        }

        BroadcastRoomState(ctx.Services.Sessions, room);
        BroadcastTransition(ctx.Services.Sessions, transition);
    }

    private void OnPhaseSubmit(HandlerContext ctx)
    {
        var req = ctx.Message.Payload.Length > 0
            ? JsonPayload.Decode<PhaseSubmitRequest>(ctx.Message.Payload.Span)
            : new PhaseSubmitRequest(string.Empty);

        var (room, _, _, error) = Rooms.SubmitPhase(ctx.Session.Id, req?.Content ?? string.Empty, out var transition);
        if (error is not null || room is null)
        {
            SendError(ctx, "SUBMIT_FAILED", error ?? "Submission failed.");
            return;
        }

        if (transition is not null)
            BroadcastTransition(ctx.Services.Sessions, transition);
    }

    private void OnSyncRequest(HandlerContext ctx)
    {
        var req = JsonPayload.Decode<SyncRequestPayload>(ctx.Message.Payload.Span);
        if (req is null || string.IsNullOrWhiteSpace(req.RoomId) || string.IsNullOrWhiteSpace(req.PlayerId))
        {
            SendError(ctx, "INVALID_SYNC", "RoomId and PlayerId are required.");
            return;
        }

        var (room, player, catchUp, assignment, gameResult, error) = Rooms.ReconnectAndSync(
            ctx.Session.Id, req.RoomId, req.PlayerId, req.LastAckSeq);

        if (error is not null || room is null || player is null || catchUp is null)
        {
            SendError(ctx, "SYNC_FAILED", error ?? "Reconnection failed.");
            return;
        }

        SyncSnapshotPayload snapshot;
        lock (room.SyncRoot)
        {
            snapshot = new SyncSnapshotPayload(
                RoomId: room.RoomId,
                Phase: room.Phase.ToString(),
                RoundIndex: room.RoundIndex,
                FullSnapshotIncluded: catchUp.FullSnapshotIncluded,
                KeyframeSnapshotBase64: catchUp.KeyframeSnapshotBase64,
                SnapshotSeq: catchUp.SnapshotSeq,
                LatestDeltaSeq: catchUp.LatestSeq,
                MissedDeltas: catchUp.MissedDeltas,
                Players: room.ToPlayerDtosUnsafe());
        }

        ctx.Reply(SessionOp.SyncSnapshot, JsonPayload.Encode(snapshot));

        if (assignment is not null)
            ctx.Reply(SessionOp.RoundAssignment, JsonPayload.Encode(assignment));

        if (gameResult is not null)
            ctx.Reply(SessionOp.GameResult, JsonPayload.Encode(gameResult));

        BroadcastPlayerStatus(ctx.Services.Sessions, room, player, "RECONNECTED", exceptSessionId: ctx.Session.Id);
        BroadcastRoomState(ctx.Services.Sessions, room, exceptSessionId: ctx.Session.Id);
    }

    public void OnClientDisconnected(string sessionId, SessionRegistry sessions)
    {
        var (room, player) = Rooms.HandleDisconnect(sessionId, out var transition);
        if (room is null || player is null) return;

        BroadcastPlayerStatus(sessions, room, player, "DISCONNECTED");
        BroadcastRoomState(sessions, room);
        if (transition is not null)
            BroadcastTransition(sessions, transition);
    }

    public void EvictExpired(SessionRegistry sessions)
    {
        var evicted = Rooms.EvictExpiredPlayers(out var transitions);
        var updatedRooms = new HashSet<Room>();

        foreach (var (room, player) in evicted)
        {
            BroadcastPlayerStatus(sessions, room, player, "EVICTED");
            updatedRooms.Add(room);
        }

        foreach (var room in updatedRooms)
            BroadcastRoomState(sessions, room);

        foreach (var transition in transitions)
            BroadcastTransition(sessions, transition);
    }

    //ServerApp içindeki timer tarafından çağrılır.
    public void TickDeadlines(SessionRegistry sessions)
    {
        var transitions = Rooms.AdvanceExpiredRooms();
        foreach (var transition in transitions)
            BroadcastTransition(sessions, transition);
    }

    private static void BroadcastTransition(SessionRegistry sessions, PhaseTransitionResult transition)
    {
        var room = transition.Room;

        //Kural: Reveal aşamasında GameResult, PhaseChanged'den ÖNCE gönderilir
        if (transition.GameResult is not null)
        {
            sessions.Broadcast(
                SessionOp.GameResult,
                JsonPayload.Encode(transition.GameResult),
                filter: s => room.HasActiveSession(s.Id));
        }

        sessions.Broadcast(
            SessionOp.PhaseChanged,
            JsonPayload.Encode(transition.PhaseChanged),
            filter: s => room.HasActiveSession(s.Id));

        foreach (var item in transition.Assignments)
        {
            sessions.Get(item.SessionId)?.Send(
                SessionOp.RoundAssignment,
                JsonPayload.Encode(item.Payload));
        }
    }

    private static void SendRoomState(ClientSession session, Room room, string playerId)
    {
        RoomStatePayload payload;
        lock (room.SyncRoot)
        {
            payload = new RoomStatePayload(
                room.RoomId,
                playerId,
                room.Phase.ToString(),
                room.RoundIndex,
                room.RoundDurationSec,
                room.DeltaJournal.CurrentSeq,
                room.ToPlayerDtosUnsafe(),
                room.Seats.ToList());
        }
        session.Send(SessionOp.RoomState, JsonPayload.Encode(payload));
    }

    private static void BroadcastRoomState(SessionRegistry sessions, Room room, string? exceptSessionId = null)
    {
        List<(string SessionId, string PlayerId)> recipients;
        lock (room.SyncRoot)
        {
            recipients = room.Players.Values
                .Where(p => p.IsConnected && p.SessionId != exceptSessionId)
                .Select(p => (p.SessionId, p.PlayerId))
                .ToList();
        }

        foreach (var (sessionId, playerId) in recipients)
        {
            var session = sessions.Get(sessionId);
            if (session is not null)
                SendRoomState(session, room, playerId);
        }
    }

    private static void BroadcastPlayerStatus(
        SessionRegistry sessions, Room room, PlayerState player, string status, string? exceptSessionId = null)
    {
        var encoded = JsonPayload.Encode(new PlayerStatusPayload(
            room.RoomId, player.PlayerId, player.Name, status));

        sessions.Broadcast(
            SessionOp.PlayerStatus,
            encoded,
            filter: s => room.HasActiveSession(s.Id),
            exceptId: exceptSessionId);
    }

    private static void SendError(HandlerContext ctx, string code, string detail) =>
        ctx.Reply(SystemOp.Error, JsonPayload.Encode(new ErrorPayload(code, detail, ctx.Message.Seq)));

    private static string ResolvePlayerName(HandlerContext ctx, string? requestedName)
    {
        if (!string.IsNullOrWhiteSpace(requestedName)) return requestedName;
        if (ctx.Session.Data.TryGetValue("system.clientName", out var cached) && cached is string s)
            return s;
        return $"Player-{ctx.Session.Id}";
    }
}