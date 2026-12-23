using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PartitionTW.Core;

namespace PartitionTW.Tests;

public class StateEnvelopeTests
{
    private const ulong G = PartitionRules.GiB, M = PartitionRules.MiB;
    private static readonly string Hex = new('c', 64);

    internal static PendingCreate SampleCreate(string stage = "Shrunk") =>
        new(new(Operation.Create, 0, 1, 10 * G, 0, FileSystemKind.Ntfs, "Data", 'D'), 100 * G, G, 'C', stage, DiskIdentity: "disk-0",
            ExistingOffsets: [G]);

    internal static PendingRecovery SampleRecovery(string stage = "Deleted") =>
        new(new RecoveryPlan(new(Operation.Expand, 0, 1, 10 * G, RebuildRecovery: true), 2, 101 * G, G, 110 * G, G, G, 100 * G, "disk-0", 0, 1,
            G / 2, Hex), stage);

    internal static MoveJournal SampleJournal() =>
        new("disk-0", 2 * M, 6 * M, 2 * M, (int)M, [new(3 * M, 7 * M, (int)M, Hex)]);

    internal static PendingMerge SampleMerge()
    {
        var type = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7";
        PartitionInfo Part(int n, ulong offset, ulong size, char letter) => new(0, n, offset, size, letter, "NTFS", "Data", size / 2, type, 0,
            false, letter == 'C', false, false, false, false, false, false, false, false, 0, 12 * M);
        var snapshot = new StorageSnapshot([new(0, 12 * M, PartitionStyle.Gpt, "File", false, false, false, false, false, Identity: "disk")],
            [Part(1, M, M, 'C'), Part(2, 2 * M, 2 * M, 'D')]);
        var plan = MergePlanner.Plan(snapshot, 0, 1, [4 * M], 'C').Plan!;
        return new(plan, Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            [new(2, 2 * M, 2 * M, Guid.Parse("22222222-2222-2222-2222-222222222222"), Guid.Parse(type), 0x100, "Data", 'D')], 0);
    }

    private static JsonObject Envelope(byte[] sealedBytes) => JsonNode.Parse(sealedBytes)!.AsObject();
    private static byte[] Bytes(JsonNode node) => Encoding.UTF8.GetBytes(node.ToJsonString());

    [Fact]
    public void SealedRecordHasExactlyFourMembersAndOpens()
    {
        var data = StateEnvelope.Seal(PendingCreateStateStore.Schema, SampleCreate());
        var root = Envelope(data);
        Assert.Equal(["schema", "v", "payload", "sha256"], root.Select(x => x.Key));
        Assert.Equal(2, (int)root["v"]!);
        Assert.Matches("^[0-9a-f]{64}$", (string)root["sha256"]!);
        var opened = StateEnvelope.Open<PendingCreate>(data, PendingCreateStateStore.Schema, StateValidation.Check, out var legacy);
        Assert.False(legacy);
        Assert.Equal(SampleCreate().Request, opened.Request);
        Assert.Equal(SampleCreate().ExistingOffsets, opened.ExistingOffsets);
    }

    [Fact]
    public void HashCoversExactPayloadBytes()
    {
        var data = StateEnvelope.Seal("s", SampleJournal());
        using var document = JsonDocument.Parse(data);
        var raw = System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(document.RootElement.GetProperty("payload"));
        Assert.Equal(StateEnvelope.Hash(raw), document.RootElement.GetProperty("sha256").GetString());
    }

