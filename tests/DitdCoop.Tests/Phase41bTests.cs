using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DitdCoop.Core;
using DitdCoop.Protocol;

namespace DitdCoop.Tests;

public class Phase41bProtocolTests
{
    [Fact]
    public void Version_Is040ProtocolAnd042Coop()
    {
        Assert.Equal("0.4.0", ProtocolVersions.ProtocolVersion);
        Assert.Equal("0.5.1", ProtocolVersions.CoopVersion);
    }

    [Fact]
    public void BoardSlotSyncDto_RoundTrip()
    {
        var slot = new BoardSlotSyncDto(2, -1, true, false, true, "abc", "Attack", 3, 4, 6, new List<string> { "perm:Pierce", "temp:Flash" }, 1);
        BoardSlotSyncDto decoded = EnvelopeCodec.DecodePayload<BoardSlotSyncDto>(EnvelopeCodec.EncodePayload(slot));
        Assert.Equal(2, decoded.X);
        Assert.Equal(-1, decoded.Y);
        Assert.True(decoded.Active);
        Assert.False(decoded.Locked);
        Assert.True(decoded.Occupied);
        Assert.Equal("abc", decoded.CompressedDice);
        Assert.Equal("Attack", decoded.DiceType);
        Assert.Equal(3, decoded.FaceIndex);
        Assert.Equal(4, decoded.FaceValue);
        Assert.Equal(6, decoded.EffectiveValue);
        Assert.Equal(2, decoded.Properties!.Count);
        Assert.Equal(1, decoded.FromPlayerId);
    }

    [Fact]
    public void HandDiceSyncDto_RoundTrip()
    {
        var die = new HandDiceSyncDto(1, "xyz", "Block", 2, 5, 1, new List<string> { "perm:Heavy" });
        HandDiceSyncDto decoded = EnvelopeCodec.DecodePayload<HandDiceSyncDto>(EnvelopeCodec.EncodePayload(die));
        Assert.Equal(1, decoded.HandIndex);
        Assert.Equal("xyz", decoded.CompressedDice);
        Assert.Equal("Block", decoded.DiceType);
        Assert.Equal(2, decoded.FaceIndex);
        Assert.Equal(5, decoded.FaceValue);
        Assert.Equal(1, decoded.EnergyCost);
        Assert.Equal("perm:Heavy", decoded.Properties![0]);
    }

    [Fact]
    public void TeammateStatus_WithBoardAndHand_RoundTrip()
    {
        var status = new TeammateStatusMessage(
            2, 14, 20, 3, 2, 4, 1, false, true,
            new List<BoardSlotSyncDto> { new(0, 0, true, false, true, "c1", "Attack", 0, 3, 3, null, 0, 0.25f, 0.75f, true, 0.12f, 0.14f) },
            new List<HandDiceSyncDto> { new(0, "h1", "Block", 1, 2, 1) },
            "LisverBoard", 0.28f, 0.46f);
        TeammateStatusMessage decoded = EnvelopeCodec.DecodePayload<TeammateStatusMessage>(EnvelopeCodec.EncodePayload(status));
        Assert.Equal(14, decoded.Hp);
        Assert.Single(decoded.BoardSlots!);
        Assert.Single(decoded.HandDice!);
        Assert.Equal("c1", decoded.BoardSlots![0].CompressedDice);
        Assert.Equal("h1", decoded.HandDice![0].CompressedDice);
        Assert.True(decoded.BoardSlots![0].HasVisualPos);
        Assert.Equal(0.25f, decoded.BoardSlots![0].VisualX);
        Assert.Equal(0.75f, decoded.BoardSlots![0].VisualY);
        Assert.Equal("LisverBoard", decoded.BoardVisualName);
        Assert.Equal(0.12f, decoded.BoardSlots![0].VisualWidth);
        Assert.Equal(0.14f, decoded.BoardSlots![0].VisualHeight);
        Assert.Equal(0.28f, decoded.BoardViewportWidth);
        Assert.Equal(0.46f, decoded.BoardViewportHeight);
    }

