using System;
using System.Collections.Generic;
using System.Linq;
using DitdCoop.Core;
using DitdCoop.Protocol;
using DitdFramework;
using Il2Cpp;
using MelonLoader;
using UnityEngine;

namespace DitdCoop.GameAdapter;

/// <summary>单个队友纯视觉替身运行时状态，供 HUD 与 DevBridge 查询。</summary>
public sealed class TeammateAvatarSnapshot
{
    public int PlayerId { get; init; }
    public string CharacterName { get; init; } = string.Empty;
    public string PlayerName { get; init; } = string.Empty;
    public string RenderMode { get; init; } = "sprite_fallback";
    public float WorldX { get; init; }
    public float WorldY { get; init; }
    public float WorldZ { get; init; }
    public float ScreenX { get; init; }
    public float ScreenY { get; init; }
    public float FootScreenX { get; init; }
    public float FootScreenY { get; init; }
    public int OrderIndex { get; init; }
    public bool IsDowned { get; init; }
    public bool IsHighlighted { get; init; }
    public bool OnScreen { get; init; }
}

/// <summary>
/// 战场并排队友纯视觉替身管理器：
/// 只创建纯 SpriteRenderer/Animator GameObject，绝不触碰 BattleInfo.Player 或 DiceManager 语义；
/// 负责前后排站位（AttackOrder）、受击/回复/倒地反馈以及离战还原本端 Player 原始坐标。
/// </summary>
public sealed class CoopTeammateVisualManager : System.IDisposable
{
    private const float SlotOffsetX = -1.30f;
    private const float SlotOffsetY = 0.22f;
    private const float LerpDurationSeconds = 0.22f;

    private sealed class AvatarEntry
    {
        public int PlayerId;
        public string CharacterName = string.Empty;
        public string PlayerName = string.Empty;
        public GameObject? Go;
        public SpriteRenderer? Renderer;
        public Animator? Animator;
        public string RenderMode = "sprite_fallback";
        public Vector3 TargetPos;
        public Vector3 CurrentPos;
        public int OrderIndex;
        public bool IsDowned;
        public int LastHp = -1;
        public int LastMaxHp = -1;
        public int LastBlock = -1;
        public float DamageUntil;
        public float HighlightUntil;
        public Color HighlightColor = Color.cyan;
        public bool DeathTriggered;
        public bool HasDamageParam;
        public bool HasDeathParam;
        public float BreathPhase;
        public Vector3 BaseScale = Vector3.one;
        public string LastTriggeredStatus = string.Empty;
    }

    private readonly CoopRuntimeController _controller;
    private readonly Dictionary<int, AvatarEntry> _avatars = new();
    private bool _hasLocalOrigin;
    private Vector3 _localOriginPos;
    private SpriteRenderer? _localRenderer;
    private int _localBaseSortingOrder;
    private int _localBaseSortingLayerId;
    private bool _localSortingCached;
    private bool _giftHighlightActive;
    private int _selectedGiftHandIndex = -1;
    private string _selectedDiceType = string.Empty;
    private int _selectedFaceValue;
    private int _localOrderIndex;
    private bool _disposed;

