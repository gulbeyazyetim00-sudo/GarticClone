using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace GarticClone.Server.Modules.Session;

public sealed record PlayerAssignment(string SessionId, RoundAssignmentPayload Payload);

public sealed record PhaseTransitionResult(
    Room Room,
    GamePhase NewPhase,
    PhaseChangedPayload PhaseChanged,
    GameResultPayload? GameResult,
    IReadOnlyList<PlayerAssignment> Assignments);

public sealed class RoomManager
{
    private readonly ConcurrentDictionary<string, Room> _rooms = new();
    private readonly ConcurrentDictionary<string, (string RoomId, string PlayerId)> _sessionIndex = new();

    public TimeSpan DisconnectGracePeriod { get; set; } = TimeSpan.FromSeconds(30);

    public (Room Room, PlayerState Player) CreateRoom(
        string sessionId, string playerName, int maxPlayers, int roundDurationSec, int textDurationSec = 30)
    {
        string roomId = GenerateRoomCode();
        string playerId = Guid.NewGuid().ToString("N")[..8];
        string cleanName = SanitizeName(playerName);

        var player = new PlayerState
        {
            PlayerId = playerId,
            SessionId = sessionId,
            Name = cleanName
        };

        var room = new Room(roomId, playerId, maxPlayers, roundDurationSec, textDurationSec);
        lock (room.SyncRoot)
        {
            room.Players[playerId] = player;
            room.KnownPlayerNames[playerId] = cleanName;
        }

        _rooms[roomId] = room;
        _sessionIndex[sessionId] = (roomId, playerId);
        return (room, player);
    }

    public (Room? Room, PlayerState? Player, string? Error) JoinRoom(string sessionId, string roomId, string playerName)
    {
        string normalizedId = roomId.Trim().ToUpperInvariant();
        if (!_rooms.TryGetValue(normalizedId, out var room))
            return (null, null, "Room not found.");

        lock (room.SyncRoot)
        {
            if (room.Phase != GamePhase.Lobby)
                return (null, null, "Game already in progress.");

            if (room.Players.Count >= room.MaxPlayers)
                return (null, null, "Room is full.");

            string playerId = Guid.NewGuid().ToString("N")[..8];
            string cleanName = SanitizeName(playerName);
            var player = new PlayerState
            {
                PlayerId = playerId,
                SessionId = sessionId,
                Name = cleanName
            };

            room.Players[playerId] = player;
            room.KnownPlayerNames[playerId] = cleanName;
            _sessionIndex[sessionId] = (normalizedId, playerId);
            return (room, player, null);
        }
    }

    public (Room? Room, PlayerState? Player, bool RoomClosed) LeaveRoom(string sessionId) =>
        LeaveRoom(sessionId, out _);

    public (Room? Room, PlayerState? Player, bool RoomClosed) LeaveRoom(
        string sessionId, out PhaseTransitionResult? transition, DateTimeOffset? now = null)
    {
        transition = null;
        if (!_sessionIndex.TryRemove(sessionId, out var binding))
            return (null, null, false);

        if (!_rooms.TryGetValue(binding.RoomId, out var room))
            return (null, null, false);

        var ts = now ?? DateTimeOffset.UtcNow;
        lock (room.SyncRoot)
        {
            room.Players.Remove(binding.PlayerId, out var removed);
            if (room.Players.Count == 0)
            {
                _rooms.TryRemove(binding.RoomId, out _);
                return (room, removed, true);
            }

            room.ReassignHostIfNeededUnsafe();
            transition = TryAdvanceIfCompletedUnsafe(room, ts);
            return (room, removed, false);
        }
    }

    public (Room? Room, PlayerState? Player) HandleDisconnect(string sessionId) =>
        HandleDisconnect(sessionId, out _);

    public (Room? Room, PlayerState? Player) HandleDisconnect(
        string sessionId, out PhaseTransitionResult? transition, DateTimeOffset? now = null)
    {
        transition = null;
        if (!_sessionIndex.TryRemove(sessionId, out var binding))
            return (null, null);

        if (!_rooms.TryGetValue(binding.RoomId, out var room))
            return (null, null);

        var ts = now ?? DateTimeOffset.UtcNow;
        lock (room.SyncRoot)
        {
            if (!room.Players.TryGetValue(binding.PlayerId, out var player))
                return (null, null);

            player.IsConnected = false;
            player.DisconnectedAt = ts;
            room.ReassignHostIfNeededUnsafe();
            transition = TryAdvanceIfCompletedUnsafe(room, ts);
            return (room, player);
        }
    }