    [Fact]
    public void TeammateStatus_LegacyJsonWithoutSnapshots_DecodesNull()
    {
        const string legacy = "{\"PlayerId\":2,\"Hp\":12,\"MaxHp\":20,\"Block\":0,\"Energy\":3,\"HandCount\":4,\"BoardCount\":0,\"IsDowned\":false,\"IsReady\":false}";
        TeammateStatusMessage decoded = EnvelopeCodec.DecodePayload<TeammateStatusMessage>(legacy);
        Assert.Equal(12, decoded.Hp);
        Assert.Null(decoded.BoardSlots);
        Assert.Null(decoded.HandDice);
    }

    [Fact]
    public async Task Session_PreservesBoardSnapshotsAcrossHealthOnlyUpdates()
    {
        var transports = new InMemoryTransportPair();
        var host = new CoopSession(transports.HostEnd, true, "Host");
        var client = new CoopSession(transports.ClientEnd, false, "Client");
        await host.StartAsync();
        await client.StartAsync();
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        host.RequestStartRun(424242);
        host.HostInitializeBattle(7, 1, new[] { new BaseEnemyInit(0, "Fly", 8) });
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }

        host.PublishLocalStatus(new TeammateStatusMessage(
            1, 18, 20, 0, 3, 4, 0, false, false,
            new List<BoardSlotSyncDto> { new(1, 1, true, false, true, "slotdice", "Attack", 0, 3, 3) },
            new List<HandDiceSyncDto> { new(0, "hd", "Heal", 0, 2, 1) }));
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        Assert.Equal("slotdice", client.Teammates[1].BoardSlots![0].CompressedDice);

        // 纯血量状态不携带快照，接收端必须保留已有棋盘/手牌透视数据
        host.PublishLocalStatus(new TeammateStatusMessage(1, 16, 20, 0, 3, 4, 0, false, false));
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        Assert.Equal(16, client.Teammates[1].Hp);
        Assert.Single(client.Teammates[1].BoardSlots!);
        Assert.Single(client.Teammates[1].HandDice!);
        Assert.Equal("hd", client.Teammates[1].HandDice![0].CompressedDice);

        host.RegisterPlayerHealth(1, 15, 20);
        Assert.Equal(15, host.Teammates[1].Hp);
        Assert.Single(host.Teammates[1].BoardSlots!);
    }
}

public class Phase41bHudStringsTests
{
    [Fact]
    public void PartyLabel_ChineseAvoidsMissingGlyph()
    {
        Assert.Equal("队友", CoopHudStrings.PartyLabel(CoopHudLanguage.ZhCN));
        Assert.Equal("Party", CoopHudStrings.PartyLabel(CoopHudLanguage.EnUS));
        Assert.False(CoopHudStrings.GetAllChineseSampleChars().Contains('伍'));
    }

    [Fact]
    public void SampleChars_ContainBoardAndDiagStrings()
    {
        HashSet<char> chars = CoopHudStrings.GetAllChineseSampleChars();
        Assert.True(chars.Count >= 100, $"sample chars too small: {chars.Count}");
        foreach (char ch in "棋盘查看只读返回手牌精准赠骰日志快照导出队友")
            Assert.Contains(ch, chars);
    }

    [Fact]
    public void TeammateBoardStrings_LocalizeAndFormat()
    {
        Assert.Equal("[棋盘]", CoopHudStrings.BoardButton(CoopHudLanguage.ZhCN));
        Assert.Equal("[Board]", CoopHudStrings.BoardButton(CoopHudLanguage.EnUS));
        Assert.True(CoopHudStrings.TeammateBoardTitle(1, "Cinder", CoopHudLanguage.ZhCN).Contains("棋盘"));
        Assert.False(CoopHudStrings.TeammateBoardTitle(1, "Cinder", CoopHudLanguage.ZhCN).Contains("只读"));
        Assert.True(CoopHudStrings.TeammateBoardTitle(1, "Cinder", CoopHudLanguage.EnUS).Contains("Board"));
        Assert.False(CoopHudStrings.TeammateBoardTitle(1, "Cinder", CoopHudLanguage.EnUS).Contains("Read-only"));
        Assert.True(CoopHudStrings.TeammateBoardBackShort(CoopHudLanguage.ZhCN).Contains("[返回]"));
        Assert.Equal("[Back]", CoopHudStrings.TeammateBoardBackShort(CoopHudLanguage.EnUS));
        Assert.True(CoopHudStrings.GiftToSlotToast("Attack", 4, 2, 2, 1, CoopHudLanguage.ZhCN).Contains("(2,1)"));
        Assert.True(CoopHudStrings.GiftToSlotToast("Attack", 4, 2, 2, 1, CoopHudLanguage.EnUS).Contains("P2"));
        Assert.True(CoopHudStrings.DumpSnapshotButton(CoopHudLanguage.ZhCN).Contains("导出"));
        Assert.True(CoopHudStrings.DumpSnapshotButton(CoopHudLanguage.EnUS).Contains("Dump"));
    }
}