    public CoopTeammateVisualManager(CoopRuntimeController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public bool IsActive => _hasLocalOrigin || _avatars.Count > 0;
    public bool GiftHighlightActive => _giftHighlightActive;
    public int SelectedGiftHandIndex => _selectedGiftHandIndex;
    public string SelectedDiceType => _selectedDiceType;
    public int SelectedFaceValue => _selectedFaceValue;
    public int LocalOrderIndex => _localOrderIndex;
    public int AvatarCount => _avatars.Count;

    public IReadOnlyList<TeammateAvatarSnapshot> GetSnapshots()
    {
        var list = new List<TeammateAvatarSnapshot>(_avatars.Count);
        foreach (KeyValuePair<int, AvatarEntry> pair in _avatars.OrderBy(p => p.Value.OrderIndex))
        {
            AvatarEntry entry = pair.Value;
            if (entry.Go == null) continue;
            ProjectWorld(entry.CurrentPos, out float sx, out float sy, out bool onScreen);
            Vector3 footWorld = entry.CurrentPos + new Vector3(0f, -0.62f, 0f);
            ProjectWorld(footWorld, out float fx, out float fy, out bool footOnScreen);
            list.Add(new TeammateAvatarSnapshot
            {
                PlayerId = entry.PlayerId,
                CharacterName = entry.CharacterName,
                PlayerName = entry.PlayerName,
                RenderMode = entry.RenderMode,
                WorldX = entry.CurrentPos.x,
                WorldY = entry.CurrentPos.y,
                WorldZ = entry.CurrentPos.z,
                ScreenX = sx,
                ScreenY = sy,
                FootScreenX = fx,
                FootScreenY = fy,
                OrderIndex = entry.OrderIndex,
                IsDowned = entry.IsDowned,
                IsHighlighted = _giftHighlightActive,
                OnScreen = onScreen && footOnScreen,
            });
        }
        return list;
    }

    public bool TryGetAvatarScreen( int playerId, out float screenX, out float screenY, out bool onScreen)
    {
        screenX = 0; screenY = 0; onScreen = false;
        if (!_avatars.TryGetValue(playerId, out AvatarEntry? entry) || entry == null || entry.Go == null) return false;
        ProjectWorld(entry.CurrentPos, out screenX, out screenY, out onScreen);
        return onScreen;
    }

    public void Update()
    {
        if (_disposed) return;
        try
        {
            CoopSession? session = _controller.Session;
            // 标题/大厅阶段不做 Unity 对象查找，避免场景加载期间无意义 Native 调用拖慢或卡住主线程
            if (session == null || session.State != CoopSessionState.InBattle)
            {
                Cleanup();
                return;
            }
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            Player? localPlayer = bs != null ? SafeGameApi.FindActivePlayer(bs) : null;
            if (bs == null || localPlayer == null || localPlayer.Pointer == IntPtr.Zero)
            {
                Cleanup();
                return;
            }

            if (!_hasLocalOrigin)
                CaptureLocalOrigin(localPlayer!);

            UpdateSlotLayout(session!, localPlayer!);
            UpdateGiftHighlight(session!);
            UpdateAvatarStatus(session!);
            UpdateAvatarVisuals(localPlayer!);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopTeammateVisual] Update failed: {ex.Message}");
        }
    }