    public (Room? Room, PlayerState? Player, CatchUpResult? CatchUp, RoundAssignmentPayload? Assignment, GameResultPayload? GameResult, string? Error)
        ReconnectAndSync(string newSessionId, string roomId, string playerId, uint lastAckSeq, DateTimeOffset? now = null)
    {
        string normalizedId = roomId.Trim().ToUpperInvariant();
        if (!_rooms.TryGetValue(normalizedId, out var room))
            return (null, null, null, null, null, "Room not found.");

        var ts = now ?? DateTimeOffset.UtcNow;
        lock (room.SyncRoot)
        {
            if (!room.Players.TryGetValue(playerId, out var player))
                return (null, null, null, null, null, "Player not found in room.");

            _sessionIndex.TryRemove(player.SessionId, out _);
            player.SessionId = newSessionId;
            player.IsConnected = true;
            player.DisconnectedAt = null;
            _sessionIndex[newSessionId] = (normalizedId, playerId);

            //Drawing aşamasındaysa kendi mevcut adım günlüğünden, değilse eski DeltaJournal'dan catch-up ver
            DeltaRingBuffer? activeJournal = GetOwnCurrentStepJournalUnsafe(room, playerId);
            var catchUp = activeJournal is not null
                ? activeJournal.GetCatchUp(lastAckSeq)
                : room.DeltaJournal.GetCatchUp(lastAckSeq);

            RoundAssignmentPayload? assignment = BuildAssignmentForPlayerUnsafe(room, playerId, ts);
            GameResultPayload? gameResult = room.Phase == GamePhase.Reveal ? BuildGameResultUnsafe(room) : null;

            return (room, player, catchUp, assignment, gameResult, null);
        }
    }

    public (Room? Room, GamePhase? NewPhase, string? Error) StartGame(string sessionId) =>
        StartGame(sessionId, out _);

    public (Room? Room, GamePhase? NewPhase, string? Error) StartGame(
        string sessionId, out PhaseTransitionResult? transition, DateTimeOffset? now = null)
    {
        transition = null;
        if (!TryGetSessionRoom(sessionId, out var room, out var playerId))
            return (null, null, "Not in a room.");

        var ts = now ?? DateTimeOffset.UtcNow;
        lock (room.SyncRoot)
        {
            if (room.HostPlayerId != playerId)
                return (null, null, "Only the host can start the game.");

            if (room.Phase != GamePhase.Lobby && room.Phase != GamePhase.Reveal)
                return (null, null, "Game already started.");

            int connectedCount = room.Players.Values.Count(p => p.IsConnected);
            if (connectedCount < 2)
                return (null, null, "At least 2 connected players are required.");

            room.StartNewGameUnsafe(ts);
            transition = BuildTransitionUnsafe(room, ts);
            return (room, room.Phase, null);
        }
    }

    public (Room? Room, bool PhaseAdvanced, GamePhase CurrentPhase, string? Error) SubmitPhase(string sessionId, string content) =>
        SubmitPhase(sessionId, content, out _);

    public (Room? Room, bool PhaseAdvanced, GamePhase CurrentPhase, string? Error) SubmitPhase(
        string sessionId, string content, out PhaseTransitionResult? transition, DateTimeOffset? now = null)
    {
        transition = null;
        if (!TryGetSessionRoom(sessionId, out var room, out var playerId))
            return (null, false, GamePhase.Lobby, "Not in a room.");

        var ts = now ?? DateTimeOffset.UtcNow;
        lock (room.SyncRoot)
        {
            if (room.Phase is not (GamePhase.Prompting or GamePhase.Drawing or GamePhase.Guessing))
                return (null, false, room.Phase, "Submissions are not accepted in this phase.");

            if (room.GetSeatIndexUnsafe(playerId) < 0)
                return (null, false, room.Phase, "Player is not seated in this game.");

            if (!room.Players.TryGetValue(playerId, out var player))
                return (null, false, room.Phase, "Player not found.");

            if (player.HasSubmitted)
                return (null, false, room.Phase, "Already submitted for this step.");

            if (room.Phase is GamePhase.Prompting or GamePhase.Guessing)
            {
                string trimmed = (content ?? string.Empty).Trim();
                if (trimmed.Length > Room.MaxPromptLength)
                    trimmed = trimmed[..Room.MaxPromptLength];
                room.CurrentRoundSubmissions[playerId] = trimmed;
            }

            player.HasSubmitted = true;

            transition = TryAdvanceIfCompletedUnsafe(room, ts);
            return (room, transition is not null, room.Phase, null);
        }
    }