public class Phase41bDiagnosticsTests
{
    [Fact]
    public void RingBuffer_EvictsOldestAtCapacity()
    {
        var ring = new CoopDiagnosticsRingBuffer(3);
        for (int i = 0; i < 5; i++)
            ring.Add(new CoopDiagEvent(i, "gift", "ev" + i, "host", 1, 2, i, "{}"));
        List<CoopDiagEvent> list = ring.Snapshot();
        Assert.Equal(3, list.Count);
        Assert.Equal(2, list[0].TsMs);
        Assert.Equal(4, list[2].TsMs);
    }

    [Fact]
    public void DefaultRingCapacity_Is120()
    {
        var ring = new CoopDiagnosticsRingBuffer();
        Assert.Equal(120, ring.Capacity);
        for (int i = 0; i < 150; i++)
            ring.Add(new CoopDiagEvent(i, "ui", "e", "client", 0, 0, 0, "{}"));
        Assert.Equal(120, ring.Count);
        Assert.Equal(30, ring.Snapshot()[0].TsMs);
    }

    [Fact]
    public void FormatLine_ContainsRequiredCompactFields()
    {
        var ev = new CoopDiagEvent(12345, "gift", "sent", "host", 7, 2, 9, "{\"gift_id\":\"g1\"}");
        string line = CoopDiagnosticsFormat.FormatLine(ev);
        Assert.False(line.Contains("\n"));
        foreach (string key in new[] { "\"ts_ms\":12345", "\"cat\":\"gift\"", "\"ev\":\"sent\"", "\"role\":\"host\"", "\"battle_id\":7", "\"turn\":2", "\"rev\":9", "\"gift_id\":\"g1\"" })
            Assert.True(line.Contains(key), $"missing {key} in {line}");
    }

    [Fact]
    public void FilePolicy_RotateOnStart_KeepsLatestThreeFiles()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "diag_rot_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "DitdCoop_Diagnostics.jsonl");
            for (int i = 0; i < 5; i++)
            {
                File.WriteAllText(path, "run-" + i);
                CoopDiagnosticsFilePolicy.RotateOnStart(path, 3);
            }
            Assert.False(File.Exists(path));
            Assert.True(File.Exists(path + ".1"));
            Assert.True(File.Exists(path + ".2"));
            Assert.False(File.Exists(path + ".3"));
            Assert.Equal("run-4", File.ReadAllText(path + ".1"));
            Assert.Equal("run-3", File.ReadAllText(path + ".2"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void FilePolicy_AppendLine_RollsWhenExceedingMaxBytes()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "diag_app_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "DitdCoop_Diagnostics.jsonl");
            string line = new string('x', 80);
            Assert.True(CoopDiagnosticsFilePolicy.AppendLine(path, line, maxBytes: 200, keep: 3));
            Assert.True(CoopDiagnosticsFilePolicy.AppendLine(path, line, maxBytes: 200, keep: 3));
            Assert.True(CoopDiagnosticsFilePolicy.AppendLine(path, line, maxBytes: 200, keep: 3));
            // 第三次追加前 164 字节 + 81 > 200，触发滚动
            Assert.True(File.Exists(path + ".1"));
            Assert.True(new FileInfo(path).Length <= 200);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
