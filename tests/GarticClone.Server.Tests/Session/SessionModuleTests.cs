using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GarticClone.Server.Modules.Session;
using GarticClone.Server.Protocol;
using GarticClone.Server.Protocol.Opcodes;
using GarticClone.Server.Telemetry;
using GarticClone.Server.Tests.Framework;
using GarticClone.Server.Tests.Helpers;

namespace GarticClone.Server.Tests.Session;

public class SessionModuleTests
{
    private static ServerServices Services() => new()
    {
        Sessions = new SessionRegistry(),
        Bandwidth = new BandwidthMonitor()
    };

    [Test("room creation, joining and capacity enforcement")]
    public void RoomCreateAndJoin()
    {
        var manager = new RoomManager();
        var (room, host) = manager.CreateRoom("c1", "Esra", maxPlayers: 2, roundDurationSec: 45);

        Assert.Equal(GamePhase.Lobby, room.Phase);
        Assert.Equal(host.PlayerId, room.HostPlayerId);

        var (joinedRoom, player2, err2) = manager.JoinRoom("c2", room.RoomId, "Gulbeyaz");
        Assert.True(err2 is null);
        Assert.Equal(room.RoomId, Assert.NotNull(joinedRoom).RoomId);
        Assert.True(player2 is not null);

        var (_, _, err3) = manager.JoinRoom("c3", room.RoomId, "Mustafa");
        Assert.Equal("Room is full.", err3);
    }

    [Test("phase state machine advances only when all connected players submit")]
    public void PhaseStateMachine()
    {
        var manager = new RoomManager();
        var (room, _) = manager.CreateRoom("c1", "Esra", maxPlayers: 4, roundDurationSec: 60);
        manager.JoinRoom("c2", room.RoomId, "Halil");

        var (_, _, nonHostErr) = manager.StartGame("c2");
        Assert.Equal("Only the host can start the game.", nonHostErr);

        var (_, phase1, startErr) = manager.StartGame("c1");
        Assert.True(startErr is null);
        Assert.Equal(GamePhase.Prompting, phase1);

        var (_, adv1, cur1, _) = manager.SubmitPhase("c1", "Ucan kedi");
        Assert.True(!adv1);
        Assert.Equal(GamePhase.Prompting, cur1);

        var (_, adv2, cur2, _) = manager.SubmitPhase("c2", "Uzayda cay");
        Assert.True(adv2);
        Assert.Equal(GamePhase.Drawing, cur2);
    }

    [Test("ring buffer serves partial deltas on brief drop and keyframe snapshot on overflow")]
    public void RingBufferCatchUpAndOverflow()
    {
        var buffer = new DeltaRingBuffer(capacity: 3);
        buffer.SaveKeyframe("BASE64_KEYFRAME_V1");

        uint s1 = buffer.Append([1, 2]);
        uint s2 = buffer.Append([3, 4]);
        uint s3 = buffer.Append([5, 6]);

        Assert.Equal(1u, s1);
        Assert.Equal(3u, s3);

        var partial = buffer.GetCatchUp(lastAckSeq: 1);
        Assert.True(!partial.FullSnapshotIncluded);
        Assert.Equal(2, partial.MissedDeltas.Count);
        Assert.Equal(2u, partial.MissedDeltas[0].Seq);
        Assert.Equal(3u, partial.MissedDeltas[1].Seq);

        buffer.Append([7, 8]);
        buffer.Append([9, 10]);

        var full = buffer.GetCatchUp(lastAckSeq: 1);
        Assert.True(full.FullSnapshotIncluded);
        Assert.Equal("BASE64_KEYFRAME_V1", full.KeyframeSnapshotBase64);
        Assert.Equal(5u, full.LatestSeq);
    }

