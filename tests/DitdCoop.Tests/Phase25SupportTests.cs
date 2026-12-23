using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DitdCoop.Core;
using DitdCoop.Protocol;

namespace DitdCoop.Tests;

public class Phase25ProtocolTests
{
    [Fact]
    public void Phase25Messages_RoundTripThroughJson()
    {
        var place = new GiftDicePlaceMessage(
            "gift-1",
            7,
            2,
            1,
            2,
            "compressed-dice",
            3,
            "Basic",
            6,
            2,
            4,
            5);
        GiftDicePlaceMessage decodedPlace =
            EnvelopeCodec.DecodePayload<GiftDicePlaceMessage>(EnvelopeCodec.EncodePayload(place));
        Assert.Equal(place, decodedPlace);

        var ack = new GiftDiceAckMessage("gift-1", 7, 2, 1, 2, 4, 5);
        GiftDiceAckMessage decodedAck =
            EnvelopeCodec.DecodePayload<GiftDiceAckMessage>(EnvelopeCodec.EncodePayload(ack));
        Assert.Equal(ack, decodedAck);

        var reject = new GiftDiceRejectMessage("gift-1", 7, 2, 1, 2, "receiver_downed");
        GiftDiceRejectMessage decodedReject =
            EnvelopeCodec.DecodePayload<GiftDiceRejectMessage>(EnvelopeCodec.EncodePayload(reject));
        Assert.Equal(reject, decodedReject);

        var support = new SupportPotionUseMessage(
            "support-1",
            7,
            2,
            1,
            2,
            "Thorns Potion",
            new List<SupportEffectDto>
            {
                new(SupportEffectKind.Block, 5),
                new(SupportEffectKind.Heal, 3),
                new(SupportEffectKind.HealFull, 0),
                new(SupportEffectKind.Energy, 2),
                new(SupportEffectKind.DrawDice, 1),
                new(SupportEffectKind.AddPlayerModifier, 2, 7),
            });
        SupportPotionUseMessage decodedSupport =
            EnvelopeCodec.DecodePayload<SupportPotionUseMessage>(EnvelopeCodec.EncodePayload(support));
        Assert.Equal(support.SupportId, decodedSupport.SupportId);
        Assert.Equal(support.BattleId, decodedSupport.BattleId);
        Assert.Equal(support.TurnNumber, decodedSupport.TurnNumber);
        Assert.Equal(support.FromPlayerId, decodedSupport.FromPlayerId);
        Assert.Equal(support.ToPlayerId, decodedSupport.ToPlayerId);
        Assert.Equal(support.PotionTitle, decodedSupport.PotionTitle);
        Assert.Equal(6, decodedSupport.Effects.Count);
        Assert.Equal(SupportEffectKind.AddPlayerModifier, decodedSupport.Effects[5].Kind);
        Assert.Equal(2, decodedSupport.Effects[5].Amount);
        Assert.Equal(7, decodedSupport.Effects[5].ModifierType);

        var supportAck = new SupportPotionAckMessage("support-1", 7, 2, 1, 2);
        SupportPotionAckMessage decodedSupportAck =
            EnvelopeCodec.DecodePayload<SupportPotionAckMessage>(EnvelopeCodec.EncodePayload(supportAck));
        Assert.Equal(supportAck, decodedSupportAck);

        var supportReject = new SupportPotionRejectMessage("support-2", 7, 2, 1, 2, "invalid_effects");
        SupportPotionRejectMessage decodedSupportReject =
            EnvelopeCodec.DecodePayload<SupportPotionRejectMessage>(EnvelopeCodec.EncodePayload(supportReject));
        Assert.Equal(supportReject, decodedSupportReject);

        // 新增协议消息后必须升级版本，避免旧端静默丢弃新消息
        Assert.Equal("0.4.0", ProtocolVersions.ProtocolVersion);
        Assert.Equal("0.5.3", ProtocolVersions.CoopVersion);

        // 赠骰属性快照随消息往返，保证接收端重建 ActiveDice 时词条不丢失
        var withProps = place with { Properties = new List<string> { "perm:Heavy", "temp:Grow" } };
        GiftDicePlaceMessage decodedProps =
            EnvelopeCodec.DecodePayload<GiftDicePlaceMessage>(EnvelopeCodec.EncodePayload(withProps));
        Assert.NotNull(decodedProps.Properties);
        Assert.Equal(2, decodedProps.Properties!.Count);
        Assert.Equal("perm:Heavy", decodedProps.Properties[0]);
        Assert.Equal("temp:Grow", decodedProps.Properties[1]);
    }
}

