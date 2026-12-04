using System.Collections.Generic;

namespace GarticClone.Server.Modules.Session;

// --- İstemciden Gelen İstekler (Requests) ---
public sealed record RoomCreateRequest(
    string? PlayerName,
    int MaxPlayers = 10,
    int RoundDurationSec = 60,
    int TextDurationSec = 30);

public sealed record RoomJoinRequest(string RoomId, string? PlayerName);
public sealed record PhaseSubmitRequest(string Content);
public sealed record SyncRequestPayload(string RoomId, string PlayerId, uint LastAckSeq);

// --- Sunucudan Giden Yanıtlar (Responses / Broadcasts) ---
public sealed record PlayerDto(
    string PlayerId,
    string Name,
    bool IsHost,
    bool IsConnected,
    bool HasSubmitted);

public sealed record RoomStatePayload(
    string RoomId,
    string YourPlayerId,
    string Phase,
    int RoundIndex,
    int RoundDurationSec,
    uint CurrentDeltaSeq,
    IReadOnlyList<PlayerDto> Players,
    IReadOnlyList<string> SeatOrder);

public sealed record PhaseChangedPayload(
    string RoomId,
    string Phase,
    int RoundIndex,
    int RoundDurationSec,
    int RemainingSec);

public sealed record PlayerStatusPayload(
    string RoomId,
    string PlayerId,
    string PlayerName,
    string Status); // "JOINED", "LEFT", "DISCONNECTED", "RECONNECTED", "EVICTED"

public sealed record DeltaItemDto(uint Seq, string PayloadBase64);

public sealed record SyncSnapshotPayload(
    string RoomId,
    string Phase,
    int RoundIndex,
    bool FullSnapshotIncluded,
    string? KeyframeSnapshotBase64,
    uint SnapshotSeq,
    uint LatestDeltaSeq,
    IReadOnlyList<DeltaItemDto> MissedDeltas,
    IReadOnlyList<PlayerDto> Players);

// --- v2: Zincir Görevleri ve Oyun Sonucu ---
public sealed record AssignmentInputDto(
    string Type, // "none" | "text" | "strokes"
    string? Text, // Type == "text" ise
    int? SourceStep, // Type == "strokes" ise
    uint? LastSeq, // Type == "strokes" ise
    bool CarriedForward);

public sealed record RoundAssignmentPayload(
    string RoomId,
    int RoundIndex,
    int Step,
    string Kind, // "Prompting" | "Drawing" | "Guessing"
    byte ChainId,
    int RemainingSec,
    AssignmentInputDto Input,
    uint CurrentDrawSeq = 0);

public sealed record StepResultDto(
    int Step,
    string Kind,
    string AuthorPlayerId,
    string AuthorName,
    bool CarriedForward,
    string? Text,
    uint LastSeq);

public sealed record ChainResultDto(
    byte ChainId,
    IReadOnlyList<StepResultDto> Steps);

public sealed record GameResultPayload(
    string RoomId,
    IReadOnlyList<ChainResultDto> Chains);