    [Test("disconnect reassigns host and eviction removes expired peers")]
    public void DisconnectAndEviction()
    {
        var manager = new RoomManager { DisconnectGracePeriod = TimeSpan.Zero };
        var (room, host) = manager.CreateRoom("c1", "Esra", maxPlayers: 4, roundDurationSec: 60);
        var (_, player2, _) = manager.JoinRoom("c2", room.RoomId, "Berke");

        var (_, disconnected) = manager.HandleDisconnect("c1");
        Assert.True(disconnected is not null);
        Assert.True(!disconnected!.IsConnected);
        Assert.Equal(player2!.PlayerId, room.HostPlayerId);

        var evicted = manager.EvictExpiredPlayers();
        Assert.Equal(1, evicted.Count);
        Assert.Equal(host.PlayerId, evicted[0].EvictedPlayer.PlayerId);
    }

    [Test("end-to-end reconnect via Dispatcher delivers missed deltas in SyncSnapshot")]
    public async Task EndToEndReconnectSync()
    {
        await using var pair1 = await LoopbackConnection.CreateAsync();
        await using var pair2 = await LoopbackConnection.CreateAsync();

        var services = Services();
        var dispatcher = new Dispatcher(services);
        var module = new SessionModule();
        dispatcher.RegisterModule(module);

        var session1 = new ClientSession(pair1.Server);
        services.Sessions.Add(session1);

        dispatcher.Dispatch(session1, MessageCodec.Encode(
            SessionOp.RoomCreate, JsonPayload.Encode(new RoomCreateRequest("Esra"))));

        var createReply = MessageCodec.Decode(await pair1.ReceiveAsync());
        Assert.Equal(SessionOp.RoomState, createReply.Opcode);
        var roomState = Assert.NotNull(JsonPayload.Decode<RoomStatePayload>(createReply.Payload.Span));

        module.Rooms.RecordDrawingDelta(session1.Id, [10, 20]);
        module.Rooms.RecordDrawingDelta(session1.Id, [30, 40]);

        module.OnClientDisconnected(session1.Id, services.Sessions);
        services.Sessions.Remove(session1.Id);

        var session2 = new ClientSession(pair2.Server);
        services.Sessions.Add(session2);

        dispatcher.Dispatch(session2, MessageCodec.Encode(
            SessionOp.SyncRequest,
            JsonPayload.Encode(new SyncRequestPayload(roomState.RoomId, roomState.YourPlayerId, LastAckSeq: 1))));

        var syncReply = MessageCodec.Decode(await pair2.ReceiveAsync());
        Assert.Equal(SessionOp.SyncSnapshot, syncReply.Opcode);

        var snapshot = Assert.NotNull(JsonPayload.Decode<SyncSnapshotPayload>(syncReply.Payload.Span));
        Assert.Equal(1, snapshot.MissedDeltas.Count);
        Assert.Equal(2u, snapshot.MissedDeltas[0].Seq);
        Assert.Equal(2u, snapshot.LatestDeltaSeq);
    }

    // --- v2 YENİ TESTLER ---

    [Test("start requires >= 2 players, join blocked after start, restart allowed from Reveal")]
    public void StartAndJoinRules()
    {
        var manager = new RoomManager();
        var (room, _) = manager.CreateRoom("c1", "Esra", maxPlayers: 4, roundDurationSec: 60);

        // Tek kişiyle başlayamaz
        var (_, _, err1) = manager.StartGame("c1");
        Assert.True(err1 is not null);

        manager.JoinRoom("c2", room.RoomId, "Gulbeyaz");
        var (_, p1, errStart) = manager.StartGame("c1");
        Assert.True(errStart is null);
        Assert.Equal(GamePhase.Prompting, p1);

        // Oyun başladıktan sonra katılım reddedilmeli
        var (_, _, errJoin) = manager.JoinRoom("c3", room.RoomId, "Mustafa");
        Assert.Equal("Game already in progress.", errJoin);

        // 2 adımda Reveal'a ulaş (Prompting -> Drawing -> Reveal)
        manager.SubmitPhase("c1", "Kedi");
        manager.SubmitPhase("c2", "Kopek");
        manager.SubmitPhase("c1", "");
        manager.SubmitPhase("c2", "");
        Assert.Equal(GamePhase.Reveal, room.Phase);

        // Reveal'dan tekrar başlatılabilmeli
        var (_, pRestart, errRestart) = manager.StartGame("c1");
        Assert.True(errRestart is null);
        Assert.Equal(GamePhase.Prompting, pRestart);
    }