    [Theory]
    [InlineData("payload-edit")]
    [InlineData("hash-edit")]
    [InlineData("hash-upper")]
    [InlineData("hash-short")]
    [InlineData("wrong-schema")]
    [InlineData("version-1")]
    [InlineData("version-3")]
    [InlineData("version-string")]
    [InlineData("extra-member")]
    [InlineData("missing-hash")]
    [InlineData("payload-array")]
    [InlineData("payload-whitespace")]
    public void TamperedEnvelopesAreRejected(string tamper)
    {
        var root = Envelope(StateEnvelope.Seal(PendingCreateStateStore.Schema, SampleCreate()));
        byte[] data;
        switch (tamper)
        {
            case "payload-edit": root["payload"]!["OriginalSize"] = 200 * G; data = Bytes(root); break;
            case "hash-edit": root["sha256"] = new string('0', 64); data = Bytes(root); break;
            case "hash-upper": root["sha256"] = ((string)root["sha256"]!).ToUpperInvariant(); data = Bytes(root); break;
            case "hash-short": root["sha256"] = "abc"; data = Bytes(root); break;
            case "wrong-schema": root["schema"] = PendingMergeStateStore.Schema; data = Bytes(root); break;
            case "version-1": root["v"] = 1; data = Bytes(root); break;
            case "version-3": root["v"] = 3; data = Bytes(root); break;
            case "version-string": root["v"] = "2"; data = Bytes(root); break;
            case "extra-member": root["note"] = "x"; data = Bytes(root); break;
            case "missing-hash": root.Remove("sha256"); data = Bytes(root); break;
            case "payload-array": root["payload"] = new JsonArray(); data = Bytes(root); break;
            default:
            {
                // Reformatting the payload changes its bytes, so the hash no longer matches.
                var text = Encoding.UTF8.GetString(StateEnvelope.Seal(PendingCreateStateStore.Schema, SampleCreate()));
                data = Encoding.UTF8.GetBytes(text.Replace("\"payload\":{", "\"payload\":{ ", StringComparison.Ordinal));
                break;
            }
        }
        Assert.Throws<StateIntegrityException>(() => StateEnvelope.Open<PendingCreate>(data, PendingCreateStateStore.Schema, StateValidation.Check, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("{")]
    [InlineData("{\"schema\":\"partitiontw.pending-create\"}")]
    public void MalformedDataIsRejected(string text)
    {
        Assert.Throws<StateIntegrityException>(() =>
            StateEnvelope.Open<PendingCreate>(Encoding.UTF8.GetBytes(text), PendingCreateStateStore.Schema, StateValidation.Check, out _));
    }

    [Fact]
    public void OversizedDataIsRejected()
    {
        var data = new byte[4 * 1024 * 1024 + 1];
        Assert.Throws<StateIntegrityException>(() => StateEnvelope.Open<PendingCreate>(data, "s", StateValidation.Check, out _));
    }

    [Fact]
    public void ByteOrderMarkIsTolerated()
    {
        var data = StateEnvelope.Seal("s", SampleJournal());
        var opened = StateEnvelope.Open<MoveJournal>([0xEF, 0xBB, 0xBF, .. data], "s", StateValidation.Check, out _);
        Assert.Equal(SampleJournal().Completed, opened.Completed);
    }

    [Theory]
    [InlineData("unknown-member")]
    [InlineData("null-stage")]
    [InlineData("number-as-string")]
    [InlineData("missing-request")]
    public void PayloadIsReadStrictly(string kind)
    {
        var payload = JsonSerializer.SerializeToNode(SampleCreate(), StateEnvelope.Strict)!.AsObject();
        switch (kind)
        {
            case "unknown-member": payload["Extra"] = 1; break;
            case "null-stage": payload["Stage"] = null; break;
            case "number-as-string": payload["OriginalSize"] = "1"; break;
            default: payload.Remove("Request"); break;
        }
        var raw = Encoding.UTF8.GetBytes(payload.ToJsonString());
        var text = $"{{\"schema\":\"s\",\"v\":2,\"payload\":{Encoding.UTF8.GetString(raw)},\"sha256\":\"{StateEnvelope.Hash(raw)}\"}}";
        Assert.Throws<StateIntegrityException>(() => StateEnvelope.Open<PendingCreate>(Encoding.UTF8.GetBytes(text), "s", StateValidation.Check, out _));
    }

    [Fact]
    public void LegacyV1RecordIsImportedOnceAndRewrittenAsV2()
    {
        var fs = new MemoryStateFileSystem();
        var area = new SecureStateDirectory(fs, TestState.Root());
        var changed = 0;
        area.Write(PendingCreateStateStore.FileName, JsonSerializer.SerializeToUtf8Bytes(SampleCreate(), StateEnvelope.Strict));
        var store = new PendingCreateStateStore(area, () => changed++);
        var loaded = store.Load();
        Assert.Equal(SampleCreate().Stage, loaded!.Stage);
        var rewritten = Envelope(area.Read(PendingCreateStateStore.FileName)!);
        Assert.Equal(PendingCreateStateStore.Schema, (string)rewritten["schema"]!);
        Assert.Equal(1, changed);
        Assert.NotNull(store.Load());
        Assert.Equal(1, changed); // already v2: not rewritten again
    }

    [Fact]
    public void LegacyV1RecordStillPassesFieldChecks()
    {
        var area = TestState.Area();
        area.Write(PendingCreateStateStore.FileName, JsonSerializer.SerializeToUtf8Bytes(SampleCreate("Bogus"), StateEnvelope.Strict));
        Assert.Throws<StateIntegrityException>(() => new PendingCreateStateStore(area).Load());
    }

    [Fact]
    public void StoresRoundTripAllRecordKindsAndNotify()
    {
        var area = TestState.Area();
        var changes = 0;
        var create = new PendingCreateStateStore(area, () => changes++);
        var recovery = new PendingRecoveryStateStore(area, () => changes++);
        var merge = new PendingMergeStateStore(area, () => changes++);
        create.Save(SampleCreate()); recovery.Save(SampleRecovery()); merge.Save(SampleMerge());
        Assert.Equal(SampleCreate().Stage, create.Load()!.Stage);
        Assert.Equal(SampleRecovery().Plan.ImageSha256, recovery.Load()!.Plan.ImageSha256);
        Assert.Equal(SampleMerge().Moves, merge.Load()!.Moves);
        create.Clear(); recovery.Clear(); merge.Clear();
        Assert.Null(create.Load()); Assert.Null(recovery.Load()); Assert.Null(merge.Load());
        Assert.Equal(6, changes);
    }

    [Fact]
    public void ThrowingNotificationNeverBlocksSave()
    {
        var area = TestState.Area();
        var store = new PendingCreateStateStore(area, () => throw new IOException("status folder unavailable"));
        store.Save(SampleCreate());
        Assert.NotNull(store.Load());
    }

    [Fact]
    public void InvalidRecordIsNeverWritten()
    {
        var area = TestState.Area();
        var store = new PendingCreateStateStore(area);
        Assert.Throws<StateIntegrityException>(() => store.Save(SampleCreate("Unknown")));
        Assert.Null(area.Read(PendingCreateStateStore.FileName));
    }

    [Fact]
    public void RecordOfAnotherKindIsRejectedBySchema()
    {
        var area = TestState.Area();
        area.Write(PendingMergeStateStore.FileName, StateEnvelope.Seal(PendingCreateStateStore.Schema, SampleCreate()));
        var error = Assert.Throws<StateIntegrityException>(() => new PendingMergeStateStore(area).Load());
        Assert.Equal("紀錄種類不符", error.Problem);
        Assert.Contains("已停止執行", error.Message);
    }

    public static IEnumerable<object[]> BadCreates()
    {
        var p = SampleCreate();
        yield return [p with { Stage = "Done" }];
        yield return [p with { Request = p.Request with { Kind = Operation.Expand } }];
        yield return [p with { Request = p.Request with { Bytes = 10 * G + 1 } }];
        yield return [p with { Request = p.Request with { Bytes = 0 } }];
        yield return [p with { Request = p.Request with { SourcePartition = 0 } }];
        yield return [p with { Request = p.Request with { DiskNumber = -1 } }];
        yield return [p with { Request = p.Request with { Letter = '1' } }];
        yield return [p with { OriginalSize = 10 * G }];
        yield return [p with { CreatedPartition = 0 }];
        yield return [p with { DiskIdentity = " " }];
        yield return [p with { DiskIdentity = "disk\n0" }];
        yield return [p with { SourceLetter = 'z' }];
        yield return [p with { ExistingOffsets = [G, G] }];
        yield return [p with { ExistingOffsets = Enumerable.Range(0, 257).Select(x => (ulong)x * M).ToArray() }];
    }

    [Theory, MemberData(nameof(BadCreates))]
    public void CreateRecordRangeChecks(PendingCreate pending) => Assert.NotNull(StateValidation.Check(pending));

    public static IEnumerable<object[]> BadRecoveries()
    {
        var p = SampleRecovery();
        yield return [p with { Stage = "Moving" }];
        yield return [p with { Plan = p.Plan with { ImageSha256 = "xyz" } }];
        yield return [p with { Plan = p.Plan with { RecoveryOffset = 101 * G + 1 } }];
        yield return [p with { Plan = p.Plan with { Request = p.Plan.Request with { RebuildRecovery = false } } }];
        yield return [p with { Plan = p.Plan with { RecoveryPartition = 0 } }];
        yield return [p with { Plan = p.Plan with { DiskIdentity = "" } }];
        yield return [p with { CreatedPartition = -3 }];
        yield return [p with { Failure = new string('x', 5000) }];
    }

    [Theory, MemberData(nameof(BadRecoveries))]
    public void RecoveryRecordRangeChecks(PendingRecovery pending) => Assert.NotNull(StateValidation.Check(pending));

    public static IEnumerable<object[]> BadMerges()
    {
        var p = SampleMerge();
        yield return [p with { DiskId = Guid.Empty }];
        yield return [p with { StepIndex = -1 }];
        yield return [p with { StepIndex = p.Plan.Steps.Count + 1 }];
        yield return [p with { FailureCode = "OTHER" }];
        yield return [p with { RecoveryImageSha256 = "0" }];
        yield return [p with { Moves = [p.Moves[0] with { Id = Guid.Empty }] }];
        yield return [p with { Moves = [p.Moves[0] with { Name = new string('n', 37) }] }];
        yield return [p with { Plan = p.Plan with { Steps = [] } }];
        yield return [p with { Plan = p.Plan with { Steps = [p.Plan.Steps[0] with { DestinationOffset = p.Plan.Steps[0].SourceOffset }] } }];
    }

    [Theory, MemberData(nameof(BadMerges))]
    public void MergeRecordRangeChecks(PendingMerge pending) => Assert.NotNull(StateValidation.Check(pending));

    public static IEnumerable<object[]> BadJournals()
    {
        var j = SampleJournal();
        yield return [j with { Destination = j.Source }];
        yield return [j with { Size = 0 }];
        yield return [j with { ChunkBytes = 4096 }];
        yield return [j with { ChunkBytes = 128 * (int)M }];
        yield return [j with { Completed = [.. j.Completed, .. j.Completed, .. j.Completed] }];
        yield return [j with { Completed = [j.Completed[0] with { Sha256 = "" }] }];
        yield return [j with { Staged = j.Completed[0] with { Length = 0 } }];
        yield return [j with { DiskIdentity = "" }];
    }

    [Theory, MemberData(nameof(BadJournals))]
    public void JournalRangeChecks(MoveJournal journal) => Assert.NotNull(StateValidation.Check(journal));

    [Fact]
    public void SampleRecordsAreValid()
    {
        Assert.Null(StateValidation.Check(SampleCreate()));
        Assert.Null(StateValidation.Check(SampleRecovery()));
        Assert.Null(StateValidation.Check(SampleMerge()));
        Assert.Null(StateValidation.Check(SampleJournal()));
        foreach (var code in StateValidation.FailureCodes)
            Assert.Null(StateValidation.Check(SampleMerge() with { FailureCode = code }));
    }
}