    private void CaptureLocalOrigin(Player localPlayer)
    {
        try
        {
            Transform transform = localPlayer.transform;
            _localOriginPos = transform != null ? transform.position : Vector3.zero;
            _hasLocalOrigin = true;
            _localRenderer = null;
            _localSortingCached = false;
            try
            {
                VisualEntity? visual = localPlayer.visualEntity;
                if (visual != null)
                {
                    SpriteRenderer? renderer = visual.entitySpriteRenderer;
                    if (renderer != null && renderer.Pointer != IntPtr.Zero)
                    {
                        _localRenderer = renderer;
                        _localBaseSortingOrder = renderer.sortingOrder;
                        _localBaseSortingLayerId = renderer.sortingLayerID;
                        _localSortingCached = true;
                    }
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] cache local renderer failed: {ex.Message}");
            }
            MelonLogger.Msg($"[CoopTeammateVisual] captured local origin ({_localOriginPos.x:F2},{_localOriginPos.y:F2},{_localOriginPos.z:F2})");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopTeammateVisual] CaptureLocalOrigin failed: {ex.Message}");
            _hasLocalOrigin = true;
            _localOriginPos = Vector3.zero;
        }
    }

    private void UpdateSlotLayout(CoopSession session, Player localPlayer)
    {
        int localId = session.LocalPlayerId.Value;
        List<LobbyPlayerInfo> players = session.LobbyState?.Players != null
            ? new List<LobbyPlayerInfo>(session.LobbyState.Players)
            : new List<LobbyPlayerInfo>();

        if (players.Count == 0)
        {
            foreach (int id in session.Teammates.Keys.OrderBy(id => id))
                players.Add(new LobbyPlayerInfo(id, $"P{id}", "Cinder", false));
            if (!players.Any(p => p.PlayerId == localId))
                players.Insert(0, new LobbyPlayerInfo(localId, $"P{localId}", session.LocalCharacter, false));
        }

        List<int> order = session.AttackOrder.Count > 0
            ? session.AttackOrder.ToList()
            : players.Select(p => p.PlayerId).ToList();
        foreach (LobbyPlayerInfo p in players)
        {
            if (!order.Contains(p.PlayerId)) order.Add(p.PlayerId);
        }

        _localOrderIndex = Math.Max(0, order.IndexOf(localId));
        float dt = Math.Max(0.001f, Time.deltaTime);
        float lerpT = Math.Min(1f, dt / LerpDurationSeconds);

        Vector3 localTarget = ComputeSlotPosition(_localOrderIndex);
        try
        {
            Transform transform = localPlayer.transform;
            if (transform != null)
                transform.position = Vector3.Lerp(transform.position, localTarget, lerpT);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopTeammateVisual] move local player failed: {ex.Message}");
        }

        if (_localRenderer != null && _localSortingCached)
        {
            try { _localRenderer.sortingOrder = CoopFormationRules.SortingOrderForSlot(_localBaseSortingOrder, _localOrderIndex); } catch { }
        }

        var remotePlayers = players.Where(p => p.PlayerId != localId).ToList();
        var activeIds = new HashSet<int>(remotePlayers.Select(p => p.PlayerId));
        foreach (int id in _avatars.Keys.ToList())
        {
            if (!activeIds.Contains(id))
                DestroyAvatar(id);
        }

        foreach (LobbyPlayerInfo player in remotePlayers)
        {
            if (!_avatars.TryGetValue(player.PlayerId, out AvatarEntry? entry)
                || entry == null
                || !string.Equals(entry.CharacterName, player.CharacterName, StringComparison.OrdinalIgnoreCase))
            {
                DestroyAvatar(player.PlayerId);
                entry = CreateAvatar(player);
                if (entry == null) continue;
                _avatars[player.PlayerId] = entry;
            }
            entry.PlayerName = player.Name ?? $"P{player.PlayerId}";
            entry.OrderIndex = Math.Max(0, order.IndexOf(player.PlayerId));
            entry.TargetPos = ComputeSlotPosition(entry.OrderIndex);
            entry.CurrentPos = Vector3.Lerp(entry.CurrentPos, entry.TargetPos, lerpT);
            try
            {
                if (entry.Go != null) entry.Go.transform.position = entry.CurrentPos;
                if (entry.Renderer != null && _localSortingCached)
                    entry.Renderer.sortingOrder = CoopFormationRules.SortingOrderForSlot(_localBaseSortingOrder, entry.OrderIndex);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] move avatar P{entry.PlayerId} failed: {ex.Message}");
            }
        }
    }

    private Vector3 ComputeSlotPosition(int orderIndex)
    {
        (float ox, float oy) = CoopFormationRules.ComputeSlotOffset(orderIndex, SlotOffsetX, SlotOffsetY);
        return _localOriginPos + new Vector3(ox, oy, 0f);
    }

    private AvatarEntry? CreateAvatar(LobbyPlayerInfo player)
    {
        try
        {
            Player.CharacterName character = Player.CharacterName.Cinder;
            if (!Enum.TryParse(player.CharacterName, true, out character))
                character = Player.CharacterName.Cinder;

            BasePlayerData? baseData = SafeGameApi.GetPlayerDataForCharacter(character);
            PlayerSkinData.Name skinName = SafeGameApi.GetDefaultSkinForCharacter(character);
            PlayerSkinData? skin = null;
            try
            {
                if (baseData != null)
                {
                    skinName = baseData.defaultSkinName;
                    skin = baseData.GetSkinData(skinName);
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] load skin data for {character} failed: {ex.Message}");
            }

            Sprite? fallbackSprite = null;
            try
            {
                if (skin != null && skin.unlockableSprite != null && skin.unlockableSprite.Pointer != IntPtr.Zero)
                    fallbackSprite = skin.unlockableSprite;
                if (fallbackSprite == null && baseData != null)
                {
                    if (baseData.progressionCharacterSprite != null && baseData.progressionCharacterSprite.Pointer != IntPtr.Zero)
                        fallbackSprite = baseData.progressionCharacterSprite;
                    else if (baseData.tokenSprite != null && baseData.tokenSprite.Pointer != IntPtr.Zero)
                        fallbackSprite = baseData.tokenSprite;
                }
            }
            catch { }

            var go = new GameObject($"DitdCoop_TeammateAvatar_P{player.PlayerId}");
            Vector3 startPos = ComputeSlotPosition(0);
            go.transform.position = startPos;

            SpriteRenderer renderer = go.AddComponent<SpriteRenderer>();
            try
            {
                if (fallbackSprite != null) renderer.sprite = fallbackSprite;
                if (_localRenderer != null && _localSortingCached)
                {
                    renderer.sortingLayerID = _localBaseSortingLayerId;
                    renderer.sortingOrder = _localBaseSortingOrder;
                    try
                    {
                        Material shared = _localRenderer.sharedMaterial;
                        if (shared != null && shared.Pointer != IntPtr.Zero)
                            renderer.sharedMaterial = shared;
                    }
                    catch { }
                    try { go.transform.localScale = _localRenderer.transform.localScale; } catch { }
                }
                else
                {
                    go.transform.localScale = new Vector3(0.75f, 0.75f, 1f);
                }
                renderer.color = Color.white;
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] configure sprite renderer failed: {ex.Message}");
            }

            Animator? animator = null;
            string mode = "sprite_fallback";
            RuntimeAnimatorController? controller = null;
            try
            {
                if (skin != null && skin.animatorController != null && skin.animatorController.Pointer != IntPtr.Zero)
                    controller = skin.animatorController;
            }
            catch { }

            if (controller != null)
            {
                try
                {
                    animator = go.AddComponent<Animator>();
                    animator.runtimeAnimatorController = controller;
                    animator.Play(VisualEntity.AnimStateIdle, 0, 0f);
                    mode = "animator";
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopTeammateVisual] attach animator failed, fallback to sprite: {ex.Message}");
                    animator = null;
                    mode = "sprite_fallback";
                }
            }

            bool hasDamage = false;
            bool hasDeath = false;
            if (animator != null)
            {
                hasDamage = HasParameter(animator, VisualEntity.AnimParamDamage);
                hasDeath = HasParameter(animator, VisualEntity.AnimParamDeath);
            }

            var entry = new AvatarEntry
            {
                PlayerId = player.PlayerId,
                CharacterName = player.CharacterName,
                PlayerName = player.Name,
                Go = go,
                Renderer = renderer,
                Animator = animator,
                RenderMode = mode,
                TargetPos = startPos,
                CurrentPos = startPos,
                BaseScale = go.transform.localScale,
                BreathPhase = (player.PlayerId * 1.37f) % 6.28f,
                HasDamageParam = hasDamage,
                HasDeathParam = hasDeath,
            };
            MelonLogger.Msg($"[CoopTeammateVisual] created avatar P{player.PlayerId} char={player.CharacterName} mode={mode} sprite={(fallbackSprite != null)}");
            return entry;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopTeammateVisual] CreateAvatar P{player.PlayerId} failed: {ex.Message}");
            return null;
        }
    }

    private static bool HasParameter(Animator animator, string name)
    {
        try
        {
            var parameters = animator.parameters;
            if (parameters == null || string.IsNullOrEmpty(name)) return false;
            for (int i = 0; i < parameters.Length; i++)
            {
                AnimatorControllerParameter? p = parameters[i];
                if (p != null && string.Equals(p.name, name, StringComparison.Ordinal))
                    return true;
            }
        }
        catch { }
        return false;
    }

    private void UpdateGiftHighlight(CoopSession session)
    {
        bool selectDice = _controller.BattleAdapter?.IsInSelectDicePhase() == true;
        int handIndex = -1;
        string diceType = string.Empty;
        int faceValue = 0;
        bool hasSelected = selectDice && SafeGameApi.TryGetSelectedHandDice(out handIndex, out diceType, out faceValue, out _);
        _giftHighlightActive = hasSelected && handIndex >= 0 && _avatars.Count > 0;
        _selectedGiftHandIndex = _giftHighlightActive ? handIndex : -1;
        _selectedDiceType = _giftHighlightActive ? diceType : string.Empty;
        _selectedFaceValue = _giftHighlightActive ? faceValue : 0;
    }

    private void UpdateAvatarStatus(CoopSession session)
    {
        IReadOnlyDictionary<int, TeammateStatusMessage> teammates = session.Teammates;
        IReadOnlyList<int> downed = session.DownedPlayerIds;
        foreach (AvatarEntry entry in _avatars.Values)
        {
            TeammateStatusMessage? status = null;
            teammates.TryGetValue(entry.PlayerId, out status);
            if (status != null)
            {
                if (entry.LastHp >= 0 && status.Hp < entry.LastHp && !status.IsDowned)
                {
                    entry.DamageUntil = Time.time + 0.25f;
                    TriggerAnimatorParameter(entry, VisualEntity.AnimParamDamage, entry.HasDamageParam);
                }
                if (status.Block > Math.Max(0, entry.LastBlock))
                {
                    entry.HighlightUntil = Time.time + 0.35f;
                    entry.HighlightColor = new Color(0.45f, 0.8f, 1f, 1f);
                }
                if (entry.LastHp >= 0 && status.Hp > entry.LastHp)
                {
                    entry.HighlightUntil = Time.time + 0.35f;
                    entry.HighlightColor = new Color(0.5f, 1f, 0.65f, 1f);
                }
                bool downedNow = status.IsDowned || status.Hp <= 0 || downed.Contains(entry.PlayerId);
                if (downedNow != entry.IsDowned)
                {
                    entry.IsDowned = downedNow;
                    entry.DeathTriggered = downedNow;
                    if (downedNow)
                    {
                        TriggerAnimatorParameter(entry, VisualEntity.AnimParamDeath, entry.HasDeathParam);
                    }
                    else
                    {
                        try
                        {
                            if (entry.Animator != null)
                                entry.Animator.Play(VisualEntity.AnimStateIdle, 0, 0f);
                        }
                        catch { }
                    }
                }
                entry.LastHp = status.Hp;
                entry.LastMaxHp = status.MaxHp;
                entry.LastBlock = status.Block;
            }
            else if (downed.Contains(entry.PlayerId) && !entry.IsDowned)
            {
                entry.IsDowned = true;
                entry.DeathTriggered = true;
                TriggerAnimatorParameter(entry, VisualEntity.AnimParamDeath, entry.HasDeathParam);
            }
        }
    }

    private static void TriggerAnimatorParameter(AvatarEntry entry, string parameter, bool hasParam)
    {
        if (entry.Animator == null || !hasParam) return;
        try { entry.Animator.SetTrigger(parameter); }
        catch (Exception ex) { MelonLogger.Warning($"[CoopTeammateVisual] animator trigger {parameter} failed: {ex.Message}"); }
    }

    private void UpdateAvatarVisuals(Player localPlayer)
    {
        float now = Time.time;
        foreach (AvatarEntry entry in _avatars.Values)
        {
            if (entry.Go == null || entry.Renderer == null) continue;
            try
            {
                Vector3 displayPos = entry.CurrentPos;
                if (now < entry.DamageUntil)
                {
                    float dx = (float)Math.Sin(now * 70.0) * 0.08f;
                    displayPos += new Vector3(dx, 0f, 0f);
                }
                entry.Go.transform.position = displayPos;

                Color color = Color.white;
                if (entry.IsDowned)
                    color = new Color(0.45f, 0.45f, 0.48f, 0.55f);
                else if (now < entry.DamageUntil)
                    color = new Color(1f, 0.45f, 0.45f, 1f);
                else if (now < entry.HighlightUntil)
                    color = Color.Lerp(Color.white, entry.HighlightColor, 0.55f);
                else if (_giftHighlightActive)
                {
                    float pulse = 0.5f + 0.5f * (float)Math.Sin(now * 6.0);
                    Color giftTint = new Color(0.55f, 0.95f, 1f, 1f);
                    color = Color.Lerp(Color.white, giftTint, 0.25f + 0.2f * pulse);
                }
                entry.Renderer.color = color;

                Quaternion rotation = entry.IsDowned
                    ? Quaternion.Euler(0f, 0f, -18f)
                    : Quaternion.identity;
                entry.Go.transform.rotation = rotation;

                if (entry.RenderMode == "sprite_fallback" && !entry.IsDowned)
                {
                    float breath = 1f + 0.025f * (float)Math.Sin(now * 2.4 + entry.BreathPhase);
                    entry.Go.transform.localScale = entry.BaseScale * breath;
                }
                else
                {
                    entry.Go.transform.localScale = entry.BaseScale;
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] visual update P{entry.PlayerId} failed: {ex.Message}");
            }
        }
    }

    private void DestroyAvatar(int playerId)
    {
        if (!_avatars.TryGetValue(playerId, out AvatarEntry? entry) || entry == null) return;
        try
        {
            if (entry.Go != null)
                UnityEngine.Object.Destroy(entry.Go);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopTeammateVisual] destroy avatar P{playerId} failed: {ex.Message}");
        }
        _avatars.Remove(playerId);
    }

    public void Cleanup()
    {
        if (_avatars.Count > 0)
        {
            foreach (int id in _avatars.Keys.ToList())
                DestroyAvatar(id);
        }
        if (_hasLocalOrigin)
        {
            try
            {
                BattleSystem? bs = SafeGameApi.FindBattleSystem();
                Player? player = bs != null ? SafeGameApi.FindActivePlayer(bs) : null;
                if (player != null && player.Pointer != IntPtr.Zero && player.transform != null)
                {
                    player.transform.position = _localOriginPos;
                    MelonLogger.Msg($"[CoopTeammateVisual] restored local origin ({_localOriginPos.x:F2},{_localOriginPos.y:F2},{_localOriginPos.z:F2})");
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] restore local origin failed: {ex.Message}");
            }
            try
            {
                if (_localRenderer != null && _localSortingCached && _localRenderer.Pointer != IntPtr.Zero)
                    _localRenderer.sortingOrder = _localBaseSortingOrder;
            }
            catch { }
        }
        _hasLocalOrigin = false;
        _localRenderer = null;
        _localSortingCached = false;
        _giftHighlightActive = false;
        _selectedGiftHandIndex = -1;
        _localOrderIndex = 0;
    }

    private static void ProjectWorld(Vector3 world, out float screenX, out float screenY, out bool onScreen)
    {
        screenX = 0f;
        screenY = 0f;
        onScreen = false;
        try
        {
            Camera? cam = Camera.main;
            if (cam == null || cam.Pointer == IntPtr.Zero) return;
            Vector3 sp = cam.WorldToScreenPoint(world);
            if (sp.z <= 0f) return;
            screenX = sp.x;
            screenY = sp.y;
            onScreen = sp.x >= -64f && sp.x <= Screen.width + 64f && sp.y >= -64f && sp.y <= Screen.height + 64f;
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Cleanup();
    }
}