    [Test("holder rotation formula works for N=2, 3, 4 and delivers right assignments")]
    public void HolderRotationAndAssignments()
    {
        foreach (int n in new[] { 2, 3, 4 })
        {
            var manager = new RoomManager();
            var (room, _) = manager.CreateRoom("c0", "P0", maxPlayers: 8, roundDurationSec: 60);
            for (int i = 1; i < n; i++)
                manager.JoinRoom($"c{i}", room.RoomId, $"P{i}");

            manager.StartGame("c0", out var tr0);
            Assert.Equal(n, Assert.NotNull(tr0).Assignments.Count);

            // Step 0: seat p holds chain p
            for (int p = 0; p < n; p++)
            {
                Assert.Equal((byte)p, tr0.Assignments[p].Payload.ChainId);
                manager.SubmitPhase($"c{p}", $"Prompt-{p}", out var trNext);
                if (p == n - 1)
                {
                    // Step 1 (Drawing): seat p holds chain (p - 1 + n) % n
                    Assert.Equal(GamePhase.Drawing, Assert.NotNull(trNext).NewPhase);
                    for (int seat = 0; seat < n; seat++)
                    {
                        byte expectedChain = (byte)((seat - 1 + n) % n);
                        Assert.Equal(expectedChain, trNext.Assignments[seat].Payload.ChainId);
                        Assert.Equal("text", trNext.Assignments[seat].Payload.Input.Type);
                        Assert.Equal($"Prompt-{expectedChain}", trNext.Assignments[seat].Payload.Input.Text);
                    }
                }
            }
        }
    }

    [Test("empty step 0 gets default prompt, mid-stroke disconnect counts, carry-forward works")]
    public void CarryForwardAndDefaultPrompt()
    {
        var manager = new RoomManager();
        var (room, _) = manager.CreateRoom("c0", "P0", maxPlayers: 4, roundDurationSec: 60);
        manager.JoinRoom("c1", room.RoomId, "P1");
        manager.JoinRoom("c2", room.RoomId, "P2");

        var t0 = DateTimeOffset.UtcNow;
        manager.StartGame("c0", out _, t0);

        // Step 0: P0 boş bıraktı, P1 ve P2 yazdı
        manager.SubmitPhase("c0", "   ", out _, t0);
        manager.SubmitPhase("c1", "Gunes", out _, t0);
        manager.SubmitPhase("c2", "Deniz", out var trDraw, t0);

        // P0 boş bıraktığı için sunucu default prompt doldurmuş olmalı
        Assert.True(!string.IsNullOrWhiteSpace(room.Chains[0].Steps[0].Text));
        Assert.Equal(GamePhase.Drawing, Assert.NotNull(trDraw).NewPhase);

        // Step 1 (Drawing): P0 çizgi başlattı sonra koptu (geçerli sayılmalı), P1 hiç çizmedi (carry-forward), P2 çizdi
        var (_, c0Chain, c0Step, seq0, err0) = manager.RecordStroke("c0", [1, 2, 3], isStrokeStart: true);
        Assert.True(err0 is null);
        Assert.Equal(1u, seq0);
        Assert.Equal((byte)1, c0Step);

        manager.HandleDisconnect("c0", out _, t0); // Koptu ama çizimi duruyor
        manager.SubmitPhase("c1", "", out _, t0);  // Hiç çizmedi -> carry-forward
        manager.RecordStroke("c2", [9, 9], isStrokeStart: true);
        manager.SubmitPhase("c2", "", out var trGuess, t0);

        Assert.Equal(GamePhase.Guessing, Assert.NotNull(trGuess).NewPhase);

        // P0'ın çalıştığı zincir (c0Chain) geçerli çizim içermeli, P1'in zinciri (chain 0) carry-forward olmalı
        Assert.True(!room.Chains[c0Chain].Steps[1].CarriedForward);
        Assert.True(room.Chains[0].Steps[1].CarriedForward);
    }