public class Phase25SupportManagerTests
{
    private static GiftDicePlaceMessage Place(
        string giftId = "gift-1",
        int from = 1,
        int to = 2,
        string compressed = "dice",
        int energyCost = 1,
        int preferredX = -1,
        int preferredY = -1,
        int battleId = 7,
        int turnNumber = 1) =>
        new(giftId, battleId, turnNumber, from, to, compressed, 0, "Basic", 6, energyCost, preferredX, preferredY);

    [Fact]
    public void GiftLifecycle_RegisterAckAndReject_IsStrictlyIdempotent()
    {
        var manager = new CoopSupportManager();

        Assert.True(manager.TryRegisterGiftPlace(Place(preferredX: 2, preferredY: 3), out GiftDiceRecord? pending));
        Assert.NotNull(pending);
        Assert.Equal(GiftDiceStatus.Pending, pending!.Status);
        Assert.Equal(2, pending.SlotX);
        Assert.Equal(3, pending.SlotY);

        // 同一 GiftId 重复登记必须失败，防止复制骰子
        Assert.False(manager.TryRegisterGiftPlace(Place(), out _));

        var ack = new GiftDiceAckMessage("gift-1", 7, 1, 1, 2, 4, 5);
        Assert.True(manager.TryMarkGiftPlaced(ack, out GiftDiceRecord? placed));
        Assert.NotNull(placed);
        Assert.Equal(GiftDiceStatus.Placed, placed!.Status);
        Assert.Equal(4, placed.SlotX);
        Assert.Equal(5, placed.SlotY);
        Assert.False(manager.TryMarkGiftPlaced(ack, out _));

        // 骰子属性快照登记后在 Placed 记录中保持完整
        GiftDicePlaceMessage withProps = Place(giftId: "gift-props") with
        {
            Properties = new List<string> { "perm:Heavy" },
        };
        Assert.True(manager.TryRegisterGiftPlace(withProps, out GiftDiceRecord? propsRecord));
        Assert.NotNull(propsRecord!.Properties);
        Assert.Equal("perm:Heavy", propsRecord.Properties![0]);
        Assert.True(manager.TryMarkGiftPlaced(
            new GiftDiceAckMessage("gift-props", 7, 1, 1, 2, 1, 1), out GiftDiceRecord? propsPlaced));
        Assert.NotNull(propsPlaced!.Properties);
        Assert.Equal("perm:Heavy", propsPlaced.Properties![0]);
        Assert.True(manager.TryRejectGift(
            new GiftDiceRejectMessage("gift-props", 7, 1, 1, 2, "test_cleanup"), out _));

        var reject = new GiftDiceRejectMessage("gift-1", 7, 1, 1, 2, "overwritten_by_receiver");
        Assert.True(manager.TryRejectGift(reject, out GiftDiceRecord? rejected));
        Assert.NotNull(rejected);
        Assert.Equal(GiftDiceStatus.Rejected, rejected!.Status);

        // 第二次 Reject 必须失败，杜绝重复退还手牌与能量
        Assert.False(manager.TryRejectGift(reject, out _));
        Assert.False(manager.TryMarkGiftPlaced(ack, out _));

        Assert.True(manager.TryGetGift("gift-1", out GiftDiceRecord? queried));
        Assert.Equal(GiftDiceStatus.Rejected, queried!.Status);
        Assert.Equal(0, manager.GetActiveGifts(7, 1).Count);
    }

    [Fact]
    public void GiftValidation_RejectsSelfGiftEmptyDiceAndNegativeCost()
    {
        var manager = new CoopSupportManager();

        Assert.False(manager.TryRegisterGiftPlace(Place(from: 1, to: 1), out _));
        Assert.False(manager.TryRegisterGiftPlace(Place(compressed: "   "), out _));
        Assert.False(manager.TryRegisterGiftPlace(Place(energyCost: -1), out _));
        Assert.False(manager.TryRegisterGiftPlace(Place(giftId: " "), out _));
        Assert.False(manager.TryRegisterGiftPlace(Place(from: 0), out _));
        Assert.False(manager.TryRegisterGiftPlace(Place(to: 0), out _));
        Assert.Equal(0, manager.GetActiveGifts(7, 1).Count);
    }

    [Fact]
    public void SupportPotionId_IsValidatedAndDeduplicated()
    {
        var manager = new CoopSupportManager();

        Assert.False(manager.TryRecordSupportPotion(string.Empty));
        Assert.False(manager.TryRecordSupportPotion("   "));
        Assert.True(manager.TryRecordSupportPotion("support-1"));
        Assert.False(manager.TryRecordSupportPotion("support-1"));
        Assert.True(manager.TryRecordSupportPotion("support-2"));

        manager.ClearBattleState();
        // 清空战斗状态后相同编号可重新使用，避免跨战斗误判重复
        Assert.True(manager.TryRecordSupportPotion("support-1"));
    }

