using System;
using System.Collections.Generic;
using System.Linq;

namespace GarticClone.Server.Modules.Session;

public enum GamePhase
{
    Lobby,
    Prompting,
    Drawing,
    Guessing,
    Reveal
}

public sealed class PlayerState
{
    public required string PlayerId { get; init; }
    public required string SessionId { get; set; }
    public required string Name { get; set; }
    public bool IsConnected { get; set; } = true;
    public DateTimeOffset? DisconnectedAt { get; set; }
    public bool HasSubmitted { get; set; }
}

public sealed class ChainStep
{
    public int Step { get; }
    public GamePhase Kind { get; }
    public string AuthorPlayerId { get; }
    public string AuthorName { get; }

    public string? Text { get; set; }
    public bool CarriedForward { get; set; }
    public DeltaRingBuffer? Journal { get; private set; }

    public uint LastSeq => Journal?.CurrentSeq ?? 0;
    public bool HasValidDrawingInput => Journal is not null && Journal.HasStrokeStartSinceClear;

    public ChainStep(int step, GamePhase kind, string authorPlayerId, string authorName)
    {
        Step = step;
        Kind = kind;
        AuthorPlayerId = authorPlayerId;
        AuthorName = authorName;
    }

    //Bellek tasarrufu için ilk çizim paketi geldiğinde günlüğü oluşturur
    public DeltaRingBuffer GetOrCreateJournal(int capacity, int maxBytes)
    {
        Journal ??= new DeltaRingBuffer(capacity, maxBytes);
        return Journal;
    }
}

public sealed class ChainState
{
    public byte ChainId { get; }
    public List<ChainStep> Steps { get; } = new();

    public ChainState(byte chainId) => ChainId = chainId;
}

public sealed class Room
{
    public const int MaxStepJournalBytes = 1024 * 1024; // 1 MiB
    public const int MaxPromptLength = 100;

    private static readonly string[] DefaultPrompts =
    [
        "A cat riding a skateboard",
        "Astronaut drinking tea on the moon",
        "Penguin wearing sunglasses",
        "Robot baking a birthday cake",
        "Dragon stuck in traffic",
        "Octopus playing the piano",
        "Wizard ordering pizza",
        "Pirate walking a goldfish",
        "Dinosaur at a coffee shop",
        "Ninja watering houseplants"
    ];

    public object SyncRoot { get; } = new();

    public string RoomId { get; }
    public string HostPlayerId { get; set; }
    public int MaxPlayers { get; }
    public int RoundDurationSec { get; set; }
    public int TextDurationSec { get; set; }

    public GamePhase Phase { get; set; } = GamePhase.Lobby;
    public int RoundIndex { get; set; }
    public DateTimeOffset? PhaseDeadline { get; set; }

    //0-tabanlı adım indeksi (Prompting = 0, Drawing = 1, Guessing = 2...)
    public int CurrentStep => RoundIndex > 0 ? RoundIndex - 1 : -1;

    public Dictionary<string, PlayerState> Players { get; } = new();
    public Dictionary<string, string> KnownPlayerNames { get; } = new();
    public Dictionary<string, string> CurrentRoundSubmissions { get; } = new();

    //v2: Oyun başında dondurulan koltuklar ve zincirler
    public List<string> Seats { get; } = new();
    public List<ChainState> Chains { get; } = new();

    //Eski testlerin (RecordDrawingDelta) kırılmaması için korunan oda düzeyi tampon
    public DeltaRingBuffer DeltaJournal { get; } = new(capacity: 500);

    public Room(string roomId, string hostPlayerId, int maxPlayers, int roundDurationSec, int textDurationSec = 30)
    {
        RoomId = roomId;
        HostPlayerId = hostPlayerId;
        MaxPlayers = Math.Clamp(maxPlayers, 2, 16);
        RoundDurationSec = Math.Clamp(roundDurationSec, 10, 180);
        TextDurationSec = Math.Clamp(textDurationSec, 10, 180);
    }

    public int StepJournalCapacity => RoundDurationSec * 60 + 100;

    public bool HasActiveSession(string sessionId)
    {
        lock (SyncRoot)
            return Players.Values.Any(p => p.IsConnected && p.SessionId == sessionId);
    }

    public int GetRemainingSecondsUnsafe(DateTimeOffset now)
    {
        if (PhaseDeadline is null) return 0;
        double remaining = (PhaseDeadline.Value - now).TotalSeconds;
        return remaining <= 0 ? 0 : (int)Math.Ceiling(remaining);
    }

    //Formül: step s'de koltuk p'deki oyuncu chain (p - s) mod N üzerinde çalışır
    public byte GetChainForSeatUnsafe(int seatIndex, int step)
    {
        int n = Seats.Count;
        int chain = ((seatIndex - step) % n + n) % n;
        return (byte)chain;
    }

    public int GetSeatIndexUnsafe(string playerId) => Seats.IndexOf(playerId);

    public IReadOnlyList<PlayerDto> ToPlayerDtosUnsafe() =>
        Players.Values
            .Select(p => new PlayerDto(p.PlayerId, p.Name, p.PlayerId == HostPlayerId, p.IsConnected, p.HasSubmitted))
            .ToList();

    //Yeni oyun başlatırken bağlı oyuncuları koltuklara dondurur ve N zincir oluşturur
    public void StartNewGameUnsafe(DateTimeOffset now)
    {
        Seats.Clear();
        Chains.Clear();
        CurrentRoundSubmissions.Clear();

        foreach (var p in Players.Values)
            p.HasSubmitted = false;

        var seatedPlayers = Players.Values.Where(p => p.IsConnected).ToList();
        for (int i = 0; i < seatedPlayers.Count; i++)
        {
            Seats.Add(seatedPlayers[i].PlayerId);
            KnownPlayerNames[seatedPlayers[i].PlayerId] = seatedPlayers[i].Name;
            Chains.Add(new ChainState((byte)i));
        }

        BeginStepUnsafe(step: 0, GamePhase.Prompting, now);
    }