    [Test("journals are isolated per (chain, step) and timer advances expired rooms")]
    public void SeparateJournalsAndTimerAdvance()
    {
        var manager = new RoomManager();
        var (room, _) = manager.CreateRoom("c0", "P0", maxPlayers: 4, roundDurationSec: 20, textDurationSec: 10);
        manager.JoinRoom("c1", room.RoomId, "P1");

        var t0 = DateTimeOffset.UtcNow;
        manager.StartGame("c0", out _, t0);

        // 11 saniye geçince timer Prompting -> Drawing geçişini yapmalı
        var expired1 = manager.AdvanceExpiredRooms(t0.AddSeconds(11));
        Assert.Equal(1, expired1.Count);
        Assert.Equal(GamePhase.Drawing, expired1[0].NewPhase);

        // İki oyuncu farklı zincirlere çizdiğinde seq numaraları bağımsız 1'den başlamalı
        var (_, chainA, _, seqA, _) = manager.RecordStroke("c0", [1], isStrokeStart: true);
        var (_, chainB, _, seqB, _) = manager.RecordStroke("c1", [2], isStrokeStart: true);
        Assert.True(chainA != chainB);
        Assert.Equal(1u, seqA);
        Assert.Equal(1u, seqB);

        // 25 saniye sonra Drawing -> Reveal ve GameResult dönmeli
        var expired2 = manager.AdvanceExpiredRooms(t0.AddSeconds(36));
        Assert.Equal(1, expired2.Count);
        Assert.Equal(GamePhase.Reveal, expired2[0].NewPhase);
        Assert.True(expired2[0].GameResult is not null);
        Assert.Equal(2, expired2[0].GameResult!.Chains.Count);
    }

    [Test("disconnect of last pending player triggers phase completion")]
    public void CompletionRecheckOnDisconnect()
    {
        var manager = new RoomManager();
        var (room, _) = manager.CreateRoom("c0", "P0", maxPlayers: 4, roundDurationSec: 60);
        manager.JoinRoom("c1", room.RoomId, "P1");

        manager.StartGame("c0");
        manager.SubmitPhase("c0", "Kedi");

        // c1 gönderim yapmadan koparsa oyun kilitlenmemeli, direkt Drawing'e geçmeli
        manager.HandleDisconnect("c1", out var transition);
        Assert.True(transition is not null);
        Assert.Equal(GamePhase.Drawing, transition!.NewPhase);
    }

    [Test("skipped drawing with no earlier drawing on the chain: the guesser gets 'none' and writes a prompt")]
    public void SkippedDrawingWithNoEarlierDrawing()
    {
        var manager = new RoomManager();
        var (room, _) = manager.CreateRoom("c0", "P0", maxPlayers: 8, roundDurationSec: 60);
        manager.JoinRoom("c1", room.RoomId, "P1");
        manager.JoinRoom("c2", room.RoomId, "P2");
        manager.StartGame("c0");
        for (int p = 0; p < 3; p++) manager.SubmitPhase($"c{p}", $"Prompt-{p}");

        // Step 1 (Drawing): seat 1 holds chain 0 and draws nothing; the others draw.
        manager.RecordStroke("c0", [1], isStrokeStart: true);
        manager.RecordStroke("c2", [1], isStrokeStart: true);
        manager.SubmitPhase("c0", "");
        manager.SubmitPhase("c1", "");
        manager.SubmitPhase("c2", "", out var guessingStep);

        // Step 2 (Guessing): seat 2 holds chain 0, which has no drawing at all.
        var transition = Assert.NotNull(guessingStep);
        Assert.Equal("none", transition.Assignments.Single(a => a.SessionId == "c2").Payload.Input.Type);
        // The other two guessers get the drawings drawn for them.
        Assert.Equal("strokes", transition.Assignments.Single(a => a.SessionId == "c0").Payload.Input.Type);
        Assert.Equal("strokes", transition.Assignments.Single(a => a.SessionId == "c1").Payload.Input.Type);
    }