    public (Room? Room, byte ChainId, byte Step, uint Seq, string? Error) RecordStroke(
        string sessionId, byte[] payload, bool isStrokeStart = false, bool isClear = false)
    {
        if (!TryGetSessionRoom(sessionId, out var room, out var playerId))
            return (null, 0, 0, 0, "Not in a room.");

        lock (room.SyncRoot)
        {
            if (room.Phase != GamePhase.Drawing)
                return (null, 0, 0, 0, "Not in Drawing phase.");

            int seat = room.GetSeatIndexUnsafe(playerId);
            if (seat < 0)
                return (null, 0, 0, 0, "Player is not seated.");

            if (!room.Players.TryGetValue(playerId, out var player) || player.HasSubmitted)
                return (null, 0, 0, 0, "Player already finished drawing.");

            int step = room.CurrentStep;
            byte chainId = room.GetChainForSeatUnsafe(seat, step);
            var stepEntry = room.Chains[chainId].Steps[step];
            var journal = stepEntry.GetOrCreateJournal(room.StepJournalCapacity, Room.MaxStepJournalBytes);

            if (!journal.TryAppend(payload, isStrokeStart, isClear, out uint seq))
                return (null, chainId, (byte)step, seq, "Step drawing byte limit (1 MiB) exceeded.");

            return (room, chainId, (byte)step, seq, null);
        }
    }

    public bool TryGetJournalForFetch(
        string sessionId, byte chainId, byte step, out DeltaRingBuffer? journal, out string? error)
    {
        journal = null;
        error = null;

        if (!TryGetSessionRoom(sessionId, out var room, out var playerId))
        {
            error = "Not in a room.";
            return false;
        }

        lock (room.SyncRoot)
        {
            if (chainId >= room.Chains.Count || step >= room.Chains[chainId].Steps.Count)
            {
                error = "Invalid chain or step.";
                return false;
            }

            bool isCompletedStep = room.Phase == GamePhase.Reveal || step < room.CurrentStep;
            bool isOwnCurrentStep = false;
            if (!isCompletedStep && step == room.CurrentStep)
            {
                int seat = room.GetSeatIndexUnsafe(playerId);
                isOwnCurrentStep = seat >= 0 && room.GetChainForSeatUnsafe(seat, step) == chainId;
            }

            if (!isCompletedStep && !isOwnCurrentStep)
            {
                error = "Access denied for in-progress opponent drawing.";
                return false;
            }

            journal = room.Chains[chainId].Steps[step].Journal;
            return true;
        }
    }

    //timer tarafından çağrılır; süresi dolan odaları sonraki tura geçirir.
    public List<PhaseTransitionResult> AdvanceExpiredRooms(DateTimeOffset? now = null)
    {
        var transitions = new List<PhaseTransitionResult>();
        var ts = now ?? DateTimeOffset.UtcNow;

        foreach (var room in _rooms.Values)
        {
            lock (room.SyncRoot)
            {
                if (room.Phase is GamePhase.Prompting or GamePhase.Drawing or GamePhase.Guessing &&
                    room.PhaseDeadline.HasValue && ts >= room.PhaseDeadline.Value)
                {
                    room.AdvancePhaseUnsafe(ts);
                    transitions.Add(BuildTransitionUnsafe(room, ts));
                }
            }
        }

        return transitions;
    }

    public List<(Room Room, PlayerState EvictedPlayer)> EvictExpiredPlayers() =>
        EvictExpiredPlayers(out _);

    public List<(Room Room, PlayerState EvictedPlayer)> EvictExpiredPlayers(
        out List<PhaseTransitionResult> transitions, DateTimeOffset? now = null)
    {
        var evicted = new List<(Room, PlayerState)>();
        transitions = new List<PhaseTransitionResult>();
        var ts = now ?? DateTimeOffset.UtcNow;

        foreach (var kvp in _rooms)
        {
            var room = kvp.Value;
            lock (room.SyncRoot)
            {
                var expiredIds = room.Players.Values
                    .Where(p => !p.IsConnected && p.DisconnectedAt.HasValue && (ts - p.DisconnectedAt.Value) >= DisconnectGracePeriod)
                    .Select(p => p.PlayerId)
                    .ToList();

                foreach (var pid in expiredIds)
                {
                    if (room.Players.Remove(pid, out var removed))
                        evicted.Add((room, removed));
                }

                if (room.Players.Count == 0)
                {
                    _rooms.TryRemove(kvp.Key, out _);
                }
                else if (expiredIds.Count > 0)
                {
                    room.ReassignHostIfNeededUnsafe();
                    var tr = TryAdvanceIfCompletedUnsafe(room, ts);
                    if (tr is not null) transitions.Add(tr);
                }
            }
        }

        return evicted;
    }
    public uint? RecordDrawingDelta(string sessionId, byte[] deltaPayload)
    {
        if (!TryGetSessionRoom(sessionId, out var room, out _))
            return null;

        return room.DeltaJournal.Append(deltaPayload);
    }