    [Fact]
    public void ClearTurnGifts_RemovesCompletedTurns_AndKeepsFutureTurns()
    {
        var manager = new CoopSupportManager();
        Assert.True(manager.TryRegisterGiftPlace(Place(giftId: "g1", battleId: 7, turnNumber: 1), out _));
        Assert.True(manager.TryRegisterGiftPlace(Place(giftId: "g2", battleId: 7, turnNumber: 2), out _));
        Assert.True(manager.TryRegisterGiftPlace(Place(giftId: "g3", battleId: 8, turnNumber: 1), out _));

        manager.ClearTurnGifts(7, 1);

        Assert.False(manager.TryGetGift("g1", out _));
        Assert.True(manager.TryGetGift("g2", out _));
        Assert.True(manager.TryGetGift("g3", out _));
        Assert.Equal(1, manager.GetActiveGifts(7, 2).Count);
        Assert.Equal(1, manager.GetActiveGifts(8, 1).Count);
    }
}

public class Phase25SessionSimulationTests
{
    private sealed class SimPair
    {
        public InMemoryTransportPair Transports { get; } = new();
        public CoopSession Host { get; }
        public CoopSession Client { get; }

        public List<GiftDicePlaceMessage> HostPlaces { get; } = new();
        public List<GiftDicePlaceMessage> ClientPlaces { get; } = new();
        public List<GiftDiceAckMessage> HostAcks { get; } = new();
        public List<GiftDiceAckMessage> ClientAcks { get; } = new();
        public List<GiftDiceRejectMessage> HostRejects { get; } = new();
        public List<GiftDiceRejectMessage> ClientRejects { get; } = new();
        public List<SupportPotionUseMessage> HostSupports { get; } = new();
        public List<SupportPotionUseMessage> ClientSupports { get; } = new();
        public List<SupportPotionAckMessage> HostSupportAcks { get; } = new();
        public List<SupportPotionAckMessage> ClientSupportAcks { get; } = new();
        public List<SupportPotionRejectMessage> HostSupportRejects { get; } = new();
        public List<SupportPotionRejectMessage> ClientSupportRejects { get; } = new();
        public List<TurnBarrierReleaseMessage> HostTurnReleases { get; } = new();
        public List<TurnBarrierReleaseMessage> ClientTurnReleases { get; } = new();

        public SimPair()
        {
            Host = new CoopSession(Transports.HostEnd, isHost: true, "HostPlayer");
            Client = new CoopSession(Transports.ClientEnd, isHost: false, "ClientPlayer");

            Host.GiftDicePlaceReceived += HostPlaces.Add;
            Client.GiftDicePlaceReceived += ClientPlaces.Add;
            Host.GiftDiceAckReceived += HostAcks.Add;
            Client.GiftDiceAckReceived += ClientAcks.Add;
            Host.GiftDiceRejectReceived += HostRejects.Add;
            Client.GiftDiceRejectReceived += ClientRejects.Add;
            Host.SupportPotionReceived += HostSupports.Add;
            Client.SupportPotionReceived += ClientSupports.Add;
            Host.SupportPotionAckReceived += HostSupportAcks.Add;
            Client.SupportPotionAckReceived += ClientSupportAcks.Add;
            Host.SupportPotionRejectReceived += HostSupportRejects.Add;
            Client.SupportPotionRejectReceived += ClientSupportRejects.Add;
            Host.TurnResolutionReleased += HostTurnReleases.Add;
            Client.TurnResolutionReleased += ClientTurnReleases.Add;
        }

        public async Task SetupBattleAsync()
        {
            await Host.StartAsync();
            await Client.StartAsync();
            Pump();
            Host.RequestStartRun(424242);
            Pump();
            Host.HostInitializeBattle(7, 1, new[] { new BaseEnemyInit(0, "Fly", 8) });
            Pump();
        }

        public void Pump()
        {
            for (int i = 0; i < 8; i++)
            {
                Host.Tick();
                Client.Tick();
            }
        }
    }

    private static List<SupportEffectDto> MixedEffects() => new()
    {
        new SupportEffectDto(SupportEffectKind.Block, 5),
        new SupportEffectDto(SupportEffectKind.Heal, 3),
        new SupportEffectDto(SupportEffectKind.Energy, 2),
        new SupportEffectDto(SupportEffectKind.AddPlayerModifier, 2, 7),
    };

    [Fact]
    public async Task HostGiftToClient_ClientAck_HostReceivesAckAndRecordIsPlaced()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        string giftId = pair.Host.SendGiftDice(2, "compressed-dice", 1, "Basic", 5, 2, 1, 3);
        pair.Pump();

        Assert.Equal(1, pair.ClientPlaces.Count);
        Assert.Equal(giftId, pair.ClientPlaces[0].GiftId);
        Assert.Equal(1, pair.ClientPlaces[0].FromPlayerId);
        Assert.Equal(2, pair.ClientPlaces[0].ToPlayerId);
        Assert.Equal(1, pair.Host.ActiveGifts.Count);