    //Mevcut adımın sonuçlarını zincirlere işler (carry-forward dahil), sonra sonraki adıma geçer
    public GamePhase AdvancePhaseUnsafe(DateTimeOffset now)
    {
        if (Phase == GamePhase.Lobby)
        {
            StartNewGameUnsafe(now);
            return Phase;
        }

        if (Phase is GamePhase.Prompting or GamePhase.Drawing or GamePhase.Guessing)
        {
            CommitCurrentStepUnsafe();
        }

        CurrentRoundSubmissions.Clear();
        foreach (var p in Players.Values)
            p.HasSubmitted = false;

        int nextStep = CurrentStep + 1;
        if (nextStep >= Seats.Count)
        {
            Phase = GamePhase.Reveal;
            PhaseDeadline = null;
            return Phase;
        }

        GamePhase nextPhase = (nextStep % 2 == 1) ? GamePhase.Drawing : GamePhase.Guessing;
        BeginStepUnsafe(nextStep, nextPhase, now);
        return Phase;
    }

    private void BeginStepUnsafe(int step, GamePhase phase, DateTimeOffset now)
    {
        Phase = phase;
        RoundIndex = step + 1;
        int duration = phase == GamePhase.Drawing ? RoundDurationSec : TextDurationSec;
        PhaseDeadline = now.AddSeconds(duration);

        for (int seat = 0; seat < Seats.Count; seat++)
        {
            byte chainId = GetChainForSeatUnsafe(seat, step);
            string authorId = Seats[seat];
            string authorName = Players.TryGetValue(authorId, out var player)
                ? player.Name
                : KnownPlayerNames.GetValueOrDefault(authorId, "Left Player");

            Chains[chainId].Steps.Add(new ChainStep(step, phase, authorId, authorName));
        }
    }

    private void CommitCurrentStepUnsafe()
    {
        int step = CurrentStep;
        if (step < 0) return;

        foreach (var chain in Chains)
        {
            if (step >= chain.Steps.Count) continue;
            var entry = chain.Steps[step];

            if (entry.Kind == GamePhase.Prompting)
            {
                if (CurrentRoundSubmissions.TryGetValue(entry.AuthorPlayerId, out var raw) &&
                    !string.IsNullOrWhiteSpace(raw))
                {
                    entry.Text = raw.Trim();
                    entry.CarriedForward = false;
                }
                else
                {
                    //Adım 0 boş kaldıysa sunucu kelime listesinden rastgele prompt atar
                    entry.Text = DefaultPrompts[Random.Shared.Next(DefaultPrompts.Length)];
                    entry.CarriedForward = true;
                }
            }
            else if (entry.Kind == GamePhase.Guessing)
            {
                if (CurrentRoundSubmissions.TryGetValue(entry.AuthorPlayerId, out var raw) &&
                    !string.IsNullOrWhiteSpace(raw))
                {
                    entry.Text = raw.Trim();
                    entry.CarriedForward = false;
                }
                else
                {
                    entry.CarriedForward = true;
                }
            }
            else if (entry.Kind == GamePhase.Drawing)
            {
                entry.CarriedForward = !entry.HasValidDrawingInput;
            }
        }
    }

    //Zincirde bu adımın girdisini bulur. Çizim adımı metin (istem), tahmin adımı çizim bekler
    //Önceki adım boş geçildiyse aynı türden en son geçerli girdi verilir (daha eski bir istem veya çizim)
    //Zincirde hiç çizim yoksa tahmin adımı "none" alır ve oyuncu bir istem yazar
    public AssignmentInputDto GetInputForStepUnsafe(byte chainId, int currentStep)
    {
        var steps = Chains[chainId].Steps;
        if (currentStep <= 0 || currentStep >= steps.Count)
            return new AssignmentInputDto("none", null, null, null, false);

        bool wantsDrawing = steps[currentStep].Kind == GamePhase.Guessing;

        for (int s = currentStep - 1; s >= 0; s--)
        {
            var prev = steps[s];
            bool isLastStep = (s == currentStep - 1);

            if (wantsDrawing)
            {
                if (prev.Kind == GamePhase.Drawing && !prev.CarriedForward && prev.HasValidDrawingInput)
                {
                    return new AssignmentInputDto(
                        Type: "strokes",
                        Text: null,
                        SourceStep: s,
                        LastSeq: prev.LastSeq,
                        CarriedForward: !isLastStep);
                }
            }
            else
            {
                //Prompting (step 0) her zaman metne sahiptir (boşsa sunucu doldurdu)
                if ((!prev.CarriedForward || s == 0) && !string.IsNullOrEmpty(prev.Text))
                {
                    return new AssignmentInputDto(
                        Type: "text",
                        Text: prev.Text,
                        SourceStep: s,
                        LastSeq: null,
                        CarriedForward: !isLastStep || prev.CarriedForward);
                }
            }
        }

        return new AssignmentInputDto("none", null, null, null, true);
    }

    public void ReassignHostIfNeededUnsafe()
    {
        if (Players.TryGetValue(HostPlayerId, out var currentHost) && currentHost.IsConnected)
            return;

        var nextHost = Players.Values.FirstOrDefault(p => p.IsConnected);
        if (nextHost is not null)
            HostPlayerId = nextHost.PlayerId;
    }
}