    public bool TryGetSessionRoom(string sessionId, out Room room, out string playerId)
    {
        room = null!;
        playerId = string.Empty;
        if (!_sessionIndex.TryGetValue(sessionId, out var binding))
            return false;

        playerId = binding.PlayerId;
        return _rooms.TryGetValue(binding.RoomId, out room!);
    }

    private static PhaseTransitionResult? TryAdvanceIfCompletedUnsafe(Room room, DateTimeOffset now)
    {
        if (room.Phase is not (GamePhase.Prompting or GamePhase.Drawing or GamePhase.Guessing))
            return null;

        var connectedSeated = room.Seats
            .Select(pid => room.Players.TryGetValue(pid, out var p) ? p : null)
            .Where(p => p is not null && p.IsConnected)
            .ToList();

        if (connectedSeated.Count > 0 && connectedSeated.All(p => p!.HasSubmitted))
        {
            room.AdvancePhaseUnsafe(now);
            return BuildTransitionUnsafe(room, now);
        }

        return null;
    }

    private static PhaseTransitionResult BuildTransitionUnsafe(Room room, DateTimeOffset now)
    {
        int duration = room.Phase == GamePhase.Drawing ? room.RoundDurationSec : room.TextDurationSec;
        var phaseChanged = new PhaseChangedPayload(
            room.RoomId,
            room.Phase.ToString(),
            room.RoundIndex,
            duration,
            room.GetRemainingSecondsUnsafe(now));

        GameResultPayload? gameResult = room.Phase == GamePhase.Reveal
            ? BuildGameResultUnsafe(room)
            : null;

        var assignments = new List<PlayerAssignment>();
        if (room.Phase is GamePhase.Prompting or GamePhase.Drawing or GamePhase.Guessing)
        {
            foreach (var pid in room.Seats)
            {
                if (!room.Players.TryGetValue(pid, out var player) || !player.IsConnected)
                    continue;

                var assignment = BuildAssignmentForPlayerUnsafe(room, pid, now);
                if (assignment is not null)
                    assignments.Add(new PlayerAssignment(player.SessionId, assignment));
            }
        }

        return new PhaseTransitionResult(room, room.Phase, phaseChanged, gameResult, assignments);
    }

    private static RoundAssignmentPayload? BuildAssignmentForPlayerUnsafe(Room room, string playerId, DateTimeOffset now)
    {
        if (room.Phase is not (GamePhase.Prompting or GamePhase.Drawing or GamePhase.Guessing))
            return null;

        int seat = room.GetSeatIndexUnsafe(playerId);
        if (seat < 0) return null;

        int step = room.CurrentStep;
        byte chainId = room.GetChainForSeatUnsafe(seat, step);
        var input = room.GetInputForStepUnsafe(chainId, step);
        uint currentDrawSeq = room.Phase == GamePhase.Drawing
            ? room.Chains[chainId].Steps[step].LastSeq
            : 0;

        return new RoundAssignmentPayload(
            RoomId: room.RoomId,
            RoundIndex: room.RoundIndex,
            Step: step,
            Kind: room.Phase.ToString(),
            ChainId: chainId,
            RemainingSec: room.GetRemainingSecondsUnsafe(now),
            Input: input,
            CurrentDrawSeq: currentDrawSeq);
    }

    private static GameResultPayload BuildGameResultUnsafe(Room room)
    {
        var chains = room.Chains.Select(c => new ChainResultDto(
            c.ChainId,
            c.Steps.Select(s => new StepResultDto(
                s.Step,
                s.Kind.ToString(),
                s.AuthorPlayerId,
                s.AuthorName,
                s.CarriedForward,
                s.Text,
                s.LastSeq)).ToList()
        )).ToList();

        return new GameResultPayload(room.RoomId, chains);
    }

    private static DeltaRingBuffer? GetOwnCurrentStepJournalUnsafe(Room room, string playerId)
    {
        if (room.Phase != GamePhase.Drawing) return null;
        int seat = room.GetSeatIndexUnsafe(playerId);
        if (seat < 0) return null;

        int step = room.CurrentStep;
        byte chainId = room.GetChainForSeatUnsafe(seat, step);
        return room.Chains[chainId].Steps[step].Journal;
    }

    private static string GenerateRoomCode()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        return string.Create(6, chars, (span, alphabet) =>
        {
            for (int i = 0; i < span.Length; i++)
                span[i] = alphabet[Random.Shared.Next(alphabet.Length)];
        });
    }

    private static string SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Guest";
        string trimmed = name.Trim();
        return trimmed.Length > 24 ? trimmed[..24] : trimmed;
    }
}