    [Test("skipped drawing: the next guesser gets the earlier drawing on the chain")]
    public void SkippedDrawingGetsEarlierDrawing()
    {
        var manager = new RoomManager();
        var (room, _) = manager.CreateRoom("c0", "P0", maxPlayers: 8, roundDurationSec: 60);
        for (int i = 1; i < 5; i++) manager.JoinRoom($"c{i}", room.RoomId, $"P{i}");
        manager.StartGame("c0");
        for (int p = 0; p < 5; p++) manager.SubmitPhase($"c{p}", $"Prompt-{p}");

        // Step 1 (Drawing): everyone draws. Step 2 (Guessing): everyone guesses.
        for (int p = 0; p < 5; p++) manager.RecordStroke($"c{p}", [1], isStrokeStart: true);
        for (int p = 0; p < 5; p++) manager.SubmitPhase($"c{p}", "");
        for (int p = 0; p < 5; p++) manager.SubmitPhase($"c{p}", $"Guess-{p}");

        // Step 3 (Drawing): seat 3 holds chain 0 and draws nothing; the others draw.
        for (int p = 0; p < 5; p++)
            if (p != 3) manager.RecordStroke($"c{p}", [1], isStrokeStart: true);
        PhaseTransitionResult? step4 = null;
        for (int p = 0; p < 5; p++)
        {
            manager.SubmitPhase($"c{p}", "", out var tr);
            if (tr is not null) step4 = tr;
        }

        // Step 4 (Guessing): seat 4 holds chain 0. Its step-3 drawing was skipped, so it gets the step-1 drawing.
        var transition = Assert.NotNull(step4);
        var input = transition.Assignments.Single(a => a.SessionId == "c4").Payload.Input;
        Assert.Equal("strokes", input.Type);
        Assert.Equal(1, input.SourceStep ?? -1);
        Assert.True(input.CarriedForward);
        // Seat 0 holds chain 1 and gets the drawing from the step just before, so it is not carried forward.
        Assert.True(!transition.Assignments.Single(a => a.SessionId == "c0").Payload.Input.CarriedForward);
    }

    [Test("skipped guess: the next drawer gets the earlier prompt, not an earlier drawing")]
    public void SkippedGuessGetsEarlierPrompt()
    {
        var manager = new RoomManager();
        var (room, _) = manager.CreateRoom("c0", "P0", maxPlayers: 8, roundDurationSec: 60);
        for (int i = 1; i < 4; i++) manager.JoinRoom($"c{i}", room.RoomId, $"P{i}");
        manager.StartGame("c0");
        for (int p = 0; p < 4; p++) manager.SubmitPhase($"c{p}", $"Prompt-{p}");
        for (int p = 0; p < 4; p++) manager.RecordStroke($"c{p}", [1], isStrokeStart: true);
        for (int p = 0; p < 4; p++) manager.SubmitPhase($"c{p}", "");

        // Step 2 (Guessing): seat 2 holds chain 0 and writes nothing.
        PhaseTransitionResult? step3 = null;
        for (int p = 0; p < 4; p++)
        {
            manager.SubmitPhase($"c{p}", p == 2 ? "" : $"Guess-{p}", out var tr);
            if (tr is not null) step3 = tr;
        }

        // Step 3 (Drawing): seat 3 holds chain 0, so it gets the step-0 prompt instead of the step-1 drawing.
        var transition = Assert.NotNull(step3);
        var input = transition.Assignments.Single(a => a.SessionId == "c3").Payload.Input;
        Assert.Equal("text", input.Type);
        Assert.Equal("Prompt-0", input.Text);
        Assert.Equal(0, input.SourceStep ?? -1);
        Assert.True(input.CarriedForward);
        // Seat 0 holds chain 1 and gets the guess written just before it.
        Assert.Equal("Guess-3", transition.Assignments.Single(a => a.SessionId == "c0").Payload.Input.Text);
    }
}