        pair.Client.AckGiftDice(giftId, 7, 1, 1, 2, 4);
        pair.Pump();

        Assert.Equal(1, pair.HostAcks.Count);
        Assert.Equal(giftId, pair.HostAcks[0].GiftId);
        Assert.Equal(2, pair.HostAcks[0].ActualSlotX);
        Assert.Equal(4, pair.HostAcks[0].ActualSlotY);
        Assert.Equal(1, pair.Host.ActiveGifts.Count);
        Assert.Equal(GiftDiceStatus.Placed, pair.Host.ActiveGifts[0].Status);
        Assert.Equal(2, pair.Host.ActiveGifts[0].SlotX);
        Assert.Equal(4, pair.Host.ActiveGifts[0].SlotY);
    }

    [Fact]
    public async Task ClientGiftToHost_HostReject_ClientNotifiedOnceAndDuplicateRejectIgnored()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        string giftId = pair.Client.SendGiftDice(1, "compressed-dice", 0, "Basic", 6, 1);
        pair.Pump();
        Assert.Equal(1, pair.HostPlaces.Count);
        Assert.Equal(2, pair.HostPlaces[0].FromPlayerId);
        Assert.Equal(1, pair.HostPlaces[0].ToPlayerId);

        pair.Host.RejectGiftDice(giftId, 7, 1, 2, string.Empty);
        pair.Pump();

        Assert.Equal(1, pair.ClientRejects.Count);
        Assert.Equal(giftId, pair.ClientRejects[0].GiftId);
        Assert.Equal("rejected_by_receiver", pair.ClientRejects[0].Reason);
        Assert.Equal(0, pair.Host.ActiveGifts.Count);

        // Host 重复 Reject 与直接重复下发均不得二次触发客户端事件
        pair.Host.RejectGiftDice(giftId, 7, 1, 2, "rejected_by_receiver");
        await SendRawAsync(
            pair.Transports,
            fromHost: true,
            MessageTypes.GiftDiceReject,
            new GiftDiceRejectMessage(giftId, 7, 1, 2, 1, "rejected_by_receiver"));
        await SendRawAsync(
            pair.Transports,
            fromHost: true,
            MessageTypes.GiftDiceReject,
            new GiftDiceRejectMessage(giftId, 7, 1, 2, 1, "rejected_by_receiver"));
        pair.Pump();

        Assert.Equal(1, pair.ClientRejects.Count);
    }

    [Fact]
    public async Task RejectGift_CancelsSenderReady_PreventingPrematureBarrierRelease()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        string giftId = pair.Client.SendGiftDice(1, "compressed-dice", 0, "Basic", 6, 1);
        pair.Client.SetTurnReady(7, 1, true);
        pair.Pump();

        Assert.Equal(1, pair.HostPlaces.Count);
        Assert.Equal(0, pair.HostTurnReleases.Count);

        pair.Host.RejectGiftDice(giftId, 7, 1, 2, "overwritten_by_receiver");
        pair.Pump();
        Assert.Equal(1, pair.ClientRejects.Count);
        Assert.Equal("overwritten_by_receiver", pair.ClientRejects[0].Reason);

        // 退回后 Host 单方 Ready 不得直接放行，必须等 Client 重新 Ready
        pair.Host.SetTurnReady(7, 1, true);
        pair.Pump();
        Assert.Equal(0, pair.HostTurnReleases.Count);
        Assert.Equal(0, pair.ClientTurnReleases.Count);

        pair.Client.SetTurnReady(7, 1, true);
        pair.Pump();
        Assert.Equal(1, pair.HostTurnReleases.Count);
        Assert.Equal(1, pair.ClientTurnReleases.Count);
        Assert.Equal(TurnBarrierPhase.SelectReady, pair.HostTurnReleases[0].Phase);
    }

    [Fact]
    public async Task GiftToDownedTeammate_AutoRejectedWithReceiverDowned()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Client.ReportLocalPlayerDowned(7, 1);
        pair.Pump();

        string giftId = pair.Host.SendGiftDice(2, "compressed-dice", 0, "Basic", 6, 1);
        pair.Pump();

        Assert.Equal(1, pair.HostRejects.Count);
        Assert.Equal(giftId, pair.HostRejects[0].GiftId);
        Assert.Equal("receiver_downed", pair.HostRejects[0].Reason);
        Assert.Equal(0, pair.ClientPlaces.Count);
        Assert.Equal(0, pair.Host.ActiveGifts.Count);
    }

    [Fact]
    public async Task GiftAfterSelectReadyReleased_AutoRejectedWithInvalidState()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.SetTurnReady(7, 1, true);
        pair.Client.SetTurnReady(7, 1, true);
        pair.Pump();
        Assert.Equal(1, pair.HostTurnReleases.Count);

        string giftId = pair.Host.SendGiftDice(2, "compressed-dice", 0, "Basic", 6, 1);
        pair.Pump();

        Assert.Equal(1, pair.HostRejects.Count);
        Assert.Equal(giftId, pair.HostRejects[0].GiftId);
        Assert.Equal("invalid_state", pair.HostRejects[0].Reason);
        Assert.Equal(0, pair.ClientPlaces.Count);
        Assert.Equal(0, pair.Host.ActiveGifts.Count);
    }

    [Fact]
    public async Task SupportPotion_AppliesMixedEffects_IsIdempotent_AndRejectedForDownedTarget()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        string supportId = pair.Host.SendSupportPotion(2, "Thorns Potion", MixedEffects());
        pair.Pump();

        Assert.Equal(1, pair.ClientSupports.Count);
        SupportPotionUseMessage received = pair.ClientSupports[0];
        Assert.Equal(supportId, received.SupportId);
        Assert.Equal(1, received.FromPlayerId);
        Assert.Equal(2, received.ToPlayerId);
        Assert.Equal("Thorns Potion", received.PotionTitle);
        Assert.Equal(4, received.Effects.Count);
        Assert.Equal(SupportEffectKind.Block, received.Effects[0].Kind);
        Assert.Equal(5, received.Effects[0].Amount);
        Assert.Equal(SupportEffectKind.Heal, received.Effects[1].Kind);
        Assert.Equal(SupportEffectKind.Energy, received.Effects[2].Kind);
        Assert.Equal(SupportEffectKind.AddPlayerModifier, received.Effects[3].Kind);
        Assert.Equal(7, received.Effects[3].ModifierType);

        // 相同 SupportId 重复发送（本地调用与重复下发）都必须幂等忽略
        string duplicateId = pair.Host.SendSupportPotion(2, "Thorns Potion", MixedEffects(), supportId);
        pair.Pump();
        Assert.Equal(supportId, duplicateId);
        await SendRawAsync(
            pair.Transports,
            fromHost: true,
            MessageTypes.SupportPotionUse,
            new SupportPotionUseMessage(supportId, 7, 1, 1, 2, "Thorns Potion", MixedEffects()));
        pair.Pump();
        Assert.Equal(1, pair.ClientSupports.Count);

        // 倒地目标不接受药水支援
        pair.Client.ReportLocalPlayerDowned(7, 1);
        pair.Pump();
        pair.Host.SendSupportPotion(2, "Block Potion", new[] { new SupportEffectDto(SupportEffectKind.Block, 4) });
        pair.Pump();
        Assert.Equal(1, pair.ClientSupports.Count);
    }

    [Fact]
    public async Task LateRejectAfterSelectReadyReleased_IsIgnored()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        string giftId = pair.Host.SendGiftDice(2, "compressed-dice", 0, "Basic", 6, 1);
        pair.Pump();
        pair.Client.AckGiftDice(giftId, 7, 1, 1, 2, 4);
        pair.Pump();
        Assert.Equal(1, pair.HostAcks.Count);

        pair.Host.SetTurnReady(7, 1, true);
        pair.Client.SetTurnReady(7, 1, true);
        pair.Pump();
        Assert.Equal(1, pair.HostTurnReleases.Count);

        // 结算已放行后再退回：必须被 Host 忽略，不能返还手牌/能量
        pair.Client.RejectGiftDice(giftId, 7, 1, 1, "late_reject");
        pair.Pump();
        Assert.Equal(0, pair.HostRejects.Count);
        Assert.Equal(0, pair.ClientRejects.Count);
        Assert.True(pair.Host.TryGetActiveGift(giftId, out GiftDiceRecord? record));
        Assert.Equal(GiftDiceStatus.Placed, record!.Status);
    }

    [Fact]
    public async Task AckAndRejectWithWrongTurnOrBattle_AreIgnored()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        string giftId = pair.Host.SendGiftDice(2, "compressed-dice", 0, "Basic", 6, 1);
        pair.Pump();

        // 错回合 Ack 被忽略，记录仍为 Pending
        pair.Client.AckGiftDice(giftId, 7, 99, 1, 2, 4);
        pair.Pump();
        Assert.Equal(0, pair.HostAcks.Count);
        Assert.True(pair.Host.TryGetActiveGift(giftId, out GiftDiceRecord? pending));
        Assert.Equal(GiftDiceStatus.Pending, pending!.Status);

        // 错回合 Reject 被忽略，且不取消任何状态
        pair.Client.RejectGiftDice(giftId, 7, 99, 1, "wrong_turn");
        pair.Pump();
        Assert.Equal(0, pair.HostRejects.Count);
        Assert.Equal(0, pair.ClientRejects.Count);

        // 正确 Ack 仍然生效
        pair.Client.AckGiftDice(giftId, 7, 1, 1, 2, 4);
        pair.Pump();
        Assert.Equal(1, pair.HostAcks.Count);
    }

    [Fact]
    public async Task InvalidGiftFromClient_RepliesRejectOnce_AndDuplicatePlaceIsDeduped()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        // 非法赠骰（空骰数据）→ Host 回 Reject
        await SendRawAsync(
            pair.Transports,
            fromHost: false,
            MessageTypes.GiftDicePlace,
            new GiftDicePlaceMessage("bad-gift-1", 7, 1, 2, 1, "   ", 0, "Basic", 6, 1));
        await SendRawAsync(
            pair.Transports,
            fromHost: false,
            MessageTypes.GiftDicePlace,
            new GiftDicePlaceMessage("bad-gift-1", 7, 1, 2, 1, "   ", 0, "Basic", 6, 1));
        pair.Pump();

        Assert.Equal(1, pair.ClientRejects.Count);
        Assert.Equal("bad-gift-1", pair.ClientRejects[0].GiftId);
        Assert.Equal("invalid_gift", pair.ClientRejects[0].Reason);
        Assert.Equal(0, pair.HostPlaces.Count);

        // 正常赠骰重复下发到 Client 必须被 Client 去重
        string giftId = pair.Host.SendGiftDice(2, "compressed-dice", 0, "Basic", 6, 1);
        pair.Pump();
        Assert.Equal(1, pair.ClientPlaces.Count);
        await SendRawAsync(
            pair.Transports,
            fromHost: true,
            MessageTypes.GiftDicePlace,
            new GiftDicePlaceMessage(giftId, 7, 1, 1, 2, "compressed-dice", 0, "Basic", 6, 1));
        pair.Pump();
        Assert.Equal(1, pair.ClientPlaces.Count);
    }

    [Fact]
    public async Task DownedSender_GiftAndPotionAreRejected()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Client.ReportLocalPlayerDowned(7, 1);
        pair.Pump();

        await SendRawAsync(
            pair.Transports,
            fromHost: false,
            MessageTypes.GiftDicePlace,
            new GiftDicePlaceMessage("gift-downed-sender", 7, 1, 2, 1, "compressed-dice", 0, "Basic", 6, 1));
        await SendRawAsync(
            pair.Transports,
            fromHost: false,
            MessageTypes.SupportPotionUse,
            new SupportPotionUseMessage("support-downed-sender", 7, 1, 2, 1, "Block Potion",
                new List<SupportEffectDto> { new(SupportEffectKind.Block, 4) }));
        pair.Pump();

        Assert.Equal(1, pair.ClientRejects.Count);
        Assert.Equal("sender_invalid", pair.ClientRejects[0].Reason);
        Assert.Equal(1, pair.ClientSupportRejects.Count);
        Assert.Equal("sender_invalid", pair.ClientSupportRejects[0].Reason);
        Assert.Equal(0, pair.HostPlaces.Count);
        Assert.Equal(0, pair.HostSupports.Count);
    }

    [Fact]
    public async Task SupportPotion_EmitsAckToSender_AckAndRejectAreTurnChecked()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        string supportId = pair.Host.SendSupportPotion(2, "Thorns Potion", MixedEffects());
        pair.Pump();
        Assert.Equal(1, pair.HostSupportAcks.Count);
        Assert.Equal(supportId, pair.HostSupportAcks[0].SupportId);
        Assert.Equal(1, pair.ClientSupports.Count);
        Assert.Equal(0, pair.HostSupportRejects.Count);

        // Client 作为发送方时应收到 Ack；重复 SupportId 重发不产生第二个 Ack/Use
        string clientSupportId = pair.Client.SendSupportPotion(1, "Block Potion",
            new[] { new SupportEffectDto(SupportEffectKind.Block, 4) });
        pair.Pump();
        Assert.Equal(1, pair.ClientSupportAcks.Count);
        Assert.Equal(clientSupportId, pair.ClientSupportAcks[0].SupportId);
        Assert.Equal(1, pair.HostSupports.Count);

        await SendRawAsync(
            pair.Transports,
            fromHost: false,
            MessageTypes.SupportPotionUse,
            new SupportPotionUseMessage(clientSupportId, 7, 1, 2, 1, "Block Potion",
                new List<SupportEffectDto> { new(SupportEffectKind.Block, 4) }));
        pair.Pump();
        Assert.Equal(1, pair.HostSupports.Count);
        Assert.Equal(1, pair.ClientSupportAcks.Count);

        // 错回合的 Ack/Reject 必须被 Client 忽略
        await SendRawAsync(
            pair.Transports,
            fromHost: true,
            MessageTypes.SupportPotionAck,
            new SupportPotionAckMessage(clientSupportId, 7, 99, 2, 1));
        await SendRawAsync(
            pair.Transports,
            fromHost: true,
            MessageTypes.SupportPotionReject,
            new SupportPotionRejectMessage(clientSupportId, 7, 99, 2, 1, "invalid_effects"));
        pair.Pump();
        Assert.Equal(1, pair.ClientSupportAcks.Count);
        Assert.Equal(0, pair.ClientSupportRejects.Count);
    }

    [Fact]
    public async Task SupportPotion_InvalidEffectsAndWrongPhase_AreRejectedWithFeedback()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        // 本地发送前就拦截非法效果
        Assert.Throws<ArgumentException>(() =>
            pair.Host.SendSupportPotion(2, "Bad Potion", new[] { new SupportEffectDto(SupportEffectKind.Block, -1) }));
        Assert.Throws<ArgumentException>(() =>
            pair.Host.SendSupportPotion(1, "Self Potion", new[] { new SupportEffectDto(SupportEffectKind.Block, 1) }));

        // 绕过本地校验的非法效果帧由 Host 拒绝并回执
        await SendRawAsync(
            pair.Transports,
            fromHost: false,
            MessageTypes.SupportPotionUse,
            new SupportPotionUseMessage("support-bad-effects", 7, 1, 2, 1, "Bad Potion",
                new List<SupportEffectDto> { new((SupportEffectKind)999, 5) }));
        pair.Pump();
        Assert.Equal(1, pair.ClientSupportRejects.Count);
        Assert.Equal("invalid_effects", pair.ClientSupportRejects[0].Reason);
        Assert.Equal(0, pair.HostSupports.Count);

        // 屏障释放（非 SelectReady 阶段）后再用支援药水 → Host 拒绝并回执
        pair.Host.SetTurnReady(7, 1, true);
        pair.Client.SetTurnReady(7, 1, true);
        pair.Pump();
        Assert.Equal(1, pair.HostTurnReleases.Count);
        string rejectedId = pair.Host.SendSupportPotion(2, "Block Potion",
            new[] { new SupportEffectDto(SupportEffectKind.Block, 4) });
        pair.Pump();
        Assert.Equal(1, pair.HostSupportRejects.Count);
        Assert.Equal(rejectedId, pair.HostSupportRejects[0].SupportId);
        Assert.Equal("invalid_state", pair.HostSupportRejects[0].Reason);
        Assert.Equal(1, pair.ClientSupportRejects.Count);
        Assert.Equal(0, pair.HostSupportAcks.Count);
    }

    [Fact]
    public async Task SupportPotion_CustomHostValidatorRejectsForgedEffects()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();
        pair.Host.SetSupportPotionValidator(msg =>
            msg.PotionTitle == "Block Potion" && msg.Effects.Count == 1 && msg.Effects[0].Amount == 6
                ? null
                : "effects_mismatch");

        string forgedId = pair.Host.SendSupportPotion(2, "Block Potion",
            new[] { new SupportEffectDto(SupportEffectKind.Energy, 999) });
        pair.Pump();

        Assert.Equal(1, pair.HostSupportRejects.Count);
        Assert.Equal(forgedId, pair.HostSupportRejects[0].SupportId);
        Assert.Equal("effects_mismatch", pair.HostSupportRejects[0].Reason);
        Assert.Equal(0, pair.HostSupports.Count);
        Assert.Equal(0, pair.ClientSupports.Count);

        string validId = pair.Host.SendSupportPotion(2, "Block Potion",
            new[] { new SupportEffectDto(SupportEffectKind.Block, 6) });
        pair.Pump();
        Assert.Equal(1, pair.HostSupportAcks.Count);
        Assert.Equal(validId, pair.HostSupportAcks[0].SupportId);
        Assert.Equal(1, pair.ClientSupports.Count);
    }

    [Fact]
    public async Task SupportPotion_DownedTarget_RejectedWithFeedbackToSender()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Client.ReportLocalPlayerDowned(7, 1);
        pair.Pump();

        string supportId = pair.Client.SendSupportPotion(1, "Block Potion",
            new[] { new SupportEffectDto(SupportEffectKind.Block, 4) });
        pair.Pump();

        Assert.Equal(1, pair.ClientSupportRejects.Count);
        Assert.Equal(supportId, pair.ClientSupportRejects[0].SupportId);
        Assert.Equal("sender_invalid", pair.ClientSupportRejects[0].Reason);

        string hostId = pair.Host.SendSupportPotion(2, "Block Potion",
            new[] { new SupportEffectDto(SupportEffectKind.Block, 4) });
        pair.Pump();
        Assert.Equal(1, pair.HostSupportRejects.Count);
        Assert.Equal(hostId, pair.HostSupportRejects[0].SupportId);
        Assert.Equal("receiver_downed", pair.HostSupportRejects[0].Reason);
        Assert.Equal(0, pair.ClientSupports.Count);
    }

    [Fact]
    public async Task Disconnect_HostInBattleRetainsActiveGiftsForRejoin()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        string giftId = pair.Host.SendGiftDice(2, "compressed-dice", 0, "Basic", 6, 1);
        pair.Pump();
        Assert.Equal(1, pair.Host.ActiveGifts.Count);

        await pair.Client.StopAsync();
        pair.Pump();

        // Phase 4：Host 保留权威战斗快照（含活跃赠骰）等待 Client 重连，断线端自身清理瞬态
        Assert.Equal(1, pair.Host.ActiveGifts.Count);
        Assert.Equal(giftId, pair.Host.ActiveGifts[0].GiftId);
        Assert.Equal(0, pair.Client.ActiveGifts.Count);
    }

    [Fact]
    public async Task PendingGiftAtSelectReadyRelease_RejectedToBothSides_BeforeRelease_AckedGiftKept()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();
        var clientOrder = new List<string>();
        pair.Client.GiftDiceRejectReceived += r => clientOrder.Add("reject:" + r.GiftId);
        pair.Client.TurnResolutionReleased += _ => clientOrder.Add("release");

        string pendingId = pair.Host.SendGiftDice(2, "compressed-dice", 0, "Basic", 6, 1);
        string ackedId = pair.Host.SendGiftDice(2, "compressed-dice-2", 0, "Basic", 4, 1);
        pair.Pump();
        pair.Client.AckGiftDice(ackedId, 7, 1, 1, 0, 0);
        pair.Pump();

        pair.Host.SetTurnReady(7, 1, true);
        pair.Client.SetTurnReady(7, 1, true);
        pair.Pump();

        // 发送方（Host 本地）收到退回，接收方（Client）也收到移除通知，且早于放行
        Assert.Equal(1, pair.HostRejects.Count);
        Assert.Equal(pendingId, pair.HostRejects[0].GiftId);
        Assert.Equal(GiftRejectReasons.UnconfirmedAtResolution, pair.HostRejects[0].Reason);
        Assert.Equal(1, pair.ClientRejects.Count);
        Assert.Equal(pendingId, pair.ClientRejects[0].GiftId);
        Assert.Equal(2, pair.ClientRejects[0].ToPlayerId);
        Assert.Equal("reject:" + pendingId + ",release", string.Join(",", clientOrder));

        // 已 Ack 的赠骰保留到结算
        Assert.Equal(1, pair.Host.ActiveGifts.Count);
        Assert.Equal(ackedId, pair.Host.ActiveGifts[0].GiftId);
        Assert.Equal(1, pair.HostTurnReleases.Count);
    }

    [Fact]
    public async Task ClientPendingGiftToHost_AtRelease_HostReceiverAndClientSenderBothNotified()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        string giftId = pair.Client.SendGiftDice(1, "compressed-dice", 0, "Basic", 6, 1);
        pair.Pump();
        pair.Client.SetTurnReady(7, 1, true);
        pair.Host.SetTurnReady(7, 1, true);
        pair.Pump();

        Assert.Equal(1, pair.ClientRejects.Count);
        Assert.Equal(GiftRejectReasons.UnconfirmedAtResolution, pair.ClientRejects[0].Reason);
        Assert.Equal(1, pair.HostRejects.Count);
        Assert.Equal(giftId, pair.HostRejects[0].GiftId);
        Assert.Equal(1, pair.ClientTurnReleases.Count);
    }

    [Fact]
    public async Task RejectedClientSender_WatchdogResend_DoesNotRestoreReady()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        string giftId = pair.Client.SendGiftDice(1, "compressed-dice", 0, "Basic", 6, 1);
        pair.Client.SetTurnReady(7, 1, true);
        pair.Pump();
        pair.Host.RejectGiftDice(giftId, 7, 1, 2, "overwritten_by_receiver");
        pair.Pump();
        Assert.Equal(1, pair.ClientRejects.Count);

        // 看门狗重发不得把已被 Host 取消的 Ready 补回去
        pair.Client.ResendPendingBarrierState();
        pair.Pump();
        pair.Host.SetTurnReady(7, 1, true);
        pair.Pump();
        Assert.Equal(0, pair.HostTurnReleases.Count);
    }

    private static async Task SendRawAsync<T>(
        InMemoryTransportPair transports,
        bool fromHost,
        string msgType,
        T payload)
    {
        var envelope = new NetEnvelope
        {
            MsgType = msgType,
            Seq = 10000,
            Ack = 0,
            SenderId = fromHost ? 1 : 2,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PayloadJson = EnvelopeCodec.EncodePayload(payload),
        };
        ITransport transport = fromHost ? transports.HostEnd : transports.ClientEnd;
        await transport.SendAsync(EnvelopeCodec.EncodeEnvelope(envelope));
    }
}
